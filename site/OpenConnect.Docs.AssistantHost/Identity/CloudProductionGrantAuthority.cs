using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

// The injected client must be configured with the dedicated host certificate
// and validated Cloud server trust before this authority is registered.
internal sealed class CloudProductionGrantAuthority(HttpClient client, ISessionStore sessions, TimeProvider clock,
    IProductionDeviceStateReader? devices = null) : IProductionGrantAuthority
{
    public async ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryOrigin(out var origin))
            return false;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/cloud/internal/v1/application-grants/ready"));
        return await SendDecisionAsync(request, "ready", cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ValidDeviceGrant(grant))
        {
            if (!IsMobileRoute(context.Request.Method, context.Request.Path))
                return false;
            return await IsDeviceGrantActiveAsync(grant, cancellationToken).ConfigureAwait(false);
        }
        if (!ValidGrant(grant))
            return false;
        if (IsEnrollmentRoute(context.Request.Method, context.Request.Path))
            return await CheckCloudAsync(grant, cancellationToken, requireStepUp: true).ConfigureAwait(false);
        if (!IsAllowedRoute(context.Request.Method, context.Request.Path))
            return false;
        return await CheckCloudAsync(grant, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<bool> IsDeviceGrantActiveAsync(ScopedIdentityGrant grant, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValidDeviceGrant(grant) && devices is not null &&
            await devices.IsActiveAsync(grant, cancellationToken).ConfigureAwait(false) &&
            await CheckCloudAsync(grant, cancellationToken).ConfigureAwait(false) &&
            await devices.IsActiveAsync(grant, cancellationToken).ConfigureAwait(false) && grant.ExpiresAtUtc > clock.GetUtcNow();
    }

    internal async ValueTask<bool> IsMessagingRecipientAsync(ScopedIdentityGrant grant, HttpContext context, PrincipalId target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidDeviceGrant(grant) || target == default || !TryOrigin(out var origin) ||
            !await IsAuthorizedAsync(grant, context, cancellationToken).ConfigureAwait(false))
            return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/cloud/internal/v1/application-grants/messaging-recipient"));
        request.Content = JsonContent.Create(new
        {
            grant = new
            {
                tenantId = grant.CloudTenantId,
                applicationId = Guid.ParseExact(grant.ApplicationId, "D"),
                principalId = grant.PrincipalId.Value.ToString(),
                tokenId = grant.TokenId,
                scope = grant.Scope,
                deviceId = grant.DeviceId,
                expiresAtUnix = grant.ExpiresAtUtc.ToUnixTimeSeconds()
            },
            targetPrincipalId = target.Value.ToString()
        });
        return await SendDecisionAsync(request, "authorized", cancellationToken).ConfigureAwait(false) &&
            await IsAuthorizedAsync(grant, context, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var binding = task.Authorization;
        if (!ValidGrant(grant) || binding is null || task.TenantId != grant.HostTenantId || task.PrincipalId != grant.PrincipalId ||
            binding.CloudTenantId != grant.CloudTenantId || binding.ApplicationId != grant.ApplicationId || binding.TokenId != grant.TokenId ||
            binding.DeviceId != grant.DeviceId || binding.Scope != grant.Scope || binding.ExpiresAtUtc != grant.ExpiresAtUtc ||
            task.SessionId == default || task.TaskId == default)
            return false;
        var session = await sessions.GetAsync(task.SessionId, task.TenantId, task.PrincipalId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.Id != task.SessionId || session.TenantId != task.TenantId || session.PrincipalId != task.PrincipalId)
            return false;
        return await CheckCloudAsync(grant, cancellationToken).ConfigureAwait(false);
    }

    private bool ValidGrant(ScopedIdentityGrant grant) => grant is not null && grant.CloudTenantId != Guid.Empty &&
        CloudTenantIdentity.ToHostTenantId(grant.CloudTenantId) == grant.HostTenantId && grant.PrincipalId != default &&
        Guid.TryParseExact(grant.ApplicationId, "D", out var applicationId) && applicationId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(grant.TokenId) && grant.TokenId.Length <= 256 &&
        grant.Scope == "docs.assistant" && grant.DeviceId is null && grant.ExpiresAtUtc > clock.GetUtcNow();

    private bool ValidDeviceGrant(ScopedIdentityGrant grant) => grant is not null && grant.CloudTenantId != Guid.Empty &&
        CloudTenantIdentity.ToHostTenantId(grant.CloudTenantId) == grant.HostTenantId && grant.PrincipalId != default &&
        Guid.TryParseExact(grant.ApplicationId, "D", out var applicationId) && applicationId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(grant.TokenId) && grant.TokenId.Length <= 256 && grant.Scope == "messaging.device" &&
        grant.DeviceId is { Length: 26 } && Identifier(grant.DeviceId) && grant.ExpiresAtUtc > clock.GetUtcNow();

    private async Task<bool> CheckCloudAsync(ScopedIdentityGrant grant, CancellationToken cancellationToken, bool requireStepUp = false)
    {
        if (!TryOrigin(out var origin))
            return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, requireStepUp
            ? "/cloud/internal/v1/application-grants/step-up-check" : "/cloud/internal/v1/application-grants/check"));
        request.Content = JsonContent.Create(new
        {
            tenantId = grant.CloudTenantId,
            applicationId = Guid.ParseExact(grant.ApplicationId, "D"),
            principalId = grant.PrincipalId.Value.ToString(),
            tokenId = grant.TokenId,
            scope = grant.Scope,
            deviceId = grant.DeviceId,
            expiresAtUnix = grant.ExpiresAtUtc.ToUnixTimeSeconds()
        });
        var allowed = await SendDecisionAsync(request, "authorized", cancellationToken).ConfigureAwait(false);
        return allowed && grant.ExpiresAtUtc > clock.GetUtcNow();
    }

    private bool TryOrigin(out Uri origin)
    {
        origin = client.BaseAddress!;
        return origin is { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/" } &&
            string.IsNullOrEmpty(origin.UserInfo) && string.IsNullOrEmpty(origin.Query) && string.IsNullOrEmpty(origin.Fragment);
    }

    private async Task<bool> SendDecisionAsync(HttpRequestMessage request, string property, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 1024 ||
                response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentType?.MediaType != "application/json")
                return false;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[1025];
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                length += read;
            }
            if (length > 1024)
                return false;
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var fields = document.RootElement.EnumerateObject().ToArray();
            return fields.Length == 1 && fields[0].NameEquals(property) && fields[0].Value.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }

    private static bool IsAllowedRoute(string method, PathString path)
    {
        var value = path.Value;
        if (value is null || value.Contains('%') || value.Contains('\\') || value.Contains("//", StringComparison.Ordinal))
            return false;
        if (method == "GET" && value is "/openconnect/v1/capabilities" or "/openconnect/v1/capabilities/ready" or
            "/openconnect/v1/components" or "/openconnect/v1/health/ready" or "/openconnect/v1/voice/status" or
            "/openconnect/v1/liveui/inference/worker/availability" or "/internal/docs/voice/model-ready")
            return true;
        if (method == "POST" && value is "/openconnect/v1/sessions" or "/openconnect/v1/tasks" or
            "/openconnect/v1/minicomposer/tasks" or "/openconnect/v1/speech/synthesize" or "/openconnect/v1/liveui/inference/plan")
            return true;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || parts[0] != "openconnect" || parts[1] != "v1")
            return false;
        if (parts[2] == "sessions" && Identifier(parts[3]))
            return method == "GET" && (parts.Length == 4 || parts.Length == 5 && parts[4] == "events") ||
                method == "POST" && parts.Length == 6 && parts[4] == "liveui" && parts[5] == "responses";
        if (parts[2] == "tasks" && Identifier(parts[3]))
            return method == "GET" && (parts.Length == 4 || parts.Length == 6 && parts[4] == "tools" && Identifier(parts[5])) ||
                method == "POST" && parts.Length == 5 && parts[4] == "cancel";
        return method == "GET" && parts.Length == 5 && parts[2] == "voice" && parts[3] == "realtime" && Identifier(parts[4]);
    }

    internal static bool IsEnrollmentRoute(string method, PathString path)
    {
        var value = path.Value;
        if (value is null || value.Contains('%') || value.Contains('\\') || value.Contains("//", StringComparison.Ordinal))
            return false;
        if (method == "POST" && value == "/openconnect/v1/devices/enrollment")
            return true;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 6 && method == "POST" && parts[0] == "openconnect" && parts[1] == "v1" &&
            parts[2] == "devices" && parts[3] == "enrollment" && Identifier(parts[4]) && parts[5] == "confirm")
            return true;
        return parts.Length == 4 && method == "DELETE" && parts[0] == "openconnect" && parts[1] == "v1" &&
            parts[2] == "devices" && Identifier(parts[3]);
    }

    private static bool IsMobileRoute(string method, PathString path)
    {
        var value = path.Value;
        if (value is null || value.Contains('%') || value.Contains('\\') || value.Contains("//", StringComparison.Ordinal))
            return false;
        if (method == "GET" && value is "/openconnect/v1/agents/discover" or "/openconnect/v1/devices" or
            "/openconnect/v1/messaging/conversations" or "/openconnect/v1/messaging/keys/packages" or "/openconnect/v1/messaging/events" or "/openconnect/v1/messaging/followups" or
            "/openconnect/v1/messaging/realtime")
            return true;
        if (method == "POST" && value is "/openconnect/v1/messaging/conversations" or "/openconnect/v1/messaging/keys/packages" or
            "/openconnect/v1/messaging/attachments/init" or "/openconnect/v1/messaging/attachments/complete" or "/openconnect/v1/messaging/calls" or
            "/openconnect/v1/messaging/followups" or "/openconnect/v1/messaging/realtime/ticket")
            return true;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "openconnect" || parts[1] != "v1")
            return false;
        if (parts[2] == "devices" && parts.Length == 5 && Identifier(parts[3]) && parts[4] == "push")
            return method is "POST" or "DELETE";
        if (parts[2] != "messaging" || !Identifier(parts[4]))
            return false;
        if (parts[3] == "conversations")
            return parts.Length == 5 && method == "GET" || parts.Length == 6 && parts[5] == "messages" && method is "GET" or "POST" ||
                parts.Length == 6 && parts[5] == "participants" && method == "POST" ||
                parts.Length == 7 && parts[5] == "participants" && Identifier(parts[6]) && method == "DELETE";
        if (parts[3] == "messages")
            return parts.Length == 6 && parts[5] == "receipts" && method == "POST";
        if (parts[3] == "attachments")
            return parts.Length == 5 && method == "GET";
        if (parts[3] == "followups")
            return parts.Length == 5 && method == "DELETE";
        return parts[3] == "calls" && parts.Length == 6 && parts[5] is "accept" or "decline" or "end" && method == "POST";
    }

    private static bool Identifier(string value)
    {
        if (Guid.TryParseExact(value, "D", out var uuid))
            return uuid != Guid.Empty;
        try
        { var ulid = Ulid.Parse(value); return ulid != default && ulid.ToString() == value; }
        catch (Exception exception) when (exception is FormatException or ArgumentException) { return false; }
    }
}
