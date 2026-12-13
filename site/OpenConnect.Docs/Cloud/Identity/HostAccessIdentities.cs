using OpenConnect.Abstractions;

namespace OpenConnect.Docs.Cloud;

// Reserved first-party host identity. These are compile-time constants, not
// database rows created by a migration: the host bootstrap provisions the reserved
// tenant/application/membership idempotently at startup. The reserved GUIDs live in
// a fixed namespace (0x7f000000-...) disjoint from the random v4 GUIDs assigned to
// customer tenants and applications, so they can never collide. The host principal
// is a normal membership subject and is validated by CloudApplicationGrantIssuer /
// CloudProductionGrantAuthority exactly like an external application.
internal static class HostAccessIdentities
{
    internal static readonly Guid PlatformTenantId = Guid.Parse("7f000000-0000-0000-0000-000000000001");

    internal static readonly Guid AssistantApplicationId = Guid.Parse("7f000000-0000-0000-0000-000000000002");

    internal const string HostPrincipalIssuer = "urn:openconnect:host";

    internal const string HostPrincipalId = "7ZZZZZZZZZZZZZZZZZZZZZZZZ2";

    internal const string PlatformEnvironment = "Production";

    internal static CloudSubject HostSubject => new(HostPrincipalIssuer, HostPrincipalId);

    // Asserts the reserved constants are well-formed and mutually distinct. Fails
    // closed: host access must never run with ambiguous, default, or colliding identity.
    internal static void AssertReserved()
    {
        if (PlatformTenantId == Guid.Empty || AssistantApplicationId == Guid.Empty ||
            PlatformTenantId == AssistantApplicationId ||
            string.IsNullOrWhiteSpace(HostPrincipalIssuer) || string.IsNullOrWhiteSpace(HostPrincipalId) ||
            !CanonicalPrincipal(HostPrincipalId))
            throw new InvalidOperationException("Reserved host-access identities are invalid.");
    }

    private static bool CanonicalPrincipal(string value)
    {
        if (value is not { Length: 26 })
            return false;
        try
        { var id = Ulid.Parse(value); return id != default && id.ToString() == value; }
        catch (FormatException) { return false; }
    }
}
