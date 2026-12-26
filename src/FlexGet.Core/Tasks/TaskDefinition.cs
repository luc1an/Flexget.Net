namespace FlexGet.Core.Tasks
{
    /// <summary>Raw task configuration; plugin-specific interpretation happens later.</summary>
    public sealed record TaskDefinition(string Name, IReadOnlyDictionary<string, object?> Settings);
}
