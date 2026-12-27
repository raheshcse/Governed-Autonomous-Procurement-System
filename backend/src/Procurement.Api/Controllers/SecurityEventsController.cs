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
public sealed class SecurityEventsController(HumanIdentityDbContext db) : ControllerBase
{
    public sealed record EventDto(long Id, DateTime AtUtc, string Type, string? Account, string? Actor, string? Detail, string? RemoteAddress);

    [HttpGet]
    public async Task<IReadOnlyList<EventDto>> List([FromQuery, Range(1, 200)] int take = 100, [FromQuery, Range(1, long.MaxValue)] long? before = null)
    {
        var emails = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Email);
        string? Name(string? id) => id is not null && emails.TryGetValue(id, out var email) ? email : id;
        return (await db.SecurityEvents.AsNoTracking().Where(e => before == null || e.Id < before).OrderByDescending(e => e.Id).Take(take).ToListAsync())
            .Select(e => new EventDto(e.Id, e.AtUtc, e.Type, Name(e.UserId), Name(e.ActorId), e.Detail, e.RemoteAddress)).ToList();
    }
}
