namespace FlexGet.Api.Import
{
    // The contract of the assessment report. Its JSON form is compared between assessments: a renamed or
    // removed member requires a new ReportVersion. It carries codes, counts, legacy row
    // numbers and fingerprints only, never source text.

    /// <summary>How much of the source an import into an empty native store would complete.</summary>
    internal enum LegacyAssessmentVerdict
    {
        /// <summary>Every series would be completed.</summary>
        Ready,
        /// <summary>Some series would be completed and some would not.</summary>
        Partial,
        /// <summary>The source passes preflight, but no series would be completed.</summary>
        NoneImportable,
        /// <summary>The source passes preflight and holds no series.</summary>
        Empty,
        /// <summary>The source as a whole would be rejected. No series would be completed.</summary>
        Blocked
    }

    /// <summary>What a series' own evidence allows, whatever concerns the source as a whole.</summary>
    internal enum LegacySeriesReadiness
    {
        Ready,
        Incomplete,
        Conflicted,
        /// <summary>Only features that are not implemented keep it from being imported.</summary>
        Unsupported,
        /// <summary>The history was not read, so the series could not be evaluated.</summary>
        Unknown
    }

    internal enum LegacyDiagnosticSeverity { Information, Warning, Error }

    internal enum LegacyDiagnosticImpact { None, Series, Source }

    /// <param name="Snapshot">captured or not-captured.</param>
    /// <param name="Consistency">consistent, changed or not-verified.</param>
    /// <param name="Integrity">ok, failed or not-checked.</param>
    /// <param name="Schema">compatible, incompatible or not-checked.</param>
    /// <param name="MissingSchema">The required tables and table.column names that are absent.</param>
    internal sealed record LegacyAssessmentSource(string? Fingerprint, long? SizeBytes, bool Readable, string Snapshot,
        string Consistency, string Integrity, string Schema, IReadOnlyList<string> MissingSchema);

    /// <summary>Raw row counts of the source. A count is null when its table cannot be read.</summary>
    /// <param name="DownloadedSeasonPacks">Distinct series and season pairs with a downloaded season release.</param>
    internal sealed record LegacyAssessmentLibrary(long? Series, long? Aliases, long? TaskAssociations, long? Episodes,
        long? EpisodeReleases, long? DownloadedReleases, long? Seasons, long? DownloadedSeasonPacks);

    /// <summary>
    /// The rows of one table whose parent does not exist. Such a row cannot be associated with
    /// an existing series; the missing parent numbers are all that is known about it.
    /// </summary>
    /// <param name="NullParentRows">Rows that name no parent at all.</param>
    /// <param name="ViaOrphanedParent">Releases whose episode exists but whose series does not.</param>
    /// <param name="MissingParents">How many distinct parent numbers are missing.</param>
    /// <param name="FirstMissingParentIds">The lowest of them, at most <see cref="LegacyImportAssessment.MaximumParentSample"/>.</param>
    /// <param name="FirstRowId">The lowest orphaned row.</param>
    internal sealed record LegacyAssessmentOrphans(string Category, long Rows, long NullParentRows, long ViaOrphanedParent,
        long MissingParents, IReadOnlyList<long> FirstMissingParentIds, long? FirstRowId)
    {
        /// <summary>Rows an import excludes without being blocked by them.</summary>
        public long HarmlessRows { get; init; }
        /// <summary>Rows that make the whole source unusable.</summary>
        public long BlockingRows => Rows - HarmlessRows;
    }

    /// <param name="Importable">Series an import would complete now. Zero when the source is blocked.</param>
    /// <param name="Blocked">Series an import would not complete now.</param>
    /// <param name="Ready">Series whose own evidence is sufficient, also when the source is blocked.</param>
    /// <param name="ExceedingLimits">Series with a finding about a bound. They are also counted above.</param>
    /// <param name="GlobalBlockers">The codes that make the whole source unusable.</param>
    internal sealed record LegacyAssessmentReadiness(LegacyAssessmentVerdict Verdict, bool PassesPreflight, bool HistoryAssessed,
        int TotalSeries, int Importable, int Blocked, int Ready, int Incomplete, int Conflicted, int Unsupported, int Unknown,
        int ExceedingLimits, IReadOnlyList<string> GlobalBlockers);

    /// <param name="LegacySeriesId">The legacy series row.</param>
    /// <param name="ExpectedImportStatus">What an import into an empty native store would report; null when the source is blocked.</param>
    /// <param name="Codes">The codes of the series, in ordinal order.</param>
    /// <param name="NativeReleaseRecords">The native episode records the releases would merge into.</param>
    internal sealed record LegacyAssessmentSeries(long LegacySeriesId, LegacySeriesReadiness Readiness,
        LegacyImportSeriesStatus? ExpectedImportStatus, bool ExceedsLimits, string Identification, IReadOnlyList<string> Codes,
        int Episodes, int Releases, int DownloadedReleases, int DownloadedSeasonPacks, int SkippedRows, int NativeReleaseRecords);

    /// <summary>The impact of one limitation of the importer.</summary>
    /// <param name="Series">How many series it concerns.</param>
    /// <param name="Occurrences">How often it was found.</param>
    internal sealed record LegacyAssessmentFeature(string Category, int Series, long Occurrences);

    /// <param name="LegacySeriesId">Null when the finding concerns the source as a whole.</param>
    /// <param name="Impact">Whether it blocks the whole source, one series, or nothing.</param>
    internal sealed record LegacyAssessmentDiagnostic(string Code, LegacyDiagnosticSeverity Severity, LegacyDiagnosticImpact Impact,
        long? LegacySeriesId, long? RowId, long Occurrences);

    /// <summary>Something that would have to change before the blocked part could be imported.</summary>
    internal sealed record LegacyAssessmentChange(string Code, string Action);

    /// <summary>
    /// What is known about where the source comes from. <see cref="Verified"/> is always false:
    /// nothing in a database proves it is the one that should be migrated.
    /// </summary>
    /// <param name="ImportHistory">not-consulted, consulted or unavailable.</param>
    /// <param name="Status">
    /// not-checked, unknown, no-previous-import, same-as-latest-completed-import,
    /// same-as-earlier-run or differs-from-previous-runs.
    /// </param>
    /// <param name="SameAsPreviousAssessment">Null when no earlier report was given or a fingerprint is missing.</param>
    internal sealed record LegacyAssessmentIdentity(bool Verified, string ImportHistory, string Status, int? PreviousRuns,
        int? RunsWithSameFingerprint, int? CompletedRunsWithSameFingerprint, string? LatestCompletedFingerprint,
        int? ImportedSeries, int? ImportedSeriesAbsentFromSource, bool? SameAsPreviousAssessment);

    /// <summary>The only part of a report that differs between two assessments of the same input.</summary>
    internal sealed record LegacyAssessmentExecution(long DurationMilliseconds);

    /// <param name="Review">What an operator has to confirm before any import, as codes.</param>
    /// <param name="Library">Null when the database could not be read.</param>
    /// <param name="Series">Ordered by legacy series id.</param>
    /// <param name="Diagnostics">Source findings first, then by series id and code.</param>
    internal sealed record LegacyAssessmentReport(int ReportVersion, LegacyAssessmentSource Source, LegacyAssessmentLibrary? Library,
        IReadOnlyList<LegacyAssessmentOrphans> Orphans, LegacyAssessmentReadiness Readiness, LegacyAssessmentIdentity Identity,
        IReadOnlyList<string> Review, IReadOnlyList<LegacyAssessmentChange> RequiredChanges,
        IReadOnlyList<LegacyAssessmentFeature> UnsupportedFeatures, IReadOnlyList<LegacyAssessmentSeries> Series,
        IReadOnlyList<LegacyAssessmentDiagnostic> Diagnostics, LegacyExtractionLimits Limits, LegacyAssessmentExecution Execution);
}
