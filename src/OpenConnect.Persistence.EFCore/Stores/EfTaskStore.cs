using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Stores;

internal sealed class EfTaskStore<TContext>(TContext context) : ITaskStore, ITaskLifecycleStore where TContext : DbContext
{
    public async Task<TaskRecord> AcceptAsync(TaskAcceptance acceptance, CancellationToken cancellationToken = default)
    {
        var id = UlidGuidMapper.ToGuid(acceptance.TaskId.Value);
        var tenant = UlidGuidMapper.Scope(acceptance.TenantId.Value);
        var principal = UlidGuidMapper.Scope(acceptance.PrincipalId.Value);
        if (acceptance.SessionId is { } suppliedSession && suppliedSession.Value == default)
            throw new ArgumentException("The task session must be non-default.", nameof(acceptance));
        var session = acceptance.SessionId is { } sessionId ? UlidGuidMapper.ToGuid(sessionId.Value) : Guid.Empty;
        if (acceptance.SessionId is not null && !await context.Set<SessionEntity>().AsNoTracking()
            .AnyAsync(x => x.SessionId == session && x.TenantScope == tenant && x.PrincipalScope == principal, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The task session is unavailable for this scope.");
        var existing = await context.Set<TaskEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.ClientTaskId == acceptance.IdempotencyKey && x.TenantScope == tenant && x.PrincipalScope == principal, cancellationToken).ConfigureAwait(false);
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{acceptance.TaskId}:{acceptance.IdempotencyKey}"))).ToLowerInvariant();
        if (existing is not null)
        {
            if (existing.TaskId != id || (acceptance.SessionId is not null && existing.SessionId != session))
                throw new InvalidOperationException($"{ErrorCodes.Conflict}: idempotency key already belongs to another task.");
            return new(acceptance.TaskId, acceptance.TenantId, acceptance.PrincipalId, Enum.Parse<AgentRunState>(existing.State));
        }
        var entity = new TaskEntity { TaskId = id, TenantScope = tenant, PrincipalScope = principal, SessionId = session, ClientTaskId = acceptance.IdempotencyKey, WorkloadScope = "", AgentId = "unassigned", State = nameof(AgentRunState.Accepted), Version = 1, CanonicalHash = hash, CreatedUtc = DateTime.UtcNow };
        context.Add(entity);
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new(acceptance.TaskId, acceptance.TenantId, acceptance.PrincipalId, AgentRunState.Accepted);
        }
        catch (DbUpdateException ex) when (EfProviderErrors.IsUniqueConstraintViolation(ex))
        {
            context.Entry(entity).State = EntityState.Detached;
            // Inside an ambient transaction a unique-index violation can abort the surrounding transaction
            // (for example on PostgreSQL), so callers must retry the whole unit of work.
            if (context.Database.CurrentTransaction is not null)
                throw new InvalidOperationException($"{ErrorCodes.EfConcurrencyConflict}: concurrent task acceptance inside an ambient transaction; retry the whole unit of work.");

            var raced = await context.Set<TaskEntity>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.ClientTaskId == acceptance.IdempotencyKey && x.TenantScope == tenant && x.PrincipalScope == principal, cancellationToken)
                .ConfigureAwait(false);
            if (raced is null || raced.TaskId != id || (acceptance.SessionId is not null && raced.SessionId != session))
                throw new InvalidOperationException($"{ErrorCodes.Conflict}: idempotency key already belongs to another task.");
            return new(acceptance.TaskId, acceptance.TenantId, acceptance.PrincipalId, Enum.Parse<AgentRunState>(raced.State));
        }
    }

    public async Task<TaskRecord?> GetAsync(TaskId taskId, CancellationToken cancellationToken = default)
    {
        var e = await context.Set<TaskEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.TaskId == UlidGuidMapper.ToGuid(taskId.Value), cancellationToken).ConfigureAwait(false);
        if (e is null)
            return null;
        return new(taskId, new(Ulid.Parse(e.TenantScope)), new(Ulid.Parse(e.PrincipalScope)), Enum.Parse<AgentRunState>(e.State));
    }

    public async Task<TaskRecord?> GetByIdempotencyKeyAsync(string clientTaskId, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken = default)
    {
        var t = UlidGuidMapper.Scope(tenant.Value);
        var p = UlidGuidMapper.Scope(principal.Value);
        var e = await context.Set<TaskEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.ClientTaskId == clientTaskId && x.TenantScope == t && x.PrincipalScope == p, cancellationToken).ConfigureAwait(false);
        return e is null ? null : new(new(UlidGuidMapper.FromGuid(e.TaskId)), tenant, principal, Enum.Parse<AgentRunState>(e.State));
    }

    public async Task<TaskRecord?> TransitionAsync(TaskId taskId, TenantId tenantId, PrincipalId principalId, AgentRunState expectedState, AgentRunState newState, CancellationToken cancellationToken = default)
    {
        if (!IsAllowedTransition(expectedState, newState))
            throw new ArgumentException($"Transition from {expectedState} to {newState} is not allowed.", nameof(newState));

        var taskGuid = UlidGuidMapper.ToGuid(taskId.Value);
        var tenant = UlidGuidMapper.Scope(tenantId.Value);
        var principal = UlidGuidMapper.Scope(principalId.Value);
        DateTime? completedUtc = newState is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled
            ? DateTime.UtcNow
            : null;
        var affected = await context.Set<TaskEntity>()
            .Where(x => x.TaskId == taskGuid && x.TenantScope == tenant && x.PrincipalScope == principal && x.State == expectedState.ToString())
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.State, newState.ToString())
                .SetProperty(x => x.Version, x => x.Version + 1)
                .SetProperty(x => x.CompletedUtc, x => x.CompletedUtc ?? completedUtc), cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
            return null;

        // Observe the current scoped state after the successful compare-and-set. A later
        // lifecycle update may already have advanced it, so this is not necessarily newState.
        var persisted = await context.Set<TaskEntity>().AsNoTracking().SingleOrDefaultAsync(
            x => x.TaskId == taskGuid && x.TenantScope == tenant && x.PrincipalScope == principal,
            cancellationToken).ConfigureAwait(false);
        // The row may have been deleted after our successful CAS; that does not undo success,
        // and null is reserved for a failed initial match.
        return persisted is null
            ? new(taskId, tenantId, principalId, newState)
            : new(taskId, tenantId, principalId, Enum.Parse<AgentRunState>(persisted.State));
    }

    private static bool IsAllowedTransition(AgentRunState current, AgentRunState next) =>
        (current, next) is (AgentRunState.Accepted, AgentRunState.Running or AgentRunState.Cancelled or AgentRunState.Failed)
            or (AgentRunState.Running, AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled);
}
