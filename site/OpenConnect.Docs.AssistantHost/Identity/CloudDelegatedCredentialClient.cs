using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

// This client makes one issuance attempt. An ambiguous response must not create
// a replacement credential for the same task.
internal sealed class CloudDelegatedCredentialClient(HttpClient client, TimeProvider clock)
{
    internal async Task<string> IssueAsync(HostTaskExecution task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = task.Authorization;
        var origin = client.BaseAddress;
        if (origin is not { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/" } ||
            !string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment) ||
            binding is null || binding.CloudTenantId == Guid.Empty || task.TenantId == default || task.PrincipalId == default ||
            task.TaskId == default || task.SessionId == default || CloudTenantIdentity.ToHostTenantId(binding.CloudTenantId) != task.TenantId ||
            !Guid.TryParseExact(binding.ApplicationId, "D", out var applicationId) || applicationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(binding.TokenId) || binding.TokenId.Length > 256 || binding.Scope != "docs.assistant" ||
            binding.DeviceId is not null || binding.ExpiresAtUtc <= clock.GetUtcNow())
            throw new UnauthorizedAccessException("Task authorization is unavailable.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/cloud/internal/v1/application-grants/delegated-credentials"));
        request.Content = JsonContent.Create(new
        {
            grant = new
            {
                tenantId = binding.CloudTenantId,
                applicationId,
                principalId = task.PrincipalId.Value.ToString(),
                tokenId = binding.TokenId,
                scope = binding.Scope,
                deviceId = binding.DeviceId,
                expiresAtUnix = binding.ExpiresAtUtc.ToUnixTimeSeconds()
            },
            taskId = task.TaskId.Value.ToString()
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 1024 ||
            response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException("Task credential is unavailable.");
        var bytes = new byte[1025];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (count == 0)
                    break;
                length += count;
            }
            if (length > 1024)
                throw new InvalidOperationException("Task credential is unavailable.");
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Task credential is unavailable.");
            var fields = document.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Count(field => field.NameEquals("secret")) != 1 ||
                fields.Count(field => field.NameEquals("expiresAt")) != 1 ||
                !document.RootElement.TryGetProperty("secret", out var secretValue) || secretValue.ValueKind != JsonValueKind.String ||
                !document.RootElement.TryGetProperty("expiresAt", out var expiryValue) || expiryValue.ValueKind != JsonValueKind.String ||
                !expiryValue.TryGetDateTimeOffset(out var expiry) || expiry != binding.ExpiresAtUtc || expiry <= clock.GetUtcNow())
                throw new InvalidOperationException("Task credential is unavailable.");
            var secret = secretValue.GetString();
            if (!ValidSecret(secret))
                throw new InvalidOperationException("Task credential is unavailable.");
            return secret!;
        }
        catch (JsonException) { throw new InvalidOperationException("Task credential is unavailable."); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool ValidSecret(string? value)
    {
        if (value is null || value.Length != 83)
            return false;
        var parts = value.Split('_', 4);
        return parts.Length == 4 && parts[0] == "oc" && parts[1] is "dev" or "stg" or "prd" &&
            Guid.TryParseExact(parts[2], "N", out var id) && id != Guid.Empty && parts[3].Length == 43 &&
            parts[3].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }
}
