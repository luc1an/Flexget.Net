using System.Text;
using FlexGet.Api.Simulation;

namespace FlexGet.Api.Execution;

/// <summary>Presentation grouping only. It never supplies execution or duplicate identities.</summary>
internal static class SubmissionSeriesArtwork
{
    internal static MetadataTarget? Target(ExecutionEntry entry)
    {
        if (entry.Manual is { } manual)
            return manual.SelectedKind is "SeriesEpisode" or "SeriesSeasonPack" && (manual.Season is not null || manual.SequenceNumber is not null)
                ? Named(manual.Series) : null;
        // Old automated receipts have no structured series field. Accept only an unambiguous
        // episode/season-pack result from the existing bounded native classifier.
        var parsed = TorrentClassifier.Name(entry.Title, new DateOnly(2100, 1, 1), CancellationToken.None);
        return parsed.Kind is "SeriesEpisode" or "SeriesSeasonPack" ? Named(parsed.Series) : null;
    }

    internal static MetadataTarget? LegacyTarget(string name)
    {
        var parsed = TorrentClassifier.Name(name, new DateOnly(2100, 1, 1), CancellationToken.None);
        return Named(parsed.Kind is "SeriesEpisode" or "SeriesSeasonPack" ? parsed.Series : name);
    }

    private static MetadataTarget? Named(string? name)
    {
        if (name is null || !SeriesMetadataNames.Safe(name) || name == "Submission artwork") return null;
        // Keep punctuation and distinguishing years. Do not collapse remakes or similar titles.
        var cleaned = string.Join(' ', name.Normalize(NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return new("tv", "submission-series", cleaned.ToUpperInvariant(), cleaned);
    }
}
