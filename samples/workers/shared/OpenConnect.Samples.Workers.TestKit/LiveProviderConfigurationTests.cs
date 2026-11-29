using Xunit;

namespace OpenConnect.Samples.Workers.TestKit;

public sealed class LiveProviderConfigurationTests
{
    [Fact]
    public void MountedKeyIsReadWithoutAcceptingConflictsOrInvalidValues()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "fixture-key\n");
            Assert.Equal("fixture-key", LiveProviderConfiguration.ResolveApiKey(null, path));
            Assert.Null(LiveProviderConfiguration.ResolveApiKey("other-key", path));
            Assert.Null(LiveProviderConfiguration.ResolveApiKey(null, "relative-key"));
            File.WriteAllText(path, "invalid key");
            Assert.Null(LiveProviderConfiguration.ResolveApiKey(null, path));
            File.WriteAllText(path, new string('x', 4097));
            Assert.Null(LiveProviderConfiguration.ResolveApiKey(null, path));
            Assert.Equal("fixture-key", LiveProviderConfiguration.ResolveApiKey("fixture-key", null));
        }
        finally { File.Delete(path); }
    }
}
