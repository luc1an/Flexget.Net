using System.Globalization;
using FlexGet.Api.Simulation;
using FlexGet.SeriesParsing;

namespace FlexGet.Api.State
{
    /// <summary>
    /// The lifecycle of a native series record. A series is discovered by a configuration, then
    /// identified, then tracked once its history is complete, and is retired when no
    /// configuration refers to it any more.
    /// </summary>
    internal enum NativeSeriesLifecycle { Discovered, Identified, Tracked, Active, Retired }

    /// <summary>
    /// The completeness of the history evidence of a native series.
    /// <para>
    /// <see cref="None"/> is the state of a series that has no history evidence at all. It is
    /// never the same as <see cref="Complete"/> with an empty history: an empty episode table
    /// with an unknown completeness is unknown evidence, not proof that nothing was downloaded.
    /// </para>
    /// </summary>
    internal enum NativeHistoryState { None, Pending, Complete, Incomplete, Conflicted, InitializedEmpty }

    /// <summary>
    /// How far one episode has progressed. A submission receipt is never a download.
    /// </summary>
    internal enum NativeEpisodeState { Discovered, Submitted, Downloaded }

    /// <summary>The identification modes the compatibility layer already represents.</summary>
    internal static class NativeIdentification
    {
        internal const string Auto = "auto";
        internal const string Episode = "ep";
        internal const string Date = "date";
        internal const string Sequence = "sequence";
        internal const string CustomId = "id";
        internal static readonly string[] All = [Auto, Episode, Date, Sequence, CustomId];
        internal static bool SupportsHistory(string mode) => mode is Auto or Episode or Sequence;

        // The title parser accepts zero. Python's set_series_begin requires a positive number.
        internal static int? SequenceNumber(string raw) => SequenceIdentifier.Number(raw);

        internal static string? Normalize(string mode, string raw, long season, long number)
        {
            if (mode == Sequence)
                return season == 0 && SequenceNumber(raw) is int value && value == number
                    ? value.ToString(CultureInfo.InvariantCulture) : null;
            return mode is Auto or Episode && LegacyHistory.CanonicalEpisodeIdentifier(raw, season, number) is { } canonical
                && NativeStateStore.IsCanonicalEpisode(canonical) ? canonical : null;
        }

        internal static bool IsCanonical(string mode, string identifier, bool begin = false) =>
            mode == Sequence
                ? SequenceIdentifier.IsCanonical(identifier, begin)
                : mode is Auto or Episode && NativeStateStore.IsCanonicalEpisode(identifier);

        internal static bool IsKnown(string value) => Array.IndexOf(All, value) >= 0;
    }

    /// <summary>One native series record.</summary>
    internal sealed record NativeSeriesRecord(string Id, string Owner, string CanonicalName, string NormalizedName,
        string Identification, string? BeginIdentifier, NativeSeriesLifecycle Lifecycle, NativeHistoryState HistoryState,
        string Origin, DateTimeOffset Created, DateTimeOffset Updated);

    /// <summary>One alternative name of a native series.</summary>
    internal sealed record NativeSeriesAliasRecord(string Id, string Owner, string SeriesId, string Alias, string Normalized);

    /// <summary>One episode of the history of a native series.</summary>
    internal sealed record NativeEpisodeRecord(string Id, string Owner, string SeriesId, string Identifier, string Quality,
        int ProperCount, bool Downloaded, NativeEpisodeState State, string Origin, string? Provenance, string? ImportRun,
        DateTimeOffset Recorded);

    /// <summary>One season of the history of a native series.</summary>
    internal sealed record NativeSeasonRecord(string Id, string Owner, string SeriesId, int Season, bool PackDownloaded,
        string Origin, string? ImportRun, DateTimeOffset Recorded);

    /// <summary>One import run. The run is the audit trail of the history it produced.</summary>
    internal sealed record NativeImportRunRecord(string Id, string Owner, DateTimeOffset Started, DateTimeOffset? Finished,
        string? SourceFingerprint, string Status, int SeriesRead, int SeriesWritten, int EpisodesRead, int EpisodesWritten,
        int Conflicts, string? Cursor, string? Report);

    /// <summary>One conflict found by an import run.</summary>
    internal sealed record NativeImportConflictRecord(string Id, string Owner, string RunId, string? SeriesId,
        string Kind, string Detail, bool Resolved, DateTimeOffset Recorded);

    /// <summary>A consistent snapshot of the decision relevant native state and its revision.</summary>
    internal sealed record NativeEvidenceSnapshot(long Revision, NativeStateSnapshot State);

    /// <summary>
    /// Raised when a native series operation would violate a uniqueness or lifecycle rule.
    /// </summary>
    internal sealed class NativeSeriesConflictException(string message) : InvalidOperationException(message);

    /// <summary>The series is frozen: nothing may change its imported baseline.</summary>
    internal sealed class NativeSeriesFrozenException() : InvalidOperationException("The series is frozen under an authority transition.");

    /// <summary>
    /// Raised when a bounded evidence read found more rows than the bound allows. A truncated
    /// history is never returned as if it were complete: the read fails instead.
    /// </summary>
    internal sealed class NativeHistoryOverflowException(string message) : InvalidOperationException(message);
}
