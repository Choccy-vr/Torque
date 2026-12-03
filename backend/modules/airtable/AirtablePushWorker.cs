using Microsoft.EntityFrameworkCore;
using Torque.Data;
using Torque.Projects;
using Torque.Settings;
using Torque.Shipments;

namespace Torque.Airtable;

// Pushes every first-pass-approved shipment (project now Fraud_Pending) to Airtable
// exactly once. The review endpoint never calls Airtable itself, so an Airtable outage
// can't fail a review — unpushed shipments (AirtableRecordId == null) are simply
// picked up again on a later tick.
public class AirtablePushWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly AirtableOptions _options;
    private readonly ILogger<AirtablePushWorker> _logger;

    // In-memory backoff so one row Airtable keeps rejecting doesn't get retried every
    // tick forever. Resets on restart, which is fine.
    private readonly Dictionary<Guid, (int Failures, DateTime NextAttempt)> _backoff = [];
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    public AirtablePushWorker(IServiceScopeFactory scopes, AirtableOptions options, ILogger<AirtablePushWorker> logger)
    {
        _scopes = scopes;
        _options = options;
        _logger = logger;
    }

    // Only one pass at a time, whether from the timer or RunOnceAsync.
    private readonly SemaphoreSlim _gate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.PollInterval);
        do
        {
            try
            {
                await RunOnceAsync(ignoreBackoff: false, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Airtable push tick failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Runs one pass immediately instead of waiting for the next tick.
    public async Task<AirtablePushResult> RunOnceAsync(bool ignoreBackoff, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await PushPendingAsync(ignoreBackoff, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AirtablePushResult> PushPendingAsync(bool ignoreBackoff, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var builder = scope.ServiceProvider.GetRequiredService<AirtableSubmissionBuilder>();
        var airtable = scope.ServiceProvider.GetRequiredService<AirtableClient>();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();

        var payoutsPaused = await settings.IsPausedAsync(SettingKeys.PayoutsPaused, ct);
        if (payoutsPaused)
        {
            var pausedCount = await db.Shipments
                .Where(s => s.Status == ShipmentStatus.approved && s.AirtableRecordId == null)
                .Where(s => db.Projects.Any(p => p.Id == s.ProjectId && p.Status == ProjectStatus.Fraud_Pending))
                .CountAsync(ct);
            return new AirtablePushResult(pausedCount, 0, 0, true, []);
        }

        var pending = await db.Shipments
            .Where(s => s.Status == ShipmentStatus.approved && s.AirtableRecordId == null)
            .Where(s => db.Projects.Any(p => p.Id == s.ProjectId && p.Status == ProjectStatus.Fraud_Pending))
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);

        var failures = new List<AirtablePushFailure>();
        var pushed = 0;
        var attempted = 0;
        var now = DateTime.UtcNow;

        foreach (var shipment in pending)
        {
            if (ct.IsCancellationRequested) break;
            if (!ignoreBackoff && _backoff.TryGetValue(shipment.Id, out var b) && b.NextAttempt > now) continue;

            attempted++;
            var project = await db.Projects.FindAsync([shipment.ProjectId], ct);
            var user = await db.Users.FindAsync([shipment.UserId], ct);
            if (project is null || user is null)
            {
                var missing = user is null ? "user" : "project";
                var error = $"The shipment's {missing} was not found.";
                _logger.LogWarning("Skipping Airtable push for shipment {ShipmentId}: {Missing} {MissingId} not found",
                    shipment.Id, missing, user is null ? shipment.UserId : shipment.ProjectId);
                failures.Add(new AirtablePushFailure(shipment.Id, error));
                continue;
            }

            var review = shipment.ReviewId is { } reviewId
                ? await db.ShipmentReviews.FindAsync([reviewId], ct)
                : null;

            var fields = await builder.BuildAsync(shipment, project, user, review);
            if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);

            if (fields is null)
            {
                const string error = "No usable Hack Club Auth identity was available for this shipper; they may need to sign in again.";
                failures.Add(new AirtablePushFailure(shipment.Id, error));
                continue;
            }

            var result = await airtable.CreateRecordAsync(fields);
            if (result.RecordId is null)
            {
                var error = result.Error ?? "Airtable rejected the row without a specific error.";
                var failuresCount = (_backoff.TryGetValue(shipment.Id, out var prev) ? prev.Failures : 0) + 1;
                var delay = TimeSpan.FromMinutes(Math.Min(Math.Pow(2, failuresCount - 1), MaxBackoff.TotalMinutes));
                _backoff[shipment.Id] = (failuresCount, now + delay);
                _logger.LogWarning("Airtable push failed for shipment {ShipmentId} (attempt {Attempt}); retrying in {Delay}: {Error}",
                    shipment.Id, failuresCount, delay, error);
                failures.Add(new AirtablePushFailure(shipment.Id, error));
                continue;
            }

            shipment.AirtableRecordId = result.RecordId;
            shipment.AirtablePushedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            pushed++;
            _backoff.Remove(shipment.Id);
            _logger.LogInformation("Pushed shipment {ShipmentId} to Airtable as {RecordId}", shipment.Id, result.RecordId);
        }

        return new AirtablePushResult(pending.Count, attempted, pushed, false, failures);
    }
}
