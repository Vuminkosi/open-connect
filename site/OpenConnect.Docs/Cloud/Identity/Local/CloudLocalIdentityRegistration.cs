using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Registers the local identity services. The provider is inert unless explicitly enabled, and
/// enabling it without a Cloud control-plane database fails closed at startup.
/// </summary>
public static class CloudLocalIdentityRegistration
{
    public static CloudLocalIdentityOptions AddCloudLocalIdentity(this IServiceCollection services,
        IConfiguration configuration)
    {
        var options = CloudLocalIdentityConfiguration.Load(configuration);
        services.AddSingleton(options);
        if (!options.Enabled)
            return options;

        // Bind the single validated (trimmed) issuer back into configuration. Load resolves and
        // trims the issuer, but CloudIdentity.IsEnabled and IsLocalIssuer read the raw section
        // value while the cookie validator and sign-in endpoint compare against these options.
        // Writing the resolved value here makes every later reader compare the same string.
        configuration[CloudLocalIdentityConfiguration.SectionPath + ":Issuer"] = options.Issuer;

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("CloudControlPlane")))
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.DatabaseUnavailable);

        services.AddSingleton<ICloudLocalPasswordHasher, CloudLocalPasswordHasher>();
        services.AddScoped<ICloudLocalAccountStore, EfCloudLocalAccountStore>();
        services.AddScoped<CloudLocalAuthenticator>();
        services.AddScoped<CloudLocalBootstrapCoordinator>();
        services.AddScoped<ICloudBootstrapAuditStore, EfCloudBootstrapAuditStore>();
        services.AddScoped<CloudLocalCapabilityBootstrap>();
        services.AddScoped<CloudLocalSessionValidator>();
        services.AddSingleton<CloudLocalSignInConcurrencyGate>();
        return options;
    }
}
