using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

public static class GeneratedBootstrapConfiguration
{
    public static void Add(IConfigurationManager configuration, string? path)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (path is null)
            return;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Generated bootstrap configuration path is invalid.");

        configuration.AddJsonFile(path, optional: false, reloadOnChange: false);
    }
}
