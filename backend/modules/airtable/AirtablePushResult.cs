namespace Torque.Airtable;

public record AirtablePushFailure(Guid ShipmentId, string Error);

public record AirtablePushResult(
    int Waiting,
    int Attempted,
    int Pushed,
    bool PayoutsPaused,
    IReadOnlyList<AirtablePushFailure> Failures);

public record AirtableCreateResult(string? RecordId, string? Error);

public record AirtableUpdateResult(bool Success, string? Error);
