using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Hosting.AspNetCore;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class StorageCancellationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Status_read_preserves_cancellation_wrapped_as_io_failure(bool sessionRead)
    {
        using var cancellation = new CancellationTokenSource();
        using var services = new ServiceCollection().AddSingleton<ISessionStore>(new CancelingSessionStore(cancellation))
            .AddSingleton<ITaskStore>(new CancelingTaskStore(cancellation)).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", Ulid.NewUlid().ToString()),
            new Claim(ClaimTypes.NameIdentifier, Ulid.NewUlid().ToString())], "test"));
        var id = Ulid.NewUlid().ToString();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (sessionRead)
                await EndpointRouteBuilderExtensions.HandleGetSessionAsync(id, context, new InMemorySessionStore(), cancellation.Token);
            else
                await EndpointRouteBuilderExtensions.HandleGetTaskAsync(id, context, new InMemoryTaskStore(), cancellation.Token);
        });
    }

    private sealed class CancelingSessionStore(CancellationTokenSource cancellation) : ISessionStore
    {
        public Task<OpenConnect.Abstractions.Persistence.SessionRecord?> GetAsync(SessionId sessionId, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default)
        { cancellation.Cancel(); throw new IOException("wrapped cancellation"); }
        public Task<OpenConnect.Abstractions.Persistence.SessionRecord> UpsertAsync(OpenConnect.Abstractions.Persistence.SessionRecord record, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class CancelingTaskStore(CancellationTokenSource cancellation) : ITaskStore
    {
        public Task<TaskRecord?> GetAsync(TaskId taskId, CancellationToken cancellationToken = default)
        { cancellation.Cancel(); throw new IOException("wrapped cancellation"); }
        public Task<TaskRecord> AcceptAsync(TaskAcceptance acceptance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TaskRecord?> GetByIdempotencyKeyAsync(string clientTaskId, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
