using System.Xml.Linq;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class DocumentationContainerContextTests
{
    [Fact]
    public void SiteContainerIncludesTransitiveProjectReferences()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        Assert.NotNull(root);

        var repository = root.FullName;
        var patterns = File.ReadAllLines(Path.Combine(repository, "site", "OpenConnect.Docs", "Dockerfile.dockerignore"))
            .Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(Path.Combine(repository, "site", "OpenConnect.Docs", "OpenConnect.Docs.csproj"));
        while (pending.TryPop(out var project))
        {
            project = Path.GetFullPath(project);
            if (!visited.Add(project))
                continue;
            Assert.True(File.Exists(project), $"Referenced project is missing: {project}");
            var relative = Path.GetRelativePath(repository, project).Replace('\\', '/');
            if (relative.StartsWith("src/", StringComparison.Ordinal))
            {
                var directory = relative[..relative.LastIndexOf('/')];
                Assert.Contains($"!{directory}/", patterns);
                Assert.Contains($"!{directory}/**", patterns);
            }
            foreach (var reference in XDocument.Load(project).Descendants("ProjectReference"))
            {
                var include = (string?)reference.Attribute("Include");
                Assert.False(string.IsNullOrWhiteSpace(include));
                pending.Push(Path.Combine(Path.GetDirectoryName(project)!, include.Replace('\\', Path.DirectorySeparatorChar)));
            }
        }
        Assert.Contains("**/.env", patterns);
        Assert.Contains("**/*.key", patterns);
    }

    [Theory]
    [InlineData("site/OpenConnect.Docs/OpenConnect.Docs.csproj", "site/OpenConnect.Docs/Dockerfile", "site/OpenConnect.Docs/Dockerfile.dockerignore")]
    [InlineData("site/OpenConnect.Docs.AssistantHost/OpenConnect.Docs.AssistantHost.csproj", "site/OpenConnect.Docs.AssistantHost/Dockerfile", "site/OpenConnect.Docs.AssistantHost/Dockerfile.dockerignore")]
    [InlineData("src/OpenConnect.WorkerHosts.Outbox/OpenConnect.WorkerHosts.Outbox.csproj", "src/OpenConnect.WorkerHosts.Outbox/Dockerfile", "src/OpenConnect.WorkerHosts.Outbox/Dockerfile.dockerignore")]
    [InlineData("workers/outbox/OpenConnect.WorkerHosts.Outbox.csproj", "workers/outbox/Dockerfile", null)]
    [InlineData("src/OpenConnect.WorkerHosts.Operational/OpenConnect.WorkerHosts.Operational.csproj", "src/OpenConnect.WorkerHosts.Operational/Dockerfile", null)]
    [InlineData("workers/operational-agents/OpenConnect.WorkerHosts.Operational.csproj", "workers/operational-agents/Dockerfile", "workers/operational-agents/Dockerfile.dockerignore")]
    public void DotNetContainersIncludeTransitiveProjectReferences(
        string projectRelativePath,
        string dockerfileRelativePath,
        string? dockerignoreRelativePath)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        Assert.NotNull(root);

        var repository = root.FullName;
        var dockerfileText = File.ReadAllText(Path.Combine(repository, dockerfileRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var copiesAllSrc = dockerfileText.Contains("COPY src/ src/", StringComparison.Ordinal);
        var ignorePatterns = dockerignoreRelativePath is null
            ? null
            : File.ReadAllLines(Path.Combine(repository, dockerignoreRelativePath.Replace('/', Path.DirectorySeparatorChar)))
                .Select(line => line.Trim())
                .ToHashSet(StringComparer.Ordinal);

        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(Path.Combine(repository, projectRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        while (pending.TryPop(out var project))
        {
            project = Path.GetFullPath(project);
            if (!visited.Add(project))
                continue;
            Assert.True(File.Exists(project), $"Referenced project is missing: {project}");
            var relative = Path.GetRelativePath(repository, project).Replace('\\', '/');
            if (relative.StartsWith("src/", StringComparison.Ordinal))
            {
                var directory = relative[..relative.LastIndexOf('/')];
                if (!copiesAllSrc)
                {
                    Assert.Contains($"COPY {directory}/", dockerfileText, StringComparison.Ordinal);
                }

                if (ignorePatterns is not null)
                {
                    Assert.Contains($"!{directory}/", ignorePatterns);
                    Assert.Contains($"!{directory}/**", ignorePatterns);
                }
            }

            foreach (var reference in XDocument.Load(project).Descendants("ProjectReference"))
            {
                var include = (string?)reference.Attribute("Include");
                Assert.False(string.IsNullOrWhiteSpace(include));
                pending.Push(Path.Combine(Path.GetDirectoryName(project)!, include.Replace('\\', Path.DirectorySeparatorChar)));
            }
        }
    }
}
