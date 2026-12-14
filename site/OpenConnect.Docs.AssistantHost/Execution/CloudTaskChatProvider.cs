using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Client.Cloud;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.Cloud;
using OpenConnect.Hosting.AspNetCore.Execution;

namespace OpenConnect.Docs.AssistantHost.Execution;

internal interface IProductionTaskChatProvider : IDocumentationTaskChatProvider
{
    ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken);
}

internal sealed class CloudGatewayTransport : IDisposable
{
    internal CloudGatewayTransport(IConfiguration configuration, SecurityWorkerMtlsTransport transport)
    {
        if (configuration.GetValue<bool>("Workers:MutualTls:Enabled") != true ||
            !Uri.TryCreate(configuration["OpenConnect:Cloud:GatewayOrigin"], UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.AbsolutePath != "/" || !string.IsNullOrEmpty(origin.UserInfo) ||
            !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment))
            throw new InvalidOperationException("Cloud gateway transport configuration is invalid.");
        // Each operation supplies its own bounded cancellation token: readiness has
        // a probe timeout and inference is limited by the task's execution deadline.
        Client = new HttpClient(transport.Handler, disposeHandler: false) { BaseAddress = origin, Timeout = Timeout.InfiniteTimeSpan };
    }
    internal HttpClient Client { get; }
    public void Dispose() => Client.Dispose();
}

internal sealed class CloudTaskChatProvider(Func<CloudDelegatedCredentialClient> credentials, Func<HttpClient> gatewayClient,
    MetaReasoningModelConfig model, TimeProvider clock, ILogger<CloudTaskChatProvider> logger) : IProductionTaskChatProvider
{
    public async ValueTask<IChatClient> CreateAsync(HostTaskExecution task, CancellationToken cancellationToken)
    {
        var secret = await credentials().IssueAsync(task, cancellationToken).ConfigureAwait(false);
        var gateway = gatewayClient();
        var origin = gateway.BaseAddress ?? throw new InvalidOperationException("Cloud gateway transport is unavailable.");
        var options = Options.Create(new OpenConnectCloudOptions { Endpoint = origin, ApiKey = secret });
        var deadline = clock.GetUtcNow().AddMinutes(3);
        if (task.Authorization is null)
            throw new UnauthorizedAccessException("Task authorization is unavailable.");
        if (task.Authorization.ExpiresAtUtc < deadline)
            deadline = task.Authorization.ExpiresAtUtc;
        return new CloudGatewayChatClient(
            new OpenConnectCloudClient(gateway, options, egressApproval: new ScopedChatEgressApproval(origin, deadline, clock)),
            model.ModelId,
            deadline,
            clock);
    }

    internal sealed class ScopedChatEgressApproval(Uri origin, DateTimeOffset deadline, TimeProvider clock) : IOpenConnectCloudEgressApproval
    {
        public ValueTask<bool> ApproveAsync(CloudEgressRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var approved = string.Equals(request.Capability, "inference.chat", StringComparison.Ordinal) &&
                Uri.Compare(request.Endpoint, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0 &&
                clock.GetUtcNow() < deadline;
            return ValueTask.FromResult(approved);
        }
    }

    public async ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        try
        {
            var gateway = gatewayClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "cloud/v1/health/ready");
            using var response = await gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 4096 ||
                response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentType?.MediaType != "application/json")
                return false;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[4097];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (count == 0)
                    break;
                length += count;
            }
            if (length > 4096)
                return false;
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, length));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var fields = doc.RootElement.EnumerateObject().ToArray();
            return fields.Count(x => x.NameEquals("status")) == 1 && fields.Count(x => x.NameEquals("capabilities")) == 1 &&
                doc.RootElement.GetProperty("status").ValueKind == JsonValueKind.String && doc.RootElement.GetProperty("status").GetString() == "ready" &&
                doc.RootElement.GetProperty("capabilities").ValueKind == JsonValueKind.Array &&
                doc.RootElement.GetProperty("capabilities").EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "inference.chat");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // Readiness stays fail-closed, but activation, configuration, and transport failures
            // must be diagnosable instead of collapsing into an unexplained "reasoning_unavailable".
            logger.LogWarning(exception, "Cloud gateway reasoning readiness probe failed.");
            return false;
        }
    }
}
