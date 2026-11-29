using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class GeneratedBootstrapConfigurationTests
{
    [Fact]
    public void GeneratedConfigurationOverridesInternalValuesWithoutReplacingUnrelatedSettings()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"OpenConnect":{"Cloud":{"GatewayTrust":{"Enabled":true}}}}""");
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:Cloud:GatewayTrust:Enabled"] = "false",
                ["External:Authority"] = "https://identity.example.invalid"
            });

            GeneratedBootstrapConfiguration.Add(configuration, path);

            Assert.True(configuration.GetValue<bool>("OpenConnect:Cloud:GatewayTrust:Enabled"));
            Assert.Equal("https://identity.example.invalid", configuration["External:Authority"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingOrRelativeGeneratedConfigurationFailsClosed()
    {
        var configuration = new ConfigurationManager();
        GeneratedBootstrapConfiguration.Add(configuration, null);
        Assert.Throws<InvalidOperationException>(() => GeneratedBootstrapConfiguration.Add(configuration, "relative.json"));
        var missing = Path.Combine(Path.GetTempPath(), $"openconnect-missing-{Guid.NewGuid():N}.json");
        Assert.Throws<FileNotFoundException>(() => GeneratedBootstrapConfiguration.Add(configuration, missing));
    }

    [Fact]
    public void MalformedGeneratedConfigurationFailsClosed()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ invalid json");
            var configuration = new ConfigurationManager();
            Assert.Throws<InvalidDataException>(() => GeneratedBootstrapConfiguration.Add(configuration, path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
