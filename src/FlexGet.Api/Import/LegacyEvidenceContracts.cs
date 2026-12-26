namespace FlexGet.Api.Import
{
    /// <summary>
    /// How far extracted evidence can be relied on. This describes the extraction only; it is
    /// not the completeness of a native history, which only an import run may establish.
    /// </summary>
    internal enum LegacyExtractionStatus
    {
        /// <summary>Every row concerned was read and validated.</summary>
        Complete,
        /// <summary>Something was missing, unreadable, unsupported or over a bound.</summary>
        Incomplete,
        /// <summary>The source contradicts itself. Takes precedence over incomplete.</summary>
        Conflicted
    }

    internal enum LegacyDiagnosticKind { Information, Incomplete, Conflict }

    /// <summary>
    /// One finding. It carries a code and legacy row numbers only, never source text.
    /// </summary>
    /// <param name="SeriesId">The legacy series concerned, or null for the whole source.</param>
    /// <param name="FirstRowId">The first legacy row that showed the finding, when there is one.</param>
    /// <param name="Occurrences">How often the finding occurred.</param>
    internal sealed record LegacyDiagnostic(string Code, LegacyDiagnosticKind Kind, long? SeriesId, long? FirstRowId, int Occurrences);

    internal sealed record LegacyAlias(long SourceId, string Name, string Normalized);

    /// <param name="Quality">The stored quality description, already validated.</param>
    internal sealed record LegacyRelease(long SourceId, string Quality, int ProperCount, bool Downloaded);

    /// <param name="Identifier">The canonical episodic or numeric sequence identifier.</param>
    internal sealed record LegacyEpisode(long SourceId, string Identifier, int Season, int Number, IReadOnlyList<LegacyRelease> Releases);

    /// <summary>
    /// The evidence of one season, merged over its legacy rows. A season counts as a downloaded
    /// pack when any of its releases is downloaded.
    /// </summary>
    internal sealed record LegacySeason(int Season, IReadOnlyList<long> SourceIds, int Releases, bool PackDownloaded)
    {
        /// <summary>The ids of the downloaded season release rows, ascending.</summary>
        internal IReadOnlyList<long> DownloadedReleaseIds { get; init; } = [];
    }

    /// <param name="SkippedRows">Rows of the series that are not part of the evidence because they could not be used.</param>
    internal sealed record LegacyEvidenceCounts(int Aliases, int Tasks, int Episodes, int Releases, int DownloadedReleases,
        int Seasons, int DownloadedSeasonPacks, int SkippedRows);

    /// <summary>The extracted evidence of one legacy series.</summary>
    /// <param name="SourceId">The legacy series row, the provenance of everything below.</param>
    /// <param name="NormalizedName">The normalized spelling of <paramref name="Name"/> used by the native store.</param>
    /// <param name="StoredIdentification">The identification mode stored in the legacy row, if any.</param>
    /// <param name="Identification">The mode Python FlexGet would derive: ep, date, sequence, id, auto or unsupported.</param>
    /// <param name="BeginIdentifier">The canonical identifier of the begin episode, if any.</param>
    internal sealed record LegacySeriesEvidence(long SourceId, string Name, string NormalizedName,
        string? StoredIdentification, string Identification, string? BeginIdentifier,
        IReadOnlyList<LegacyAlias> Aliases, IReadOnlyList<string> Tasks,
        IReadOnlyList<LegacyEpisode> Episodes, IReadOnlyList<LegacySeason> Seasons,
        LegacyExtractionStatus Status, IReadOnlyList<LegacyDiagnostic> Diagnostics, LegacyEvidenceCounts Counts)
    {
        /// <summary>
        /// The title digest of each release, by legacy release id. A release without an entry
        /// has an unknown title. Titles themselves are never kept.
        /// </summary>
        internal IReadOnlyDictionary<long, string> TitleDigests { get; init; } = new Dictionary<long, string>();

        /// <summary>
        /// The source was read completely and holds no release for this series. An extraction
        /// that is not complete is never a verified empty history, however little it holds.
        /// </summary>
        internal bool IsVerifiedEmpty => Status == LegacyExtractionStatus.Complete && Counts.Releases == 0 &&
            Seasons.All(season => season.Releases == 0);
    }

    /// <summary>The result of one extraction.</summary>
    /// <param name="SourceFingerprint">The hash of the captured source, or null when it could not be captured.</param>
    /// <param name="Status">Complete only when the source and every series are complete.</param>
    /// <param name="Series">Ordered by legacy series id.</param>
    /// <param name="Diagnostics">The findings about the source as a whole.</param>
    internal sealed record LegacyExtraction(string? SourceFingerprint, LegacyExtractionStatus Status,
        IReadOnlyList<LegacySeriesEvidence> Series, IReadOnlyList<LegacyDiagnostic> Diagnostics)
    {
        internal int SeriesCount => Series.Count;

        /// <summary>Whether the history tables were read, so that each series was evaluated.</summary>
        internal bool HistoryRead { get; init; }
    }

    /// <summary>The bounds of one extraction. Exceeding a bound is reported, never truncated silently.</summary>
    internal sealed record LegacyExtractionLimits
    {
        // The bounds over the whole source. Beyond the series, alias and task bounds no series
        // is returned; beyond a history bound no history is returned.
        internal int Series { get; init; } = 4096;
        internal int Aliases { get; init; } = 4096;
        internal int TaskRows { get; init; } = 16384;
        internal int EpisodeRows { get; init; } = 100_000;
        internal int ReleaseRows { get; init; } = 200_000;
        internal int SeasonRows { get; init; } = 16384;
        internal int SeasonReleaseRows { get; init; } = 65536;

        // The bounds of one series, matching what the native store can hold. A series beyond
        // one of them is returned without any history.
        internal int TasksPerSeries { get; init; } = 256;
        internal int EpisodesPerSeries { get; init; } = 8192;
        internal int ReleasesPerSeries { get; init; } = 8192;
        internal int ReleasesPerEpisode { get; init; } = 1024;
        internal int SeasonsPerSeries { get; init; } = 1024;
    }
}
