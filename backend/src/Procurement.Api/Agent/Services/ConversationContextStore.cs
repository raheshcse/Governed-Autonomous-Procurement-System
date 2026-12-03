using System.Collections.Concurrent;

namespace Procurement.Api.Agent;

/// <summary>Remembers the half-finished request of a conversation that is waiting for a clarification answer.</summary>
public interface IConversationContextStore
{
    /// <summary>Returns the saved request only if it belongs to the same industry (an answer cannot continue another industry's request).</summary>
    NormalizedRequest? Get(string conversationId, string industryCode);

    void Save(string conversationId, string industryCode, NormalizedRequest request);

    void Remove(string conversationId);
}

/// <summary>In memory only, small and short-lived (nothing is written to the database). Lost on restart, which is acceptable for Phase 5.</summary>
public sealed class InMemoryConversationContextStore : IConversationContextStore
{
    private const int MaxEntries = 500;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, (NormalizedRequest Request, string Industry, DateTime SavedUtc)> _items = new();
    private readonly TimeProvider _clock;

    public InMemoryConversationContextStore(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public NormalizedRequest? Get(string conversationId, string industryCode) =>
        _items.TryGetValue(conversationId, out var entry)
        && string.Equals(entry.Industry, industryCode, StringComparison.OrdinalIgnoreCase)
        && _clock.GetUtcNow().UtcDateTime - entry.SavedUtc < Lifetime
            ? entry.Request
            : null;

    public void Save(string conversationId, string industryCode, NormalizedRequest request)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (_items.Count >= MaxEntries)
        {
            foreach (var key in _items.Where(i => now - i.Value.SavedUtc >= Lifetime).Select(i => i.Key).ToList())
            {
                _items.TryRemove(key, out _);
            }

            if (_items.Count >= MaxEntries)
            {
                var oldest = _items.OrderBy(i => i.Value.SavedUtc).First().Key;
                _items.TryRemove(oldest, out _);
            }
        }

        _items[conversationId] = (request, industryCode, now);
    }

    public void Remove(string conversationId) => _items.TryRemove(conversationId, out _);
}
