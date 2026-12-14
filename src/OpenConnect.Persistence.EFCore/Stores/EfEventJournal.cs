using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Transactions;

namespace OpenConnect.Persistence.EFCore.Stores;

internal sealed class EfEventJournal<TContext>(TContext context) : IEventJournal, IConditionalTaskEventJournal where TContext : DbContext
{
    private const int MaxSequenceAttempts = 64;
    private const int ReplayPageSize = 200;

    public async Task<bool> AppendIfRunningAsync(EventRecord @event, TenantId tenantId, PrincipalId principalId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (@event.TaskId is null || !ValidTaskId(@event.TaskId))
            throw new ArgumentException("A valid event task identifier is required.", nameof(@event));
        var task = UlidGuidMapper.ToGuid(Ulid.Parse(@event.TaskId));
        var session = UlidGuidMapper.ToGuid(@event.SessionId.Value);
        var tenant = UlidGuidMapper.Scope(tenantId.Value);
        var principal = UlidGuidMapper.Scope(principalId.Value);
        return await new EfUnitOfWork<TContext>(context).ExecuteAsync(async ct =>
        {
            // The no-op update locks the task row until the append commits, fencing terminal transitions.
            var matched = await context.Set<TaskEntity>().Where(row => row.TaskId == task && row.SessionId == session &&
                row.TenantScope == tenant && row.PrincipalScope == principal && row.State == nameof(AgentRunState.Running))
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.State, row => row.State), ct).ConfigureAwait(false);
            if (matched == 0)
                return false;
            await AppendAsync(@event, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AppendAsync(EventRecord @event, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (context.Database.CurrentTransaction is null)
            return await new EfUnitOfWork<TContext>(context)
                .ExecuteAsync(ct => AppendAsync(@event, ct), cancellationToken).ConfigureAwait(false);
        if (@event.TaskId is not null && !ValidTaskId(@event.TaskId))
            throw new ArgumentException("The event task identifier is invalid.", nameof(@event));
        var session = UlidGuidMapper.ToGuid(@event.SessionId.Value);
        var owner = await context.Set<SessionEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == session, cancellationToken).ConfigureAwait(false);
        if (owner is null)
            throw new KeyNotFoundException("session_not_found");
        if (context.Database.CurrentTransaction is not null)
        {
            // Transactional appends must serialize their sequence allocation per session.
            // Otherwise a unique-index conflict aborts the entire surrounding unit of work.
            await context.Set<SessionEntity>().Where(x => x.SessionId == session && x.TenantScope == owner.TenantScope)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.Version, x => x.Version), cancellationToken)
                .ConfigureAwait(false);
        }
        if (@event.TaskId is not null)
        {
            var task = UlidGuidMapper.ToGuid(Ulid.Parse(@event.TaskId));
            if (!await context.Set<TaskEntity>().AsNoTracking().AnyAsync(x => x.TaskId == task && x.SessionId == session &&
                x.TenantScope == owner.TenantScope && x.PrincipalScope == owner.PrincipalScope, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The event task is unavailable for this session.");
        }

        var set = context.Set<EventEntity>();
        // OC2-D-DATA-017: the session row lock serializes sequence allocation and the unique index
        // remains the final fence against writers that do not use this journal.
        for (var attempt = 0; ; attempt++)
        {
            var max = await set.AsNoTracking().Where(x => x.SessionId == session).Select(x => (long?)x.Sequence).MaxAsync(cancellationToken).ConfigureAwait(false) ?? 0;
            var sequence = max + 1;
            // EF-02H session-anchored tenant stamping; caller is responsible for payload sanitization.
            var row = new EventEntity { EventId = Guid.NewGuid(), TenantScope = owner.TenantScope, SessionId = session, Sequence = sequence, EventType = @event.Type, SanitizedPayload = @event.Data, OccurredUtc = DateTime.UtcNow, CorrelationId = null, TaskId = @event.TaskId };
            set.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return sequence;
            }
            catch (DbUpdateException) when (context.Database.CurrentTransaction is null && attempt < MaxSequenceAttempts)
            {
                context.Entry(row).State = EntityState.Detached;
                var taken = await set.AsNoTracking().AnyAsync(x => x.TenantScope == owner.TenantScope && x.SessionId == session && x.Sequence == sequence, cancellationToken).ConfigureAwait(false);
                if (!taken)
                    throw;
            }
            catch (DbUpdateException) when (context.Database.CurrentTransaction is not null)
            {
                context.Entry(row).State = EntityState.Detached;
                throw new InvalidOperationException($"{ErrorCodes.EfConcurrencyConflict}: concurrent event append inside an ambient transaction; retry the whole unit of work.");
            }
        }
    }

    private static bool ValidTaskId(string value)
    {
        try
        {
            var parsed = Ulid.Parse(value);
            return parsed != default && string.Equals(parsed.ToString(), value, StringComparison.Ordinal);
        }
        catch (FormatException) { return false; }
    }

    public async IAsyncEnumerable<EventRecord> ReplayAsync(SessionId sessionId, long afterSequence = 0, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var session = UlidGuidMapper.ToGuid(sessionId.Value);
        var owner = await context.Set<SessionEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == session, cancellationToken).ConfigureAwait(false);
        if (owner is null)
            yield break;

        var scoped = context.Set<EventEntity>().AsNoTracking()
            .Where(x => x.SessionId == session && x.TenantScope == owner.TenantScope);
        // Capture a finite upper bound when enumeration starts; later appends belong to the next replay.
        var highWater = await scoped.Select(x => (long?)x.Sequence).MaxAsync(cancellationToken).ConfigureAwait(false);
        if (highWater is not long upperSequence)
            yield break;

        var cursor = afterSequence;
        while (cursor < upperSequence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = await scoped.Where(x => x.Sequence > cursor && x.Sequence <= upperSequence)
                .OrderBy(x => x.Sequence)
                .Take(ReplayPageSize)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (rows.Count == 0)
                yield break;

            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new EventRecord(sessionId, row.Sequence, row.EventType, row.SanitizedPayload)
                {
                    TaskId = row.TaskId,
                    StoredEventId = row.EventId,
                    StoredOccurredAt = new DateTimeOffset(DateTime.SpecifyKind(row.OccurredUtc, DateTimeKind.Utc))
                };
            }
            cursor = rows[^1].Sequence;
        }
    }
}
