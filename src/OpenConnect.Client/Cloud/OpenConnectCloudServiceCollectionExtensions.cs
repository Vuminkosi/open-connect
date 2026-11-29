using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace OpenConnect.Client.Cloud;

public static class OpenConnectCloudServiceCollectionExtensions
{
    public static IServiceCollection AddOpenConnectCloud(
        this IServiceCollection services,
        Action<OpenConnectCloudOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<OpenConnectCloudOptions>()
            .Configure(configure)
            .ValidateOnStart();

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<OpenConnectCloudOptions>, OpenConnectCloudOptionsValidator>());

        services.AddHttpClient<IOpenConnectCloudClient, OpenConnectCloudClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<OpenConnectCloudOptions>>().Value;
            client.BaseAddress = new Uri(options.Endpoint!.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
            client.Timeout = options.RequestTimeout;
        });

        return services;
    }

    /// <summary>Registers the privacy egress approval used for content-bearing Cloud calls.</summary>
    public static IServiceCollection AddOpenConnectCloudEgressApproval(
        this IServiceCollection services,
        Func<CloudEgressRequest, CancellationToken, ValueTask<bool>> approve)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(approve);
        services.Replace(ServiceDescriptor.Singleton<IOpenConnectCloudEgressApproval>(new DelegateEgressApproval(approve)));
        return services;
    }

    /// <summary>Registers the token source for <see cref="CloudAuthenticationMode.WorkloadCredential"/>.</summary>
    public static IServiceCollection AddOpenConnectCloudWorkloadCredential(
        this IServiceCollection services,
        Func<CancellationToken, ValueTask<string>> getToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(getToken);
        services.Replace(ServiceDescriptor.Singleton<IOpenConnectCloudCredentialProvider>(new DelegateCredentialProvider(getToken)));
        return services;
    }

    private sealed class DelegateEgressApproval(Func<CloudEgressRequest, CancellationToken, ValueTask<bool>> approve) : IOpenConnectCloudEgressApproval
    {
        public ValueTask<bool> ApproveAsync(CloudEgressRequest request, CancellationToken cancellationToken) => approve(request, cancellationToken);
    }

    private sealed class DelegateCredentialProvider(Func<CancellationToken, ValueTask<string>> getToken) : IOpenConnectCloudCredentialProvider
    {
        public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken) => getToken(cancellationToken);
    }

    private sealed class OpenConnectCloudOptionsValidator(IServiceProvider services) : IValidateOptions<OpenConnectCloudOptions>
    {
        public ValidateOptionsResult Validate(string? name, OpenConnectCloudOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.Authentication == CloudAuthenticationMode.WorkloadCredential
                && services.GetService<IOpenConnectCloudCredentialProvider>() is null)
            {
                return ValidateOptionsResult.Fail(
                    "WorkloadCredential authentication requires an IOpenConnectCloudCredentialProvider (see AddOpenConnectCloudWorkloadCredential).");
            }

            try
            {
                options.Validate();
                return ValidateOptionsResult.Success;
            }
            catch (Exception ex) when (ex is ArgumentException)
            {
                return ValidateOptionsResult.Fail(ex.Message);
            }
        }
    }
}
