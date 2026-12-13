using Microsoft.AspNetCore.Components.Authorization;
using OpenConnect.Docs.Cloud;

namespace OpenConnect.Docs.Services;

// Scoped to a single interactive circuit. A selection is discarded when the
// authentication state changes; grants are never shared between circuits.
internal sealed class DocumentationAssistantGrantSession : IDocumentationAssistantTokenSource, IDisposable
{
    private readonly AuthenticationStateProvider _authentication;
    private readonly Func<CloudSubject, Guid, Guid, CancellationToken, Task<CloudApplicationGrantIssueResult>> _issue;
    private readonly string? _authority;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _issuance = new(1, 1);
    private readonly object _sync = new();
    private Selection? _selection;
    private long _generation;
    private bool _disposed;

    internal DocumentationAssistantGrantSession(AuthenticationStateProvider authentication, string? authority, TimeProvider clock,
        Func<CloudSubject, Guid, Guid, CancellationToken, Task<CloudApplicationGrantIssueResult>> issue)
    {
        _authentication = authentication;
        _authority = authority;
        _clock = clock;
        _issue = issue;
        _authentication.AuthenticationStateChanged += AuthenticationChanged;
    }

    internal async Task SelectAsync(Guid tenantId, Guid applicationId)
    {
        if (tenantId == Guid.Empty || applicationId == Guid.Empty)
            throw new ArgumentException("A tenant and application are required.");
        long generation;
        lock (_sync)
        { ObjectDisposedException.ThrowIf(_disposed, this); generation = _generation; }
        var subject = await CurrentSubjectAsync().ConfigureAwait(false) ?? throw new UnauthorizedAccessException();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (generation != _generation)
                throw new UnauthorizedAccessException();
            _selection = new Selection(tenantId, applicationId, subject);
            _generation++;
        }
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        await _issuance.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var subject = await CurrentSubjectAsync().ConfigureAwait(false) ?? throw new UnauthorizedAccessException();
            Selection selection;
            long generation;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                selection = _selection ?? throw new UnauthorizedAccessException();
                if (selection.Subject != subject)
                    throw new UnauthorizedAccessException();
                generation = _generation;
                if (selection.Token is not null && selection.ExpiresAt > _clock.GetUtcNow().AddSeconds(15))
                    return selection.Token;
            }

            var result = await _issue(subject, selection.TenantId, selection.ApplicationId, cancellationToken).ConfigureAwait(false);
            var current = await CurrentSubjectAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_generation != generation || current != subject || result.Status != "succeeded" ||
                    string.IsNullOrWhiteSpace(result.Token) || result.Token.Length > 8192 ||
                    result.Token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                    result.ExpiresAtUtc is not { } expires || expires <= _clock.GetUtcNow())
                    throw new UnauthorizedAccessException("Assistant authorization is unavailable.");
                _selection = selection with { Token = result.Token, ExpiresAt = expires };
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

    private void AuthenticationChanged(Task<AuthenticationState> _) { lock (_sync) { _selection = null; _generation++; } }

    public void Dispose()
    {
        _authentication.AuthenticationStateChanged -= AuthenticationChanged;
        lock (_sync)
        { _disposed = true; _selection = null; _generation++; }
    }

    private sealed record Selection(Guid TenantId, Guid ApplicationId, CloudSubject Subject, string? Token = null, DateTimeOffset? ExpiresAt = null);
}
