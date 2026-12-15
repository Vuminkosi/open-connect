using Xunit;

namespace OpenConnect.Observability.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ActivityListenerTestCollection
{
    public const string Name = "ActivityListener";
}
