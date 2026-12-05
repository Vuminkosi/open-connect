using System.Net.Http.Headers;

namespace OpenConnect.Docs.Services;

// The bearer is attached only to the configured gateway origin and API path.
// The inner transport must not follow redirects with this credential.
internal sealed class DocumentationAssistantAuthorizationHandler(IDocumentationAssistantTokenSource session, Uri gateway) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var target = request.RequestUri;
        if (gateway.Scheme != Uri.UriSchemeHttps || !gateway.IsAbsoluteUri || !string.IsNullOrEmpty(gateway.UserInfo) ||
            !string.IsNullOrEmpty(gateway.Query) || !string.IsNullOrEmpty(gateway.Fragment) ||
            target is not { IsAbsoluteUri: true, Scheme: "https" } || target.Host != gateway.Host || target.Port != gateway.Port ||
            !string.IsNullOrEmpty(target.UserInfo) || target.AbsolutePath.Contains('%') || target.AbsolutePath.Contains('\\') ||
            !target.AbsolutePath.StartsWith(gateway.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal) ||
            request.Headers.Authorization is not null)
            throw new InvalidOperationException("Assistant gateway request is invalid.");
        var token = await session.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
