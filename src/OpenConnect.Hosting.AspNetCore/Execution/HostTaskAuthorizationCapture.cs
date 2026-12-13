using System.Globalization;
using System.Security.Claims;
using OpenConnect.Abstractions;
using OpenConnect.Privacy;

namespace OpenConnect.Hosting.AspNetCore.Execution;

// Capture only authenticated claims; never accept these values from a task body.
internal static class HostTaskAuthorizationCapture
{
    internal static HostTaskAuthorization? Capture(ClaimsPrincipal principal, TenantId tenant, PrincipalId subject)
    {
        if (principal.Identity?.IsAuthenticated != true)
            return null;
        var cloudTenant = Single(principal, "cloud_tenant_id");
        var application = Single(principal, "application_id");
        var token = Single(principal, "token_id");
        var scope = Single(principal, "scope");
        var expiration = Single(principal, "exp");
        var device = Single(principal, "device_id", optional: true);
        if (!Guid.TryParseExact(cloudTenant, "D", out var cloudId) || cloudId == Guid.Empty ||
            CloudTenantIdentity.ToHostTenantId(cloudId) != tenant ||
            Single(principal, "tenant_id") != tenant.Value.ToString() ||
            Single(principal, ClaimTypes.NameIdentifier) != subject.Value.ToString() ||
            !Valid(application, 128) || !Valid(token, 256) || !Valid(scope, 512) ||
            (device is not null && !Valid(device, 256)) ||
            !long.TryParse(expiration, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return null;
        try
        { return new HostTaskAuthorization(cloudId, application!, token!, device, scope!, DateTimeOffset.FromUnixTimeSeconds(seconds)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static string? Single(ClaimsPrincipal principal, string type, bool optional = false)
    {
        var values = principal.FindAll(type).Take(2).ToArray();
        if (values.Length != 1)
            return optional && values.Length == 0 ? null : string.Empty;
        return values[0].Value;
    }

    private static bool Valid(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value.All(character => !char.IsControl(character));
}
