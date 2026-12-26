namespace FlexGet.Api.Import
{
    /// <summary>How one import ended.</summary>
    internal enum LegacyImportOutcome
    {
        /// <summary>The source was complete and every series in it was completed.</summary>
        Completed,
        /// <summary>The run finished, but at least one series was not completed.</summary>
        Partial,
        /// <summary>The source could not be trusted as a whole. No series was completed.</summary>
        SourceRejected,
        /// <summary>Another run took a series over, so this one stopped.</summary>
        Superseded,
        Cancelled,
        /// <summary>Writing the native state failed.</summary>
        PersistenceFailed
    }

    internal enum LegacyImportSeriesStatus
    {
        Completed,
        Incomplete,
        Conflicted,
        /// <summary>The series cannot be represented natively and has no native record.</summary>
        Skipped,
        /// <summary>Another run holds the series.</summary>
        Superseded,
        /// <summary>Written and waiting; the import stopped before deciding it.</summary>
        Pending,
        /// <summary>Frozen under an authority transition: left as it was.</summary>
        Frozen
    }

    internal enum LegacyImportIssueKind
    {
        Extraction,
        Unsupported,
        Identity,
        Reconciliation,
        Authority,
        Persistence,
        Cancellation,
        /// <summary>Something was kept or noticed. It does not prevent completion.</summary>
        Information
    }

    /// <summary>A code and its category. It never carries source or exception text.</summary>
    internal sealed record LegacyImportIssue(LegacyImportIssueKind Kind, string Code);

    /// <param name="LegacyId">The legacy series row, or null for a native series the source no longer knows.</param>
    /// <param name="SeriesId">The native series, when there is one.</param>
    internal sealed record LegacyImportSeriesResult(long? LegacyId, string? SeriesId, LegacyImportSeriesStatus Status,
        IReadOnlyList<LegacyImportIssue> Issues);

    /// <param name="ReleasesRead">Legacy episode releases of the series that were considered for writing.</param>
    /// <param name="EpisodeRowsWritten">Native episode rows inserted or advanced.</param>
    /// <param name="SeasonsProcessed">Season records handed to the store.</param>
    internal sealed record LegacyImportCounts(int SeriesRead, int SeriesWritten, int ReleasesRead, int EpisodeRowsWritten,
        int SeasonsProcessed, int SeasonRowsWritten, int Conflicts);

    /// <param name="RunId">The audit run.</param>
    /// <param name="RunStatus">The final status of the run; running when it could not be finished.</param>
    /// <param name="Issues">The findings about the source or the import as a whole.</param>
    internal sealed record LegacyImportReport(string RunId, string? SourceFingerprint, LegacyImportOutcome Outcome,
        string RunStatus, LegacyImportCounts Counts, IReadOnlyList<LegacyImportSeriesResult> Series,
        IReadOnlyList<LegacyImportIssue> Issues)
    {
        internal int Completed => Series.Count(series => series.Status == LegacyImportSeriesStatus.Completed);
        internal int Incomplete => Series.Count(series => series.Status == LegacyImportSeriesStatus.Incomplete);
        internal int Conflicted => Series.Count(series => series.Status == LegacyImportSeriesStatus.Conflicted);
        internal int Skipped => Series.Count(series => series.Status == LegacyImportSeriesStatus.Skipped);
    }
}
