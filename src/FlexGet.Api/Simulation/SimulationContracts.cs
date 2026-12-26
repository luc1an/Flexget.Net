namespace FlexGet.Api.Simulation
{
    public sealed record SimulationInput(string Task, string RssXml, DateTimeOffset? SimulationTime = null, bool ShowTitles = false, bool FetchConfiguredRss = false, string? OrderingMode = null);
    public sealed record SimulationCounts(int Accepted, int Rejected, int Undecided);
    public sealed record SimulationEntry(string Id, string Title, string? Series, string? Episode, string? Quality,
        int? DownloadedReleases, string Decision, string Reason, string[] Trace, string[] UnsupportedRules, bool SourceVerified, bool Provisional, string Subscription = "not-evaluated", string Eligibility = "not-evaluated", string Ranking = "not-ranked", string History = "not-evaluated", string SqliteHistoryStatus = "not-evaluated",
        string DownloadedQuality = "unknown", string UpgradeEligibility = "unknown", string Filesystem = "not-configured")
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public FlexGet.SeriesParsing.SeriesParseStatus? ParserStatus { get; init; }
        public SimulationMovie? Movie { get; init; }
        /// <summary>
        /// A history loaded for the task holds a quality of an episode downloaded more than once.
        /// The same for every entry of the run. Read by task execution; the trace says it to readers.
        /// </summary>
        internal bool TaskHasRepeatedDownloads { get; init; }
        public bool DownloadAvailable { get; init; }
        public string? ArtworkUrl { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ArtworkStatus { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public MetadataReference? Metadata { get; init; }
        /// <summary>
        /// How the matched series was identified: ep, date, sequence, id, auto, ambiguous,
        /// unverified, unsupported or not-evaluated. It never carries a legacy identifier.
        /// </summary>
        public string SeriesIdentification { get; init; } = "not-evaluated";
        /// <summary>
        /// The 1-based position of this candidate in the captured RSS source order. The
        /// identifier of the candidate is always "E" plus this number, and it never
        /// changes when the report is ordered by another mode.
        /// </summary>
        public int SourceIndex { get; init; }
    }
    public sealed record SimulationMovie(string? Title, int? Year, string Metadata, string History, string Watchlist = "not-configured");
    public sealed record SimulationResult(string SimulationId, string Task, string Mode, bool EffectsEnabled, DateTimeOffset SimulationTime,
        string SourceGeneration, string Status, SimulationCounts Summary, SimulationEntry[] Entries, string[] UnsupportedRules,
        bool NonDurable = true, string Privacy = "titles-urls-config-values-and-legacy-identifiers-withheld", string InputSource = "captured",
        string OrderingMode = CandidateOrdering.Default);
    public sealed record SimulationDiagnostic(string Code, int? Item);
    /// <summary>The verified series identity of one candidate: the matched series name and season.</summary>
    public sealed record CapturedSeriesIdentity(string Name, int? Season, string? CanonicalName = null);
    public sealed class SimulationProblem(int status, string code, SimulationDiagnostic[]? diagnostics = null) : Exception(code)
    { public int Status { get; } = status; public SimulationDiagnostic[] Diagnostics { get; } = diagnostics ?? []; }
}
