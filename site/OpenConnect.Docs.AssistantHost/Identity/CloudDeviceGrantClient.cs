using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

// The caller must establish device proof and approval before issuing a grant.
// An ambiguous response is not retried automatically.
internal sealed class CloudDeviceGrantClient(HttpClient client, ProductionIdentityExchange exchange,
    CloudProductionGrantAuthority authority, TimeProvider clock)
{
    internal async Task<(string Token, DateTimeOffset Expiry)> IssueAsync(TenantId tenant, string application,
        PrincipalId principal, DeviceId device, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var origin = client.BaseAddress;
        if (origin is not { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/" } ||
            !string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment) ||
            tenant == default || principal == default || device.Value == default ||
            !Guid.TryParseExact(application, "D", out var applicationId) || applicationId == Guid.Empty)
            throw new InvalidOperationException("Device grant is unavailable.");
        var cloudTenant = CloudTenantIdentity.ToCloudTenantId(tenant);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/cloud/internal/v1/application-grants/device-grants"));
        request.Content = JsonContent.Create(new
        {
            tenantId = cloudTenant,
            applicationId,
            principalId = principal.Value.ToString(),
            deviceId = device.Value.ToString()
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 8192 ||
            response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException("Device grant is unavailable.");
        var buffer = new byte[8193];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var length = 0;
            while (length < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (count == 0)
                    break;
                length += count;
            }
            if (length > 8192)
                throw new InvalidOperationException("Device grant is unavailable.");
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Device grant is unavailable.");
            var fields = json.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Count(x => x.NameEquals("token")) != 1 || fields.Count(x => x.NameEquals("expiresAt")) != 1 ||
                !json.RootElement.TryGetProperty("token", out var tokenValue) || tokenValue.ValueKind != JsonValueKind.String ||
                !json.RootElement.TryGetProperty("expiresAt", out var expiryValue) || expiryValue.ValueKind != JsonValueKind.String ||
                !expiryValue.TryGetDateTimeOffset(out var expiry))
                throw new InvalidOperationException("Device grant is unavailable.");
            var token = tokenValue.GetString();
            if (token is null || !exchange.TryValidate(token, out var grant) || grant is null ||
                grant.CloudTenantId != cloudTenant || grant.HostTenantId != tenant || grant.ApplicationId != application ||
                grant.PrincipalId != principal || grant.DeviceId != device.Value.ToString() || grant.Scope != "messaging.device" ||
                grant.ExpiresAtUtc != expiry || expiry <= clock.GetUtcNow() || expiry > clock.GetUtcNow().AddMinutes(5) ||
                !await authority.IsDeviceGrantActiveAsync(grant, timeout.Token).ConfigureAwait(false))
                throw new InvalidOperationException("Device grant is unavailable.");
            return (token, expiry);
        }
        catch (JsonException) { throw new InvalidOperationException("Device grant is unavailable."); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
