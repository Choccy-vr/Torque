using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Torque.Airtable;
using Torque.Data;
using Torque.Extensions;

// Admin-only live check of every integration (database, HCA, Hackatime, Airtable, Slack,
// Lapse, uploads) for the admin "System status" dialog
// endpoint: /api/admin/modules

namespace Torque.Status;

[ApiController]
[Route("api/admin/modules")]
public class ModuleStatusController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ModuleStatusService _status;
    private readonly AirtablePushWorker _airtableWorker;

    public ModuleStatusController(AppDbContext db, ModuleStatusService status, AirtablePushWorker airtableWorker)
    {
        _db = db;
        _status = status;
        _airtableWorker = airtableWorker;
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var (_, denied) = await this.RequireRoleAsync(_db, "admin");
        if (denied is not null) return denied;

        return Ok(await _status.CheckAllAsync(ct));
    }

    [Authorize]
    [HttpPost("airtable/retry")]
    public async Task<IActionResult> RetryAirtable(CancellationToken ct)
    {
        var (_, denied) = await this.RequireRoleAsync(_db, "admin");
        if (denied is not null) return denied;

        return Ok(await _airtableWorker.RunOnceAsync(ignoreBackoff: true, ct));
    }
}
