using System.Collections.ObjectModel;
using FlexGet.Core.Execution;
using FlexGet.Quality;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.TemplateCompiler;
using FlexGet.StatefulCompatibility;

namespace FlexGet.OfflinePipeline
{
    public enum PipelineStatus { Completed, RerunRequired, InvalidConfiguration, Unsupported, InvalidInput, LimitExceeded, Cancelled, UnevaluableState }
    public enum PipelineStage { Prepare, Input, MetadataQuality, MetadataSeries, QualityFilter, ContentModify, Completed, StateInput, SeenFilter, RetryFilter, SeriesHistory, ExistsSeries, SeenMovies, FailureObservations, StateLearn, ImdbWatchlist }
    public enum PipelineReason { None, SeedDecision, QualityMissing, QualityMismatch, RequiredFilesMissing, AllRequiredFilesMissing, BannedFile, TooFewFiles, TooManyFiles, ContentMetadataMissing, StatefulDecision, EpisodeNone, EpisodeNuked, EpisodeProper, EpisodeQualityDownloaded, EpisodeWorseQuality, EpisodeAlreadyDownloaded, EpisodeUpgrade, EpisodeFirstMatch, EpisodeTrackingBeforeDefaultBegin, EpisodeBeforeBegin, SeriesQualityMismatch, SeriesSeasonPackDisabled, SeriesLowerCandidate, ImdbWatchlistMatch, ImdbWatchlistRejected, SeriesTimeout, SeriesUnidentified, RememberedRejection, SeriesSpecialUnsupported, SeriesMultiEpisodeUnsupported, SeriesIdentificationUnsupported, SeriesProperCountUnsupported, QualityUnidentified, SeriesHistoryUnavailable, SeriesNewBaselineUnestablished }
    public enum QualityOrigin { Missing, PendingTitle, ExplicitField, LazyTitle, SeriesParser }
    public enum PipelineEventKind { Stage, EntryCreated, QualityDerived, QualityConflict, SeriesMatched, SeriesUnmatched, DecisionChanged, DecisionIgnored, DeferredRemember, DeferredRerun, Finished, Stopped, StateEvaluated }
    public enum DeferredKind { RememberRejection, TaskRerun }
    public sealed record PipelineLimits(int MaxFeeds = 8, int MaxEntries = 256, int MaxBytes = 2097152, int MaxTextLength = 1024, int MaxFiles = 128, int MaxOperations = 2000000, int MaxTrace = 8192);
    public sealed record PipelineEvent(int Sequence, PipelineStage Stage, PipelineEventKind Kind, int? Entry = null,
        EntryState? Before = null, EntryState? After = null, PipelineReason Reason = PipelineReason.None);
    public sealed record DeferredRequest(int Entry, DeferredKind Kind);
    public sealed record PipelineSeed(string Id, RssEntry Metadata, EntryState InitialDecision = EntryState.Undecided,
        bool Immortal = false, IReadOnlyList<string>? ContentFiles = null, bool RememberedRejection = false)
    { public override string ToString() => "PipelineSeed"; }
    public sealed record PipelineFeed(string Id, ReadOnlyMemory<byte> Bytes = default, IReadOnlyList<PipelineSeed>? Entries = null, RssOptions? Options = null)
    { public override string ToString() => "PipelineFeed"; }

    public sealed class OfflineEntry
    {
        internal OfflineEntry(int ordinal, string id, string feed, RssEntry rss, string? explicitQuality, QualityValue? detected,
            SeriesParseResult? series, QualityValue? effective, QualityOrigin origin, EntryState state, PipelineReason reason,
            string[]? files, bool final)
        {
            Ordinal = ordinal; Id = id; FeedId = feed; FeedOrdinal = rss.Id; Metadata = rss;
            OriginalTitle = rss.Fields.TryGetValue("original_title", out var title) ? title.Text! : rss.Title;
            OriginalUrl = rss.Fields.TryGetValue("original_url", out var url) ? url.Text! : rss.Url;
            Title = rss.Title; Url = rss.Url; ExplicitQuality = explicitQuality; DetectedQuality = detected;
            Series = series; EffectiveQuality = effective; QualityOrigin = origin; State = state; Reason = reason;
            ContentFiles = files is null ? null : Array.AsReadOnly((string[])files.Clone()); IsFinal = final;
        }
        public int Ordinal { get; }
        public string Id { get; }
        public string FeedId { get; }
        public int FeedOrdinal { get; }
        public RssEntry Metadata { get; }
        public string OriginalTitle { get; }
        public string Title { get; }
        public string OriginalUrl { get; }
        public string Url { get; }
        public string? ExplicitQuality { get; }
        public QualityValue? DetectedQuality { get; }
        public SeriesParseResult? Series { get; }
        public QualityValue? EffectiveQuality { get; }
        public QualityOrigin QualityOrigin { get; }
        public EntryState State { get; }
        public PipelineReason Reason { get; }
        public ReadOnlyCollection<string>? ContentFiles { get; }
        public bool IsFinal { get; }
        public SeriesAssessment? SeriesAssessment { get; internal init; }
        /// <summary>
        /// Whether the entry was an identified series release, still undecided or accepted,
        /// when series acceptance began: where pinned FlexGet stores the release. No
        /// decision depends on this.
        /// </summary>
        public bool ReachedSeriesFilter { get; internal init; }
        public override string ToString() => "OfflineEntry";
    }
    // Generated statuses only. Names/aliases remain private configuration data.
    public sealed record SeriesAssessment(string Subscription, string Eligibility, string Ranking, string History,
        string? RuleId = null, bool PreviewRankingPolicy = false, bool QualityRanked = false);
    public sealed record CompiledSeriesRule(string Name, SeriesParseOptions Options, EpisodeAcceptanceOptions? Acceptance,
        QualityRequirements? Quality = null, string? Begin = null, bool RequiresStoredEpisodeType = false);
    public sealed record PipelineResult(PipelineStatus Status, IReadOnlyList<OfflineEntry> Entries,
        IReadOnlyList<PipelineEvent> Trace, IReadOnlyList<DeferredRequest> Deferred, StatefulRunReport? Stateful = null)
    { public override string ToString() => Status.ToString(); }
    public sealed record PipelineCompilation(PipelineStatus Status, CompiledPipeline? Configuration,
        IReadOnlyList<CompilationEvent> Provenance)
    { public override string ToString() => Status.ToString(); }

    public sealed class CompiledPipeline
    {
        internal CompiledPipeline(bool metadataQuality, QualityRequirements[] requirements, string? seriesName,
            SeriesParseOptions? seriesOptions, ContentRules? content, CompilationEvent[] provenance, string digest,
            EpisodeAcceptanceOptions? episodeAcceptance = null, CompiledSeriesRule[]? seriesRules = null, bool preferBestSeriesRelease = false)
        {
            MetadataQuality = metadataQuality; Requirements = Array.AsReadOnly(requirements); SeriesName = seriesName;
            SeriesOptions = seriesOptions; Content = content; Provenance = Array.AsReadOnly(provenance);
            Digest = digest; EpisodeAcceptance = episodeAcceptance;
            SeriesRules = Array.AsReadOnly(seriesRules ?? []); PreferBestSeriesRelease = preferBestSeriesRelease;
        }
        public bool MetadataQuality { get; }
        public IReadOnlySet<string>? ImdbWatchlistIds { get; init; }
        public string? WatchlistAction { get; init; }
        public EpisodeAcceptanceOptions? EpisodeAcceptance { get; }
        public ReadOnlyCollection<CompiledSeriesRule> SeriesRules { get; }
        public bool PreferBestSeriesRelease { get; }
        public ReadOnlyCollection<QualityRequirements> Requirements { get; }
        public string? SeriesName { get; }
        public SeriesParseOptions? SeriesOptions { get; }
        public ContentRules? Content { get; }
        public ReadOnlyCollection<CompilationEvent> Provenance { get; }
        public string Digest { get; }
        public override string ToString() => "CompiledPipeline";
    }
    public sealed class ContentRules
    {
        internal ContentRules(string[] require, string[] all, string[] reject, bool strict, int? min, int? max)
            => (Require, RequireAll, Reject, Strict, MinFiles, MaxFiles) =
                (Array.AsReadOnly(require), Array.AsReadOnly(all), Array.AsReadOnly(reject), strict, min, max);
        public ReadOnlyCollection<string> Require { get; }
        public ReadOnlyCollection<string> RequireAll { get; }
        public ReadOnlyCollection<string> Reject { get; }
        public bool Strict { get; }
        public int? MinFiles { get; }
        public int? MaxFiles { get; }
        public override string ToString() => "ContentRules";
    }
}
