using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using Xunit;

namespace OpenConnect.Core.Tests;

public sealed class ObservabilityRegistrationTests
{
    [Fact]
    public void AddOpenConnectObservability_registers_validated_options_and_configuration_with_defaults()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectObservability();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<OpenConnectObservabilityOptions>>().Value;
        var config = provider.GetRequiredService<OpenConnectObservabilityConfiguration>();

        Assert.True(options.EnableTracing);
        Assert.True(options.EnableMetrics);
        Assert.True(options.EnableModelUsageMetering);
        Assert.False(options.RecordSensitiveContent);

        Assert.Equal(options.EnableTracing, config.EnableTracing);
        Assert.Equal(options.EnableMetrics, config.EnableMetrics);
        Assert.Equal(options.EnableModelUsageMetering, config.EnableModelUsageMetering);
        Assert.Equal(options.RecordSensitiveContent, config.RecordSensitiveContent);
    }

    [Fact]
    public void AddOpenConnectObservability_reflects_configured_flags_in_configuration_snapshot()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectObservability(options =>
        {
            options.EnableTracing = false;
            options.EnableMetrics = false;
            options.EnableModelUsageMetering = false;
        });

        using var provider = services.BuildServiceProvider();
        var config = provider.GetRequiredService<OpenConnectObservabilityConfiguration>();

        Assert.False(config.EnableTracing);
        Assert.False(config.EnableMetrics);
        Assert.False(config.EnableModelUsageMetering);
        Assert.False(config.RecordSensitiveContent);
    }

    [Fact]
    public void AddOpenConnectObservability_rejects_record_sensitive_content()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectObservability(options => options.RecordSensitiveContent = true);

        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<OpenConnectObservabilityConfiguration>());
    }

    [Fact]
    public void Every_public_option_on_OpenConnectObservabilityOptions_has_a_source_reader()
    {
        var repoRoot = LocateRepoRoot();
        var coreDir = Path.Combine(repoRoot, "src", "OpenConnect.Core");
        var sourceText = string.Join(
            Environment.NewLine,
            Directory.GetFiles(coreDir, "*.cs", SearchOption.AllDirectories)
                .Where(path => !string.Equals(Path.GetFileName(path), "Options.cs", StringComparison.OrdinalIgnoreCase))
                .Select(File.ReadAllText));

        var properties = typeof(OpenConnectObservabilityOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(properties);

        foreach (var property in properties)
        {
            var token = "." + property.Name;
            Assert.True(
                sourceText.Contains(token, StringComparison.Ordinal),
                $"OpenConnectObservabilityOptions.{property.Name} has no reader in src/OpenConnect.Core.");
        }
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenConnect.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing OpenConnect.slnx.");
    }
}
