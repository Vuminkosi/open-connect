namespace OpenConnect.Docs.Services;

// Token source for the assistant gateway transport. Both the tenant-selected grant
// session and the first-party host session implement this, so the bearer-attachment
// transport and authorization handler are shared unchanged.
internal interface IDocumentationAssistantTokenSource
{
    Task<string> GetTokenAsync(CancellationToken cancellationToken = default);
}
