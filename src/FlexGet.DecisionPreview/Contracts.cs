using System.Collections.ObjectModel;
using FlexGet.Core.Execution;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;

namespace FlexGet.DecisionPreview
{
    /// <summary>
    /// A candidate this runtime does not evaluate. It is a blocker of that candidate, never a
    /// rejection by a configured rule.
    /// </summary>
    public static class CandidateSupport
    {
        public const string Dependency = "candidate-support";

        public static string? Code(FlexGet.OfflinePipeline.PipelineReason reason) => reason switch
        {
            FlexGet.OfflinePipeline.PipelineReason.SeriesSpecialUnsupported => "series-special-unsupported",
            FlexGet.OfflinePipeline.PipelineReason.SeriesMultiEpisodeUnsupported => "series-multi-episode-unsupported",
            FlexGet.OfflinePipeline.PipelineReason.SeriesIdentificationUnsupported => "series-identification-unsupported",
            FlexGet.OfflinePipeline.PipelineReason.SeriesProperCountUnsupported => "series-proper-count-unsupported",
            FlexGet.OfflinePipeline.PipelineReason.QualityUnidentified => "quality-unidentified",
            FlexGet.OfflinePipeline.PipelineReason.SeriesNewBaselineUnestablished => "series-new-baseline-unestablished",
            _ => null
        };
    }

    public enum PreviewDecision { Accepted, Rejected, Undecided, Blocked, Unsupported }
    public enum PreviewStatus { Completed, Partial, InvalidInput, LimitExceeded, Cancelled }
    public sealed record DecisionPreviewLimits(int MaxEntries = 256, int MaxInputBytes = 1_048_576,
        int MaxStateRecords = 1024, int MaxWork = 2_000_000, int MaxTrace = 8192);

    // Private input contracts, never report/log DTOs. No user-provided identifier is echoed.
    public sealed class CapturedEntry
    {
        public CapturedEntry(string? title, string? url, string? quality = null, IEnumerable<string>? files = null,
            IReadOnlyDictionary<string, StateAtom>? metadata = null, EntryState initialDecision = EntryState.Undecided, bool immortal = false, string? originalUrl = null, string? originalTitle = null)
        {
            Title = title; Url = url; Quality = quality; OriginalUrl = originalUrl; OriginalTitle = originalTitle;
            Files = files is null ? null : Array.AsReadOnly(files.Take(129).ToArray());
            Metadata = new ReadOnlyDictionary<string, StateAtom>((metadata ?? new Dictionary<string, StateAtom>()).Take(65).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
            InitialDecision = initialDecision; Immortal = immortal;
        }
        public string? Title { get; }
        public string? Url { get; }
        public string? Quality { get; }
        public string? OriginalUrl { get; }
        public string? OriginalTitle { get; }
        public IReadOnlyList<string>? Files { get; }
        public IReadOnlyDictionary<string, StateAtom> Metadata { get; }
        public EntryState InitialDecision { get; }
        public bool Immortal { get; }
        public override string ToString() => "CapturedEntry";
    }
    public sealed class CapturedInput
    {
        public CapturedInput(IEnumerable<CapturedEntry>? entries = null, ReadOnlyMemory<byte>? feed = null)
        {
            if (feed?.Length > FlexGet.Rss.RssLimits.FeedBytes) throw new InvalidDataException("Captured input limit exceeded.");
            Entries = entries is null ? null : Array.AsReadOnly(entries.Take(257).ToArray());
            Feed = feed?.ToArray();
        }
        public IReadOnlyList<CapturedEntry>? Entries { get; }
        internal byte[]? Feed { get; }
        public override string ToString() => "CapturedInput";
    }
    /// <summary>
    /// The verified identity of one series, read from the imported legacy database. The identity
    /// is evidence, never a decision: an unresolved name simply keeps its configured behaviour.
    /// </summary>
    /// <param name="SeriesId">The legacy series row this name resolves to.</param>
    /// <param name="CanonicalName">The canonical legacy name of that series.</param>
    /// <param name="Identification">
    /// The verified identification mode: ep, date, sequence, id, auto or unsupported. It is auto
    /// when the legacy evidence does not lock a mode in, and unsupported when the stored mode is
    /// not one this runtime knows.
    /// </param>
    /// <param name="SeriesId">The Python series row, when the identity comes from the Python library; null for a native series.</param>
    public sealed record LegacySeriesIdentity(long? SeriesId, string CanonicalName, string? Identification);

    public sealed class DecisionPreviewRequest(string taskId, CapturedInput input, SyntheticState? state,
        DateTimeOffset evaluationTime, string? earlyFilterOrder = null, bool preferBestSeriesRelease = false)
    {
        public string TaskId { get; } = taskId;
        public CapturedInput Input { get; } = input;
        public SyntheticState? State { get; } = state;
        public DateTimeOffset EvaluationTime { get; } = evaluationTime;
        public string? EarlyFilterOrder { get; } = earlyFilterOrder;
        public bool PreferBestSeriesRelease { get; } = preferBestSeriesRelease;
        // Trusted adapter context, not part of the HTTP simulation input.
        public bool FilesystemInventorySupplied { get; init; }
        public IReadOnlyDictionary<string, string[]>? AcquiredContentFiles { get; init; }
        public bool DeferContentUntilAcquisition { get; init; }
        public bool FinalizeCurrentExecutionPass { get; init; }
        // A feed item that cannot be used is reported by itself instead of refusing the feed.
        public bool IsolateMalformedItems { get; init; }
        // Entry ids a content filter rejected before; they take no part in any filter.
        public IReadOnlySet<string>? RememberedEntries { get; init; }
        // Adapter-supplied identifiers, applied before history filters. Syntax alone is not
        // external verification, and co-occurrence does not establish a provider relationship.
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? MovieIds { get; init; }
        // Explicit unresolved adapter conflicts; an empty MovieIds result is only a failed attempt.
        public IReadOnlySet<string>? MovieIdentityConflicts { get; init; }
        // Verified series identities, keyed by the configured series name. They resolve the
        // identification mode of a series whose configuration only says "auto", and the legacy
        // series row its episode history belongs to.
        public IReadOnlySet<string>? ImdbWatchlistIds { get; init; }
        public IReadOnlyDictionary<string, LegacySeriesIdentity>? SeriesIdentities { get; init; }
        public Func<string?, string?, SeriesParseOptions?, SeriesParseLimits?, CancellationToken, SeriesParseResult>? Parser { get; init; }
        internal SeriesCandidateParser? CandidateParser { get; init; }
        public override string ToString() => "DecisionPreviewRequest";
    }

    // Closed privacy-safe outputs. Only generated ordinals, enums and fixed vocabulary.
    public sealed record PreviewIssue(string Plugin, string Code, string Dependency, bool BlocksDecision);
    public sealed record ImdbWatchlistConfiguration(string? UserId, string List, string[] Types, string Language)
    { public override string ToString() => "ImdbWatchlistConfiguration"; }
    public sealed record PluginCapability(string Plugin, string Phase, int Priority, bool SchemaSupported,
        bool OfflineDecisionSupported, bool SyntheticStateSupported, string Code);
    public sealed record DecisionEvidence(string Plugin, string Phase, int Priority, string Code,
        PreviewDecision? Before, PreviewDecision? After, bool Evaluated, bool RequiredInputSupplied,
        bool Provisional, IReadOnlyList<string> RuleIds);
    public sealed record PotentialAction(string Category, string Status, string Condition);
    /// <summary>
    /// The series release the pipeline decided about: the parsed identity and the effective
    /// quality it evaluated. Never serialized.
    /// </summary>
    internal sealed record DecidedRelease(string IdType, string Identifier, int? Season, int? Episode, int Episodes,
        bool SeasonPack, bool Special, string? Quality, int ProperCount);
    public sealed record EntryDecisionPreview(string EntryId, PreviewDecision Decision, PreviewDecision ObservedDecision,
        bool Provisional, bool? SeriesIdentified, IReadOnlyList<DecisionEvidence> Provenance,
        IReadOnlyList<PotentialAction> PotentialActions, IReadOnlyList<PreviewIssue> Blockers)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public FlexGet.OfflinePipeline.SeriesAssessment? SeriesAssessment { get; init; }
        internal DecidedRelease? Release { get; init; }
        /// <summary>Null when the pipeline did not run for the entry, so it is not known.</summary>
        internal bool? ReachedSeriesFilter { get; init; }
    }
    public sealed record DecisionPreviewReport(int SchemaVersion, string CompatibilityTarget, string TaskId,
        PreviewStatus Status, bool TemplateExpansionVerified, bool FullRuntimeSupported, bool SideEffectsEnabled,
        IReadOnlyList<PluginCapability> Plugins, IReadOnlyList<EntryDecisionPreview> Entries,
        IReadOnlyList<PreviewIssue> Issues, IReadOnlyList<string> InputDiagnostics)
    {
        public PreviewProgress Progress { get; init; } = new(false, false, false, false, false);
    }
    public sealed record PreviewProgress(bool ConfigurationAnalyzed, bool CapturedInputParsed,
        bool SyntheticStateSupplied, bool SyntheticStateValidated, bool PipelineEvaluated);
}
