using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Procurement.Identity;

/// <summary>Who is acting right now, for the events. The API fills in the signed-in user, the operator tool the operating system account.</summary>
public sealed class ActingParty
{
    public string? Id { get; set; }

    public string? RemoteAddress { get; set; }
}

/// <summary>
/// Adds identity events to the identity database and, once they are saved, to the structured application log (event 9101).
/// They do NOT go into the VerbaLedger: its approved record contract knows governance decisions only, and Phase 10 does not change it.
/// </summary>
public sealed partial class SecurityEventLog
{
    private readonly HumanIdentityDbContext _db;
    private readonly ActingParty _party;
    private readonly TimeProvider _clock;
    private readonly IHttpContextAccessor? _http;
    private readonly List<SecurityEvent> _unsaved = [];

    public SecurityEventLog(HumanIdentityDbContext db, ActingParty party, TimeProvider clock, ILogger<SecurityEventLog> logger, IHttpContextAccessor? http = null)
    {
        (_db, _party, _clock, _http) = (db, party, clock, http);
        db.SavedChanges += (_, _) =>
        {
            foreach (var e in _unsaved)
            {
                Logged(logger, e.Type, e.UserId, e.ActorId, e.Detail);
            }

            _unsaved.Clear();
        };
    }

    [LoggerMessage(EventId = 9101, EventName = "SecurityEvent", Level = LogLevel.Information, Message = "Security event {Type} for account {UserId} by {ActorId}: {Detail}")]
    private static partial void Logged(ILogger logger, string type, string? userId, string? actorId, string? detail);

    /// <summary>Adds the event to the current unit of work. It is saved together with the change it describes.</summary>
    public void Add(string type, string? userId, string? detail = null, string? actor = null)
    {
        var added = new SecurityEvent
        {
            AtUtc = _clock.GetUtcNow().UtcDateTime, Type = type, UserId = userId, ActorId = actor ?? _party.Id, Detail = detail is { Length: > 300 } ? detail[..300] : detail,
            RemoteAddress = _party.RemoteAddress ?? _http?.HttpContext?.Connection.RemoteIpAddress?.ToString(),
        };
        _db.SecurityEvents.Add(added);
        _unsaved.Add(added);
    }

    /// <summary>For a change that was given up before it was saved.</summary>
    internal void Forget()
    {
        _unsaved.Clear();
        _db.ChangeTracker.Clear();
    }

    public async Task WriteAsync(string type, string? userId, string? detail = null, string? actor = null)
    {
        Add(type, userId, detail, actor);
        await _db.SaveChangesAsync(CancellationToken.None);
    }
}
