using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;

namespace OpenConnect.Hosting.AspNetCore.Streaming;

/// <summary>
/// Bounded, single-use, short-lived ticket store for authenticating browser and Node WebSocket
/// session event streams without placing long-lived bearer tokens in URLs.
/// </summary>
internal sealed class SessionEventTicketStore
{
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(30);
    private const int MaxEntries = 4096;

    private readonly ConcurrentDictionary<string, TicketEntry> _tickets = new(StringComparer.Ordinal);

    private sealed record TicketEntry(string SessionId, ClaimsPrincipal Principal, DateTimeOffset ExpiresAt);

    public (string Ticket, DateTimeOffset ExpiresAt) Issue(
        string sessionId,
        ClaimsPrincipal principal,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(principal);

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        PurgeExpired(now);

        if (_tickets.Count >= MaxEntries)
            throw new InvalidOperationException("Session event ticket capacity exceeded.");

        Span<byte> raw = stackalloc byte[32];
        RandomNumberGenerator.Fill(raw);
        var ticket = Convert.ToBase64String(raw)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        var expiresAt = now.Add(TicketLifetime);
        _tickets[ticket] = new TicketEntry(sessionId, principal, expiresAt);
        return (ticket, expiresAt);
    }

    public bool TryRedeem(
        string? ticket,
        string sessionId,
        out ClaimsPrincipal? principal,
        TimeProvider? timeProvider = null)
    {
        principal = null;
        if (string.IsNullOrWhiteSpace(ticket) || string.IsNullOrWhiteSpace(sessionId))
            return false;

        if (!_tickets.TryRemove(ticket, out var entry))
            return false;

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (entry.ExpiresAt <= now)
            return false;

        if (!string.Equals(entry.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            return false;

        principal = entry.Principal;
        return true;
    }

    private void PurgeExpired(DateTimeOffset now)
    {
        foreach (var pair in _tickets)
        {
            if (pair.Value.ExpiresAt <= now)
                _tickets.TryRemove(pair.Key, out _);
        }
    }
}
