using FlexGet.ConfigurationPreview;
using FlexGet.DecisionPreview;
using FlexGet.OfflinePipeline;
using FlexGet.SeriesParsing;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Configuration;

/// <summary>A task with series rules, as the active configuration states it.</summary>
internal sealed record ConfiguredSeriesTask(string Name, string TaskId, string Digest, IReadOnlyList<CompiledSeriesRule> Rules)
{
    /// <summary>The task rejects what exists on disk.</summary>
    public bool ExistsSeries { get; init; }
}

internal static class ConfiguredSeriesTasks
{
    internal static IReadOnlyList<ConfiguredSeriesTask>? Read(ImportedSources sources, TimeProvider clock, CancellationToken cancellation)
    {
        try
        {
            return Read(sources.ReadRawConfiguration(cancellation).TrimStart('\uFEFF'), clock.GetUtcNow(), cancellation);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or KeyNotFoundException) { return null; }
    }

    /// <summary>The tasks with series of this configuration. Reads nothing else.</summary>
    internal static IReadOnlyList<ConfiguredSeriesTask> Read(string yaml, DateTimeOffset now, CancellationToken cancellation)
    {
        var tasks = new List<ConfiguredSeriesTask>();
        var declared = ConfiguredTaskReader.ReadSnapshot(yaml);
        now = new(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
        for (var i = 0; i < declared.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var id = "T" + (i + 1);
            var expanded = TaskPreviewReader.Select(yaml, id, cancellation).Expansion.Configuration;
            if (expanded is null || !expanded.Mapping.ContainsKey("series")) continue;
            var plan = ConfigurationAdapter.Build(expanded, new DecisionPreviewRequest(id, new(feed: Array.Empty<byte>()), null, now,
                "seen-first", preferBestSeriesRelease: true), cancellation);
            tasks.Add(new(declared[i].Name, id, Simulation.LedgerEvidence.ConfigurationDigest(expanded), plan.Pipeline.SeriesRules)
            {
                ExistsSeries = expanded.Mapping.ContainsKey("exists_series")
            });
        }
        return tasks;
    }
}
