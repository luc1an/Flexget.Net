namespace FlexGet.Api.Import
{
    /// <summary>The body of an import request. It can name no source and no owner.</summary>
    internal sealed record SeriesImportInput(bool Confirm);

    /// <summary>The state of one import request, as stored or as this process knows it.</summary>
    internal static class SeriesImportState
    {
        internal const string NeverImported = "never-imported";
        /// <summary>This process is running it now.</summary>
        internal const string Active = "active";
        /// <summary>It was never finished and this process is not running it.</summary>
        internal const string Interrupted = "interrupted";
        internal const string Completed = "completed";
        internal const string Partial = "partial";
        internal const string SourceRejected = "source-rejected";
        internal const string SourceUnavailable = "source-unavailable";
        internal const string Superseded = "superseded";
        internal const string Cancelled = "cancelled";
        internal const string PersistenceFailed = "persistence-failed";
        internal const string Failed = "failed";
    }

    /// <summary>
    /// Series of one run by how they ended. <paramref name="Unsupported"/> counts those with a
    /// finding about something unsupported, whatever their status, so it overlaps the others.
    /// </summary>
    internal sealed record SeriesImportSeriesCounts(int Total, int Completed, int Incomplete, int Conflicted, int Skipped,
        int Superseded, int Pending, int Unsupported, int Frozen = 0);

    internal sealed record SeriesImportCode(string Code, int Count);

    /// <summary>Bounded counts and codes of one run. No name, title or path.</summary>
    internal sealed record SeriesImportSummary(SeriesImportSeriesCounts Series, int ReleasesRead, int EpisodeRowsWritten,
        int Conflicts, SeriesImportCode[] Codes, bool CodesTruncated);

    /// <param name="Complete">True only when every series of the source was completed.</param>
    /// <param name="RunStatus">The status stored with the native run, which may still be running.</param>
    internal sealed record SeriesImportView(string RequestId, string State, bool Complete, string Operator, string SourceKind,
        DateTimeOffset RequestedAt, DateTimeOffset? FinishedAt, string? RunId, string? RunStatus, string? SourceFingerprint,
        string? GenerationId, SeriesImportSummary? Summary);

    /// <param name="Recorded">False when the end of the request could not be written to the audit.</param>
    internal sealed record SeriesImportResult(SeriesImportView Import, bool Recorded);

    internal sealed record SeriesImportGeneration(string Id, string Basis, string? Contradiction);

    /// <summary>The native series of the owner now, by history state.</summary>
    internal sealed record SeriesImportHistoryCounts(int Total, int Complete, int Pending, int Incomplete, int Conflicted, int Other);

    internal sealed record SeriesImportStatusView(bool Active, string State, SeriesImportView? Latest,
        SeriesImportGeneration? Generation, SeriesImportHistoryCounts Series, string ActiveSource);

    internal sealed record SeriesImportPage(SeriesImportView[] Items, int Total, int Page, int PerPage);

    internal sealed record SeriesHistoryView(string State, bool Complete);

    internal sealed record SeriesOrderingView(string Status, bool Readable);

    /// <summary>The recorded source identity evidence of a series.</summary>
    internal sealed record SeriesSourceView(bool Available, string? Refusal, string? GenerationId, string? GenerationBasis,
        string? Contradiction, string Continuity, string? ContinuityReason, bool TitlesComplete, int TitledReleases,
        string? Digest, int? DigestFormat, string? Fingerprint);

    internal sealed record SeriesVerifiedRun(string RunId, DateTimeOffset? FinishedAt, string? SourceFingerprint);

    /// <summary>
    /// How the recorded evidence compares with a copy captured for this request.
    /// <paramref name="State"/> is <c>matching</c>, <c>changed</c>, <c>unknown</c> or
    /// <c>unavailable</c> and is about the series digest. <paramref name="FileUnchanged"/> only
    /// says whether the database file is byte for byte the one the evidence came from.
    /// </summary>
    internal sealed record SeriesComparison(string State, string? Reason, bool? FileUnchanged);

    /// <param name="MatchesLivePython">Always <c>not-provable</c>: only a copy can be read.</param>
    internal sealed record SeriesReportView(string Id, string Name, string Identification, SeriesHistoryView History,
        SeriesOrderingView Ordering, SeriesSourceView Source, int StoredReleaseOccurrences, SeriesVerifiedRun? LastVerifiedRun,
        SeriesComparison Comparison, string MatchesLivePython);

    /// <param name="State"><c>not-compared</c>, <c>read</c>, <c>not-reliable</c> or <c>unavailable</c>.</param>
    internal sealed record SeriesCurrentSource(string State, string? Fingerprint);

    internal sealed record SeriesReportPage(SeriesReportView[] Items, int Total, int Page, int PerPage,
        SeriesCurrentSource CurrentSource);

    internal sealed record SeriesReportResult(SeriesReportView Series, SeriesCurrentSource CurrentSource);
}
