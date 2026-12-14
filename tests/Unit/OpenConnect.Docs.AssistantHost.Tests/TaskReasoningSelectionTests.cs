using Microsoft.Extensions.AI;
using OpenConnect.Abstractions;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Hosting.AspNetCore.Execution;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class TaskReasoningSelectionTests
{
    [Fact]
    public async Task RevokedTaskCannotObtainAReasoningClient()
    {
        var provider = new RecordingProvider();
        var factory = CreateFactory(new Authorizer(denyCall: 1), provider);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => factory.CreateAsync(Task(), default));
        Assert.Null(provider.Task);
    }

    [Fact]
    public async Task RevocationDuringClientSelectionPreventsExecution()
    {
        var provider = new RecordingProvider();
        var task = Task();
        var factory = CreateFactory(new Authorizer(denyCall: 2), provider);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => factory.CreateAsync(task, default));
        Assert.Same(task, provider.Task);
    }

    [Fact]
    public async Task ProductionDoesNotUseAnUnmeteredClientWhenCloudReasoningIsUnavailable()
    {
        var provider = new UnavailableProductionTaskChatProvider();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.CreateAsync(Task(), default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await provider.CreateAsync(Task(), canceled.Token));
    }

    private static DocumentationExecutionInputsFactory CreateFactory(Authorizer authorizer, RecordingProvider provider) =>
        new(null!, provider, null!, null!, null!, null!, authorizer);

    private static HostTaskExecution Task() => new(new TaskId(Ulid.NewUlid()), new TenantId(Ulid.NewUlid()),
        new PrincipalId(Ulid.NewUlid()), new SessionId(Ulid.NewUlid()), "message", "request");

    private sealed class Authorizer(int denyCall) : IHostTaskExecutionAuthorizer
    {
        private int _calls;
        public Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken)
        {
            if (++_calls == denyCall)
                throw new UnauthorizedAccessException();
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    private sealed class RecordingProvider : IDocumentationTaskChatProvider
    {
        public HostTaskExecution? Task { get; private set; }
        public ValueTask<IChatClient> CreateAsync(HostTaskExecution task, CancellationToken cancellationToken)
        {
            Task = task;
            return ValueTask.FromResult<IChatClient>(null!);
        }
    }
}
