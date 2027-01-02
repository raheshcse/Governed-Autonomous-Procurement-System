using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

/// <summary>The identity events, for the Auditor. Read only: there is no way to change or delete one.</summary>
[ApiController]
[Route("api/audit/security-events")]
[Authorize(Policies.ReadSecurityEvents)]
public sealed class SecurityEventsController(HumanIdentityDbContext db, TimeProvider time) : ControllerBase
{
    /// <summary>What an investigation starts with: refused or suspicious events, not everyday ones.</summary>
    internal static readonly string[] Alerts =
    [
        SecurityEventTypes.SignInFailed, SecurityEventTypes.AccountLockedOut, SecurityEventTypes.SignInPaused, SecurityEventTypes.AccessDenied,
        SecurityEventTypes.OrderSecurityFailure, SecurityEventTypes.EvidenceLedgerFailure,
    ];

    public sealed record EventDto(long Id, DateTime AtUtc, string Type, string? Account, string? Actor, string? Detail, string? RemoteAddress);

    public sealed record TypeCount(string Type, int Count, bool Alert);

    /// <summary>Counts per type, all time and the last 7 days for the alerts.</summary>
    public sealed record SummaryDto(int Total, int AlertsLast7Days, IReadOnlyList<TypeCount> ByType);

    [HttpGet]
    public async Task<IReadOnlyList<EventDto>> List(
        [FromQuery, Range(1, 200)] int take = 100, [FromQuery, Range(1, long.MaxValue)] long? before = null, [FromQuery, MaxLength(64)] string? type = null,
        [FromQuery, MaxLength(256)] string? account = null, [FromQuery] bool alertsOnly = false, [FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null)
    {
        var emails = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Email);
        string? Name(string? id) => id is not null && emails.TryGetValue(id, out var email) ? email : id;
        var query = db.SecurityEvents.AsNoTracking().Where(e => before == null || e.Id < before);
        if (!string.IsNullOrWhiteSpace(type))
        {
            query = query.Where(e => e.Type == type.Trim());
        }

        if (alertsOnly)
        {
            query = query.Where(e => Alerts.Contains(e.Type));
        }

        if (!string.IsNullOrWhiteSpace(account))
        {
            var ids = emails.Where(p => p.Value?.Contains(account.Trim(), StringComparison.OrdinalIgnoreCase) == true).Select(p => p.Key).ToList();
            query = query.Where(e => (e.UserId != null && ids.Contains(e.UserId)) || (e.ActorId != null && ids.Contains(e.ActorId)));
        }

        if (from is { } start)
        {
            query = query.Where(e => e.AtUtc >= start.UtcDateTime);
        }

        if (to is { } end)
        {
            query = query.Where(e => e.AtUtc < end.UtcDateTime);
        }

        return (await query.OrderByDescending(e => e.Id).Take(take).ToListAsync())
            .Select(e => new EventDto(e.Id, e.AtUtc, e.Type, Name(e.UserId), Name(e.ActorId), e.Detail, e.RemoteAddress)).ToList();
    }

    [HttpGet("summary")]
    public async Task<SummaryDto> Summary()
    {
        var counts = await db.SecurityEvents.AsNoTracking().GroupBy(e => e.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var since = time.GetUtcNow().UtcDateTime.AddDays(-7);
        return new SummaryDto(counts.Sum(c => c.Count), await db.SecurityEvents.AsNoTracking().CountAsync(e => e.AtUtc >= since && Alerts.Contains(e.Type)),
            counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new TypeCount(c.Key, c.Count, Alerts.Contains(c.Key))).ToList());
    }
}
