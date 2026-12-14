using System.Security.Cryptography;
using OpenConnect.Abstractions;

namespace OpenConnect.Components.Blazor.Voice;

/// <summary>
/// Issues and consumes short-lived, single-use, session-bound tickets that reference
/// server-held bearer credentials so browser voice WebSockets never receive raw tokens.
/// </summary>
/// <remarks>
/// <para>
/// At most one unexpired ticket is active per session: issuing a new ticket for an existing session
/// immediately invalidates the earlier ticket. A per-credential cap (<see cref="MaxTicketsPerToken"/>)
/// prevents a single principal from exhausting the shared global store capacity.
/// </para>
/// <para>
/// <see cref="Issue"/> throws <see cref="InvalidOperationException"/> when global or per-credential capacity
/// is exhausted (which <see cref="MiniComposer"/> catches without breaking the Blazor circuit). Callers
/// preferring a non-throwing check may use <see cref="TryIssue"/>.
/// </para>
/// </remarks>
public sealed class OpenConnectVoiceTicketStore(TimeProvider? clock = null)
{
    private const int Capacity = 1024;
    internal const int MaxTicketsPerToken = 16;
    private const int IncrementalPurgeBudget = 4;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionTickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _tokenCounts = new(StringComparer.Ordinal);
    private readonly Queue<(string Ticket, DateTimeOffset Expires)> _expiryQueue = new();
    private readonly object _sync = new();

    /// <summary>
    /// Issues a single-use, session-bound ticket, invalidating any earlier unexpired ticket for the same session.
    /// Throws <see cref="InvalidOperationException"/> when global or per-credential capacity is exhausted.
    /// </summary>
    public string Issue(string sessionId, string bearerToken)
    {
        if (!IsCanonicalSession(sessionId) || string.IsNullOrWhiteSpace(bearerToken))
            throw new ArgumentException("A valid canonical session ID and bearer token are required.");

        if (!TryIssueCore(sessionId, bearerToken, out var ticket, out var failureReason))
            throw new InvalidOperationException(failureReason);

        return ticket!;
    }

    /// <summary>
    /// Attempts to issue a single-use, session-bound ticket without throwing on capacity exhaustion.
    /// Returns <see langword="false"/> when inputs are invalid or when global or per-credential capacity is full.
    /// </summary>
    public bool TryIssue(string sessionId, string bearerToken, out string? ticket)
    {
        ticket = null;
        if (!IsCanonicalSession(sessionId) || string.IsNullOrWhiteSpace(bearerToken))
            return false;

        return TryIssueCore(sessionId, bearerToken, out ticket, out _);
    }

    public bool TryConsume(string ticket, string sessionId, out string? bearerToken)
    {
        bearerToken = null;
        if (string.IsNullOrEmpty(ticket) || ticket.Length != 43 || !IsCanonicalSession(sessionId))
            return false;

        lock (_sync)
        {
            if (!_entries.Remove(ticket, out var entry))
                return false;

            RemoveTrackingForEntry(ticket, entry);
            if (entry.Expires <= _clock.GetUtcNow() ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            bearerToken = entry.BearerToken;
            return true;
        }
    }

    private bool TryIssueCore(string sessionId, string bearerToken, out string? ticket, out string failureReason)
    {
        ticket = null;
        failureReason = string.Empty;

        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            // Amortized O(1) incremental purge using the monotonic FIFO expiry queue.
            PurgeExpired(now, maxRemovals: IncrementalPurgeBudget);

            // Re-issuing for the same session always invalidates the earlier ticket first.
            if (_sessionTickets.TryGetValue(sessionId, out var existingTicket))
            {
                if (_entries.Remove(existingTicket, out var existingEntry))
                    RemoveTrackingForEntry(existingTicket, existingEntry);
                else
                    _sessionTickets.Remove(sessionId);
            }

            // Only perform a full expired-front drain when near/at a capacity boundary.
            if (_entries.Count >= Capacity || GetTokenCount(bearerToken) >= MaxTicketsPerToken)
                PurgeExpired(now, maxRemovals: int.MaxValue);

            if (GetTokenCount(bearerToken) >= MaxTicketsPerToken)
            {
                failureReason = "Voice connection ticket limit for this credential has been reached.";
                return false;
            }

            if (_entries.Count >= Capacity)
            {
                failureReason = "Voice connection ticket capacity is unavailable.";
                return false;
            }

            var created = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
            var expires = now.Add(DefaultLifetime);
            _entries.Add(created, new Entry(sessionId, bearerToken, expires));
            _sessionTickets[sessionId] = created;
            _tokenCounts[bearerToken] = GetTokenCount(bearerToken) + 1;
            _expiryQueue.Enqueue((created, expires));
            ticket = created;
            return true;
        }
    }

    private void PurgeExpired(DateTimeOffset now, int maxRemovals)
    {
        var inspected = 0;
        while (inspected < maxRemovals && _expiryQueue.Count > 0 && _expiryQueue.Peek().Expires <= now)
        {
            var (expiredTicket, _) = _expiryQueue.Dequeue();
            inspected++;
            if (_entries.Remove(expiredTicket, out var entry))
                RemoveTrackingForEntry(expiredTicket, entry);
        }
    }

    private void RemoveTrackingForEntry(string ticket, Entry entry)
    {
        if (_sessionTickets.TryGetValue(entry.SessionId, out var activeTicket) &&
            string.Equals(activeTicket, ticket, StringComparison.Ordinal))
        {
            _sessionTickets.Remove(entry.SessionId);
        }

        if (_tokenCounts.TryGetValue(entry.BearerToken, out var count))
        {
            if (count <= 1)
                _tokenCounts.Remove(entry.BearerToken);
            else
                _tokenCounts[entry.BearerToken] = count - 1;
        }
    }

    private int GetTokenCount(string bearerToken) =>
        _tokenCounts.TryGetValue(bearerToken, out var count) ? count : 0;

    private static bool IsCanonicalSession(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 26)
            return false;

        try
        {
            var id = Ulid.Parse(value);
            return id != default && string.Equals(id.ToString(), value, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record Entry(string SessionId, string BearerToken, DateTimeOffset Expires);
}
