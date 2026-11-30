using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed record ScopedIdentityGrant(
    string TokenId,
    Guid CloudTenantId,
    TenantId HostTenantId,
    string ApplicationId,
    PrincipalId PrincipalId,
    string? DeviceId,
    string Scope,
    DateTimeOffset ExpiresAtUtc);

internal interface IIdentityRevocationStore
{
    void RevokeToken(Guid tenantId, string applicationId, string tokenId);
    void RevokeDevice(Guid tenantId, string applicationId, string deviceId);
    bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId);
}

// A production implementation must consult a shared, authoritative revocation source.
internal interface ISharedIdentityRevocationStore : IIdentityRevocationStore;

// A signed grant is not authorization. The production authority must check current
// tenant, application, principal, device, session, and route-specific scope binding.
internal interface IProductionGrantAuthority
{
    ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken);
    ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken);
}

internal sealed class InMemoryIdentityRevocationStore : IIdentityRevocationStore
{
    private readonly ConcurrentDictionary<(Guid TenantId, string ApplicationId, string Id), byte> _revokedTokens = new();
    private readonly ConcurrentDictionary<(Guid TenantId, string ApplicationId, string Id), byte> _revokedDevices = new();

    public void RevokeToken(Guid tenantId, string applicationId, string tokenId)
    {
        if (tenantId != Guid.Empty && !string.IsNullOrWhiteSpace(applicationId) && !string.IsNullOrWhiteSpace(tokenId))
            _revokedTokens[(tenantId, applicationId, tokenId)] = 0;
    }

    public void RevokeDevice(Guid tenantId, string applicationId, string deviceId)
    {
        if (tenantId != Guid.Empty && !string.IsNullOrWhiteSpace(applicationId) && !string.IsNullOrWhiteSpace(deviceId))
            _revokedDevices[(tenantId, applicationId, deviceId)] = 0;
    }

    public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) =>
        _revokedTokens.ContainsKey((tenantId, applicationId, tokenId)) ||
        (!string.IsNullOrWhiteSpace(deviceId) && _revokedDevices.ContainsKey((tenantId, applicationId, deviceId)));
}

/// <summary>
/// Validates and issues HMAC-SHA256 signed scoped application/user/device identity tokens
/// binding Cloud Tenant GUIDs to their canonical host ULID via <see cref="CloudTenantIdentity.ToHostTenantId"/>.
/// </summary>
internal sealed class ProductionIdentityExchange
{
    private readonly byte[] _signingKey;
    private readonly IIdentityRevocationStore _revocations;
    private readonly TimeProvider _timeProvider;

    public ProductionIdentityExchange(
        string signingKey,
        IIdentityRevocationStore revocations,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
            throw new InvalidOperationException("Production identity exchange requires a signing key of at least 32 bytes.");
        _signingKey = Encoding.UTF8.GetBytes(signingKey);
        _revocations = revocations ?? throw new ArgumentNullException(nameof(revocations));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string IssueToken(
        Guid cloudTenantId,
        string applicationId,
        PrincipalId principalId,
        string scope,
        DateTimeOffset expiresAtUtc,
        string? deviceId = null,
        string? tokenId = null)
    {
        if (cloudTenantId == Guid.Empty)
            throw new ArgumentException("Cloud tenant ID must be non-empty.", nameof(cloudTenantId));
        if (string.IsNullOrWhiteSpace(applicationId))
            throw new ArgumentException("Application ID is required.", nameof(applicationId));
        if (principalId == default)
            throw new ArgumentException("Principal ID is required.", nameof(principalId));
        if (string.IsNullOrWhiteSpace(scope))
            throw new ArgumentException("Scope is required.", nameof(scope));

        var hostTenantId = CloudTenantIdentity.ToHostTenantId(cloudTenantId);
        var payload = new WireGrant(
            tokenId ?? Ulid.NewUlid().ToString(),
            cloudTenantId.ToString("D"),
            hostTenantId.Value.ToString(),
            applicationId.Trim(),
            principalId.Value.ToString(),
            string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim(),
            scope.Trim(),
            expiresAtUtc.ToUnixTimeSeconds());

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var payloadB64 = Base64UrlEncode(payloadBytes);
        var sigBytes = ComputeSignature(payloadB64);
        return $"{payloadB64}.{Base64UrlEncode(sigBytes)}";
    }

    internal bool UsesRevocationStore(IIdentityRevocationStore store) => ReferenceEquals(_revocations, store);

    public bool TryValidate(string token, out ScopedIdentityGrant? grant)
    {
        grant = null;
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096)
            return false;

        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1 || token.IndexOf('.', dot + 1) >= 0)
            return false;

        var payloadB64 = token[..dot];
        var sigB64 = token[(dot + 1)..];
        if (!TryBase64UrlDecode(sigB64, out var providedSig))
            return false;

        var expectedSig = ComputeSignature(payloadB64);
        if (!CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            return false;

        if (!TryBase64UrlDecode(payloadB64, out var payloadBytes))
            return false;

        WireGrant? wire;
        try
        {
            wire = JsonSerializer.Deserialize<WireGrant>(payloadBytes);
        }
        catch (JsonException)
        {
            return false;
        }

        if (wire is null ||
            string.IsNullOrWhiteSpace(wire.Tid) ||
            !Guid.TryParse(wire.CloudTenantId, out var cloudTenantId) || cloudTenantId == Guid.Empty ||
            !TryParseUlid(wire.HostTenantId, out var claimedHostTenantUlid) ||
            !TryParseUlid(wire.PrincipalId, out var principalUlid) ||
            string.IsNullOrWhiteSpace(wire.ApplicationId) ||
            string.IsNullOrWhiteSpace(wire.Scope))
        {
            return false;
        }

        // Enforce exact Cloud GUID -> Host ULID binding (never trust a mismatched or spoofed ULID).
        var expectedHostTenant = CloudTenantIdentity.ToHostTenantId(cloudTenantId);
        if (expectedHostTenant.Value != claimedHostTenantUlid)
            return false;

        DateTimeOffset expiresAt;
        try { expiresAt = DateTimeOffset.FromUnixTimeSeconds(wire.Exp); }
        catch (ArgumentOutOfRangeException) { return false; }
        if (expiresAt <= _timeProvider.GetUtcNow())
            return false;

        if (_revocations.IsRevoked(cloudTenantId, wire.ApplicationId, wire.Tid, wire.DeviceId))
            return false;

        grant = new ScopedIdentityGrant(
            wire.Tid,
            cloudTenantId,
            expectedHostTenant,
            wire.ApplicationId,
            new PrincipalId(principalUlid),
            wire.DeviceId,
            wire.Scope,
            expiresAt);
        return true;
    }

    private static bool TryParseUlid(string? input, out Ulid value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(input))
            return false;
        try
        {
            value = Ulid.Parse(input);
            return value != default;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private byte[] ComputeSignature(string payloadB64) =>
        HMACSHA256.HashData(_signingKey, Encoding.ASCII.GetBytes(payloadB64));

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        try
        {
            var s = input.Replace('-', '+').Replace('_', '/');
            var pad = s.Length % 4;
            if (pad == 2) s += "==";
            else if (pad == 3) s += "=";
            else if (pad != 0) return false;
            bytes = Convert.FromBase64String(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record WireGrant(
        string Tid,
        string CloudTenantId,
        string HostTenantId,
        string ApplicationId,
        string PrincipalId,
        string? DeviceId,
        string Scope,
        long Exp);
}

internal sealed class ProductionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ProductionIdentityExchange exchange) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "OpenConnectProduction";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var token = header[7..].Trim();
        ScopedIdentityGrant? grant;
        try
        {
            if (!exchange.TryValidate(token, out grant) || grant is null)
                return AuthenticateResult.Fail("Invalid, expired, or revoked credential.");
        }
        catch (OperationCanceledException) when (Context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return AuthenticateResult.Fail("Identity authority is unavailable.");
        }

        var revocationAuthority = Context.RequestServices.GetService<IIdentityRevocationStore>();
        var authority = Context.RequestServices.GetService<IProductionGrantAuthority>();
        if (revocationAuthority is not ISharedIdentityRevocationStore ||
            !exchange.UsesRevocationStore(revocationAuthority) || authority is null)
            return AuthenticateResult.Fail("Identity authority is unavailable.");
        try
        {
            if (!await authority.IsAuthorizedAsync(grant, Context, Context.RequestAborted).ConfigureAwait(false))
                return AuthenticateResult.Fail("Credential is not authorized.");
            // Authorization can involve I/O. Do not accept a credential that expired or
            // was revoked while the authority was evaluating the request.
            if (!exchange.TryValidate(token, out var currentGrant) || currentGrant != grant)
                return AuthenticateResult.Fail("Invalid, expired, or revoked credential.");
        }
        catch (OperationCanceledException) when (Context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception) { return AuthenticateResult.Fail("Identity authority is unavailable."); }

        var claims = new List<Claim>
        {
            new("tenant_id", grant.HostTenantId.Value.ToString()),
            new("cloud_tenant_id", grant.CloudTenantId.ToString("D")),
            new("application_id", grant.ApplicationId),
            new("token_id", grant.TokenId),
            new("exp", grant.ExpiresAtUtc.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("scope", grant.Scope),
            new(ClaimTypes.NameIdentifier, grant.PrincipalId.Value.ToString())
        };
        if (!string.IsNullOrWhiteSpace(grant.DeviceId))
            claims.Add(new("device_id", grant.DeviceId));

        var identity = new ClaimsIdentity(claims, SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
