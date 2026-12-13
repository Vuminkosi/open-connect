using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenConnect.Docs.Cloud;

/// <summary>Checks fresh OIDC discovery metadata without sending user or application credentials.</summary>
public sealed class CloudIdentityDiscoveryProbe(HttpClient client)
{
    private const int MaxMetadataBytes = 64 * 1024;

    public async Task<bool> IsAvailableAsync(string authority, CancellationToken cancellationToken)
    {
        if (!IsSecureEndpoint(authority, out var authorityUri) || !string.IsNullOrEmpty(authorityUri!.Query))
            return false;
        var discoveryUri = new Uri(authority.TrimEnd('/') + "/.well-known/openid-configuration", UriKind.Absolute);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, discoveryUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxMetadataBytes)
                return false;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > MaxMetadataBytes)
                    return false;
                await buffer.WriteAsync(chunk.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
            }
            using var json = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                TrySingleString(root, "issuer", out var issuer) && string.Equals(issuer, authority, StringComparison.Ordinal) &&
                TrySingleString(root, "authorization_endpoint", out var authorization) && IsSecureEndpoint(authorization, out _) &&
                TrySingleString(root, "token_endpoint", out var token) && IsSecureEndpoint(token, out _) &&
                TrySingleString(root, "jwks_uri", out var jwks) && IsSecureEndpoint(jwks, out _);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TrySingleString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        var matches = root.EnumerateObject().Where(property => property.NameEquals(name)).ToArray();
        if (matches.Length != 1 || matches[0].Value.ValueKind != JsonValueKind.String)
            return false;
        value = matches[0].Value.GetString() ?? string.Empty;
        return value.Length is > 0 and <= 2048;
    }

    private static bool IsSecureEndpoint(string? value, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment);
}
