using Xunit;

namespace FlexGet.Api.IntegrationTests;

// These two fixtures release a selected port before launching a real child API.
// Serialize only those child launches; all other collections remain parallel.
[CollectionDefinition(Name)]
public sealed class ChildApiProcessCollection
{
    public const string Name = "Child API processes";
}
