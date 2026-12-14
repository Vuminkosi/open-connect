using Microsoft.AspNetCore.Components.Authorization;
using OpenConnect.Docs.Cloud;

namespace OpenConnect.Docs.Services;

// Scoped to a single interactive circuit. Like DocumentationAssistantGrantSession it
// requires an authenticated docs visitor, but it never prompts for a tenant or
// application: GetTokenAsync issues a grant for the reserved platform principal and
// tenant through the existing CloudApplicationGrantIssuer, which validates membership
// and entitlements exactly as it does for an external application.
internal sealed class DocumentationAssistantHostAccessSession : IDocumentationAssistantTokenSource, IDisposable
{
    private readonly AuthenticationStateProvider _authentication;
    private readonly string? _authority;
    private readonly Func<CancellationToken, Task<CloudApplicationGrantIssueResult>> _issue;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _issuance = new(1, 1);
    private readonly object _sync = new();
    private string? _token;
    private DateTimeOffset? _expiresAt;
    private long _generation;
    private bool _disposed;

    internal DocumentationAssistantHostAccessSession(AuthenticationStateProvider authentication, string? authority, TimeProvider clock,
        Func<CancellationToken, Task<CloudApplicationGrantIssueResult>> issue)
    {
        _authentication = authentication;
        _authority = authority;
        _clock = clock;
        _issue = issue;
        _authentication.AuthenticationStateChanged += AuthenticationChanged;
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        await _issuance.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await CurrentSubjectAsync().ConfigureAwait(false) ?? throw new UnauthorizedAccessException();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_token is not null && _expiresAt > _clock.GetUtcNow().AddSeconds(15))
                    return _token;
            }

            var result = await _issue(cancellationToken).ConfigureAwait(false);
            var current = await CurrentSubjectAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (current is null || result.Status != "succeeded" ||
                    string.IsNullOrWhiteSpace(result.Token) || result.Token.Length > 8192 ||
                    result.Token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                    result.ExpiresAtUtc is not { } expires || expires <= _clock.GetUtcNow())
                    throw new UnauthorizedAccessException("Assistant authorization is unavailable.");
                _token = result.Token;
                _expiresAt = expires;
                return result.Token;
            }
        }
        finally { _issuance.Release(); }
    }

    private async Task<CloudSubject?> CurrentSubjectAsync()
    {
        var principal = (await _authentication.GetAuthenticationStateAsync().ConfigureAwait(false)).User;
        return principal.Identity?.IsAuthenticated == true ? CloudSubjectResolver.FromPrincipal(principal, _authority) : null;
    }

    private void AuthenticationChanged(Task<AuthenticationState> _) { lock (_sync) { _token = null; _expiresAt = null; _generation++; } }

    public void Dispose()
    {
        _authentication.AuthenticationStateChanged -= AuthenticationChanged;
        lock (_sync)
        { _disposed = true; _token = null; _expiresAt = null; _generation++; }
    }
}
