using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Privacy;

namespace OpenConnect.Hosting.AspNetCore.Execution;

/// <summary>Opt-in registration for bounded, process-local HTTP task execution.</summary>
public static class HostTaskExecutionServiceCollectionExtensions
{
    /// <summary>Registers bounded in-memory execution. A native executor and authorizer must be registered separately.</summary>
    /// <remarks>Queue capacity and process-lifetime retained-task capacity are separate limits. No automatic eviction or durability is provided.</remarks>
    public static IServiceCollection AddOpenConnectTaskExecution(this IServiceCollection services, Action<OpenConnectTaskExecutionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new OpenConnectTaskExecutionOptions();
        configure?.Invoke(options);
        if (options.Capacity < 1 || options.WorkerConcurrency < 1 || options.WorkerConcurrency > 64 || options.MaxRetainedTasks < 1)
            throw new ArgumentOutOfRangeException(nameof(configure), "Capacity and retained task limit must be positive; worker concurrency must be between 1 and 64.");
        services.EnsureHostPrivacyServices();
        services.AddOpenConnectRulesDetector();
        services.AddSingleton(options);
        services.TryAddSingleton<InMemoryTaskStore>();
        services.TryAddSingleton<ITaskLifecycleStore>(provider => provider.GetRequiredService<InMemoryTaskStore>());
        services.TryAddSingleton<InMemorySessionStore>();
        services.TryAddSingleton<IClientInteractionBroker>(provider => new ScreenedClientInteractionBroker(
            provider.GetRequiredService<InMemorySessionStore>(),
            provider.GetService<IEgressGate>()));
        services.AddSingleton<ExecutionQueue>();
        services.AddSingleton<ExecutionRuntimeState>();
        services.AddSingleton<DurableToolExecutionTracker>();
        services.AddSingleton<IHostTaskExecutionDispatcher, HostTaskExecutionDispatcher>();
        services.AddHostedService<HostTaskExecutionWorker>();
        return services;
    }
}

internal sealed class ExecutionQueue
{
    public ExecutionQueue(OpenConnectTaskExecutionOptions options)
    {
        Channel = System.Threading.Channels.Channel.CreateBounded<ExecutionWork>(new BoundedChannelOptions(options.Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = options.WorkerConcurrency == 1, SingleWriter = false });
        Slots = new SemaphoreSlim(options.Capacity, options.Capacity);
    }
    public Channel<ExecutionWork> Channel { get; }
    public SemaphoreSlim Slots { get; }
    public object AdmissionGate { get; } = new();
    public CancellationTokenSource Shutdown { get; } = new();
    public bool Closing { get; set; }
}

internal sealed record ExecutionWork(HostTaskExecution Input, TaskRecord Record, CancellationTokenSource Cancellation);
internal sealed class ExecutionRuntimeState
{
    public System.Collections.Concurrent.ConcurrentDictionary<Ulid, ExecutionWork> Active { get; } = new();
}

internal interface IHostTaskExecutionDispatcher
{
    Task<AdmissionResult> AcceptAsync(TaskRequest request, string key, string fingerprint, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken, HostTaskOrigin origin = HostTaskOrigin.NonInteractive);
    Task<TaskRecord?> CancelAsync(Ulid taskId, CancellationToken cancellationToken);
}

internal sealed record AdmissionResult(ExecutionAdmissionStatus Status, TaskRecord? Task);
internal enum ExecutionAdmissionStatus { Accepted, Conflict, Unavailable }
