namespace OpenConnect.Client.Cloud;

/// <summary>Describes a Cloud call that is about to send caller content off the host. It never carries the content itself.</summary>
/// <param name="Capability">Cloud capability id, for example <c>inference.chat</c>.</param>
/// <param name="Endpoint">Configured Cloud endpoint receiving the content.</param>
public sealed record CloudEgressRequest(string Capability, Uri Endpoint);

/// <summary>
/// Host-supplied privacy approval for sending content to OpenConnect Cloud. Required for content-bearing calls
/// while <see cref="OpenConnectCloudOptions.RequirePrivacyEgressApproval"/> is true.
/// </summary>
public interface IOpenConnectCloudEgressApproval
{
    /// <summary>Returns true to allow the call. Any other outcome blocks the call before an HTTP request is made.</summary>
    ValueTask<bool> ApproveAsync(CloudEgressRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Source of the bearer token used when <see cref="OpenConnectCloudOptions.Authentication"/> is
/// <see cref="CloudAuthenticationMode.WorkloadCredential"/>. Called once per Cloud request, so implementations
/// should cache and refresh tokens themselves. Tokens must not contain whitespace or control characters and are
/// limited to 512 characters. The client never logs tokens or places them in URLs.
/// </summary>
public interface IOpenConnectCloudCredentialProvider
{
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken);
}
