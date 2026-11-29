using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Agents.Execution;
using OpenConnect.Privacy;

namespace OpenConnect.Hosting.AspNetCore.Execution;

/// <summary>Bridges accepted host tasks to durable Microsoft Agent Framework conversation turns.</summary>
public sealed class MafHostTaskExecutor : IHostTaskExecutor
{
    private readonly IHostTaskAgentExecutionFactory _factory;
    private readonly InMemorySessionStore? _sessions;
    private readonly IServiceScopeFactory? _scopeFactory;

    /// <summary>Creates an executor that requires an explicit trusted host execution factory.</summary>
    /// <remarks>This compatibility constructor does not publish response events. Supply a session store to publish them.</remarks>
    public MafHostTaskExecutor(IHostTaskAgentExecutionFactory factory) =>
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>Creates an executor that also publishes completed responses to the owning session.</summary>
    public MafHostTaskExecutor(IHostTaskAgentExecutionFactory factory, InMemorySessionStore sessions)
        : this(factory) => _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));

    internal MafHostTaskExecutor(IHostTaskAgentExecutionFactory factory, InMemorySessionStore? sessions, IServiceScopeFactory? scopeFactory)
        : this(factory)
    {
        _sessions = sessions;
        _scopeFactory = scopeFactory;
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(HostTaskExecution task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        if (_sessions is not null)
        {
            var session = _sessions.Get(task.SessionId.Value);
            var matched = session is not null && session.TenantId == task.TenantId && session.PrincipalId == task.PrincipalId;
            if (!matched && _scopeFactory is not null)
            {
                using var scope = _scopeFactory.CreateScope();
                var durableSessions = scope.ServiceProvider.GetService<ISessionStore>();
                if (durableSessions is not null)
                {
                    var durable = await durableSessions.GetAsync(task.SessionId, task.TenantId, task.PrincipalId, cancellationToken).ConfigureAwait(false);
                    matched = durable is not null && durable.Id == task.SessionId && durable.TenantId == task.TenantId &&
                        durable.PrincipalId == task.PrincipalId && _sessions.TryRestore(durable);
                }
            }
            if (!matched)
                throw new UnauthorizedAccessException("The task session does not match the accepted scope.");
        }
        var execution = await _factory.CreateAsync(task, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The host execution factory returned no execution.");
        using (execution)
        {
            ValidateScope(task, execution);
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, execution.Context.CancellationToken);
            var streamVoiceDeltas = _sessions is not null
                && task.IdempotencyKey.StartsWith("voice:", StringComparison.Ordinal);
            var response = streamVoiceDeltas
                ? await execution.Runner.TurnDurableStreamingAsync(
                    task.Message,
                    execution.Context,
                    execution.IsExecutionRevoked,
                    execution.PersistenceContext,
                    onTextDelta: async (delta, ct) =>
                    {
                        if (string.IsNullOrEmpty(delta))
                            return;
                        ct.ThrowIfCancellationRequested();
                        if (await execution.IsExecutionRevoked(execution.Context, ct).ConfigureAwait(false))
                            throw new UnauthorizedAccessException("The task execution was revoked before response delta publication.");
                        await _sessions!.AppendTaskEventAsync(task.SessionId.Value, task.TaskId, "message.delta", delta, ct)
                            .ConfigureAwait(false);
                    },
                    cancellationToken: linkedCancellation.Token).ConfigureAwait(false)
                : await execution.Runner.TurnDurableAsync(task.Message, execution.Context,
                    execution.IsExecutionRevoked, execution.PersistenceContext, linkedCancellation.Token).ConfigureAwait(false);
            if (_sessions is not null && !string.IsNullOrWhiteSpace(response.Text))
            {
                linkedCancellation.Token.ThrowIfCancellationRequested();
                if (await execution.IsExecutionRevoked(execution.Context, linkedCancellation.Token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("The task execution was revoked before response publication.");
                if (_scopeFactory is not null)
                {
                    using var scope = _scopeFactory.CreateScope();
                    if (scope.ServiceProvider.GetService<IEventJournal>() is { } journal)
                    {
                        var gate = scope.ServiceProvider.GetService<IEgressGate>()
                            ?? throw new PrivacyBlockedException("Response persistence is unavailable.");
                        EgressDecision decision;
                        try
                        {
                            decision = await gate.EvaluateAsync(response.Text,
                                new EgressContext(task.TenantId, task.PrincipalId, task.SessionId, EgressDestination.Output),
                                linkedCancellation.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested) { throw; }
                        catch { throw new PrivacyBlockedException("Response persistence was blocked by privacy policy."); }
                        if (decision is null || !decision.Allowed ||
                            decision.Action is not (SecurityPolicyAction.Allow or SecurityPolicyAction.Mask or SecurityPolicyAction.Redact) ||
                            !string.Equals(decision.SanitizedContent, response.Text, StringComparison.Ordinal))
                            throw new PrivacyBlockedException("Response persistence was blocked by privacy policy.");
                        if (await execution.IsExecutionRevoked(execution.Context, linkedCancellation.Token).ConfigureAwait(false))
                            throw new UnauthorizedAccessException("The task execution was revoked before response publication.");
                        // The durable stream stores the complete, screened reply as one delta;
                        // transient voice deltas remain process-local and are not replayed.
                        var payload = JsonSerializer.Serialize(new { data = response.Text, taskId = task.TaskId.Value.ToString() });
                        if (journal is not IConditionalTaskEventJournal conditional)
                            throw new InvalidOperationException("Atomic task output persistence is unavailable.");
                        if (!await conditional.AppendIfRunningAsync(new EventRecord(task.SessionId, 0, "message.delta", payload)
                            { TaskId = task.TaskId.Value.ToString() }, task.TenantId, task.PrincipalId, linkedCancellation.Token).ConfigureAwait(false))
                            throw new InvalidOperationException("The task is no longer running.");
                    }
                }
                await _sessions.AppendTaskEventAsync(task.SessionId.Value, task.TaskId, "message", response.Text,
                    linkedCancellation.Token).ConfigureAwait(false);
            }
        }
    }

    private static void ValidateScope(HostTaskExecution task, HostTaskAgentExecution execution)
    {
        var context = execution.Context;
        var binding = execution.PersistenceContext.Binding;
        if (context.IdentityKind != AgentIdentityMode.ActiveUser ||
            context.TaskId != task.TaskId || context.SessionId != task.SessionId ||
            !StringComparer.Ordinal.Equals(context.TenantScope, task.TenantId.Value.ToString()) ||
            !StringComparer.Ordinal.Equals(context.PrincipalOrWorkloadScope, task.PrincipalId.Value.ToString()) ||
            binding.TenantId != task.TenantId || binding.PrincipalId != task.PrincipalId ||
            binding.SessionId != task.SessionId ||
            !StringComparer.Ordinal.Equals(context.TenantScope, binding.TenantId.Value.ToString()) ||
            !StringComparer.Ordinal.Equals(context.PrincipalOrWorkloadScope, binding.PrincipalId.Value.ToString()))
            throw new UnauthorizedAccessException("The host execution scope does not match the accepted task.");
    }
}
