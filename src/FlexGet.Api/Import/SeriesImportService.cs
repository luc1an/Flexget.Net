using System.Collections.Concurrent;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Import
{
    internal sealed class SeriesImportProblem(string code, int status) : Exception(code)
    {
        internal int Status => status;
    }

    /// <summary>
    /// The operator controlled import of the active legacy source, and the read only reports
    /// about it. It is invoked by an authenticated request only. Nothing here decides anything:
    /// the legacy database stays authoritative for every decision.
    /// <para>
    /// The owner always comes from the authenticated principal, and the database always from
    /// <see cref="ImportedSources"/>. Neither can be named by a caller.
    /// </para>
    /// </summary>
    internal sealed class SeriesImportService(ImportedSources sources, NativeStateStore state, ISeriesImportAudit audit,
        IExecutionHistoryStore ledger, ExecutionGate gate, TimeProvider clock, IHostApplicationLifetime lifetime,
        ILogger<SeriesImportService> logger)
    {
        /// <summary>An import still running after this is cancelled.</summary>
        internal static readonly TimeSpan MaximumImportDuration = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan MaximumComparisonDuration = TimeSpan.FromMinutes(1);
        private const int MaximumCodes = 50;
        private const int MaximumSummaryLength = 8192;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly ConcurrentDictionary<string, SemaphoreSlim> comparing = new(StringComparer.Ordinal);
        /// <summary>The request this process is running for an owner.</summary>
        private readonly ConcurrentDictionary<string, string> active = new(StringComparer.Ordinal);

        /// <summary>Lets a test observe and interrupt the importer. Unused by the application.</summary>
        internal Action<string, LegacyImportStage, long?>? Observe { get; set; }

        /// <summary>
        /// Takes the owner's import turn, so that no import runs while it is held; null when
        /// one is running.
        /// </summary>
        internal IDisposable? TryHold(string owner) => gate.TryHoldImport(owner);

        /// <summary>
        /// Imports the active legacy source for an owner. It holds one source lease from start
        /// to end, so no other source can be activated meanwhile. The lease is thread affine:
        /// call this on a worker thread, which it occupies until it returns.
        /// </summary>
        /// <exception cref="SeriesImportProblem">Refused before anything was recorded.</exception>
        /// <param name="acknowledged">An operator's acknowledgement of imported seen records that left the source (S1D).</param>
        internal SeriesImportResult Import(string owner, CancellationToken request, string? acknowledged = null)
        {
            using var turn = TryHold(owner) ?? throw new SeriesImportProblem("series-import-busy", 409);
            // Keeps the ledger open until the end of the request has been recorded.
            using var ownership = ledger.AcquireExecutionLease();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(request, lifetime.ApplicationStopping);
            limit.CancelAfter(MaximumImportDuration);
            // A request cancelled before it was recorded did nothing.
            limit.Token.ThrowIfCancellationRequested();
            using var lease = sources.Acquire();
            var requestId = "SI" + Guid.NewGuid().ToString("N");
            var requested = clock.GetUtcNow();
            var sourceKind = sources.ActiveSource;
            active[owner] = requestId;
            try
            {
                // Before anything is imported: without this record there is no import.
                audit.BeginSeriesImport(requestId, owner, owner, sourceKind, requested);
                return Run(owner, requestId, requested, sourceKind, lease.DatabasePath, limit.Token, acknowledged);
            }
            finally { active.TryRemove(owner, out _); }
        }

        private SeriesImportResult Run(string owner, string requestId, DateTimeOffset requested, string sourceKind,
            string? databasePath, CancellationToken cancellation, string? acknowledged = null)
        {
            string outcome;
            SeriesImportSummary? summary = null;
            NativeImportRunRecord? run = null;
            try
            {
                if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
                    outcome = SeriesImportState.SourceUnavailable;
                else
                {
                    // Recorded before anything is imported; a failure stops the import.
                    state.FenceBaselines(owner, "import-review-required");
                    var report = new LegacySeriesImporter(state).Import(owner, databasePath, cancellation,
                        observe: Observe is { } observe ? (stage, id) => observe(owner, stage, id) : null,
                        started: value =>
                        {
                            audit.AttributeSeriesImport(requestId, owner, value.Id, value.SourceFingerprint);
                            run = value;
                        }, acknowledged: acknowledged);
                    outcome = report.Outcome switch
                    {
                        LegacyImportOutcome.Completed => SeriesImportState.Completed,
                        LegacyImportOutcome.Partial => SeriesImportState.Partial,
                        LegacyImportOutcome.SourceRejected => SeriesImportState.SourceRejected,
                        LegacyImportOutcome.Superseded => SeriesImportState.Superseded,
                        LegacyImportOutcome.Cancelled => SeriesImportState.Cancelled,
                        _ => SeriesImportState.PersistenceFailed
                    };
                    summary = Summarize(report);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                outcome = SeriesImportState.Cancelled;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The type only: a message can carry a path or source text.
                logger.LogWarning("Series import failed with {ErrorType}.", e.GetType().Name);
                outcome = SeriesImportState.Failed;
            }

            string? generation = null, stored = null, status = null;
            var finished = clock.GetUtcNow();
            var recorded = true;
            try
            {
                generation = state.SourceGeneration(owner)?.Id;
                if (run is not null) status = state.GetImportRun(owner, run.Id)?.Status;
                if (summary is not null) stored = Store(summary);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                logger.LogWarning("Series import state could not be read back: {ErrorType}.", e.GetType().Name);
            }
            try { audit.FinishSeriesImport(requestId, owner, outcome, generation, stored, finished); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The request stays unfinished in the audit, which is reported as interrupted.
                logger.LogWarning("Series import outcome could not be recorded: {ErrorType}.", e.GetType().Name);
                recorded = false;
            }
            return new(new(requestId, outcome, outcome == SeriesImportState.Completed, owner, sourceKind, requested, finished,
                run?.Id, status, run?.SourceFingerprint, generation, summary), recorded);
        }

        private static SeriesImportSummary Summarize(LegacyImportReport report)
        {
            // What was only noticed or kept is not a reason for anything.
            var codes = report.Issues.Concat(report.Series.SelectMany(series => series.Issues))
                .Where(issue => issue.Kind != LegacyImportIssueKind.Information)
                .GroupBy(issue => issue.Code, StringComparer.Ordinal)
                .Select(group => new SeriesImportCode(group.Key, group.Count()))
                .OrderByDescending(code => code.Count).ThenBy(code => code.Code, StringComparer.Ordinal).ToArray();
            int Count(LegacyImportSeriesStatus status) => report.Series.Count(series => series.Status == status);
            return new(new(report.Series.Count, Count(LegacyImportSeriesStatus.Completed), Count(LegacyImportSeriesStatus.Incomplete),
                    Count(LegacyImportSeriesStatus.Conflicted), Count(LegacyImportSeriesStatus.Skipped),
                    Count(LegacyImportSeriesStatus.Superseded), Count(LegacyImportSeriesStatus.Pending),
                    report.Series.Count(series => series.Issues.Any(issue => issue.Kind == LegacyImportIssueKind.Unsupported)),
                    Count(LegacyImportSeriesStatus.Frozen)),
                report.Counts.ReleasesRead, report.Counts.EpisodeRowsWritten, report.Counts.Conflicts,
                codes.Take(MaximumCodes).ToArray(), codes.Length > MaximumCodes);
        }

        private static string Store(SeriesImportSummary summary)
        {
            var text = JsonSerializer.Serialize(summary, Json);
            return text.Length <= MaximumSummaryLength ? text
                : JsonSerializer.Serialize(summary with { Codes = [], CodesTruncated = true }, Json);
        }

        private SeriesImportView View(string owner, SeriesImportAudit item)
        {
            var current = item.Outcome ?? (IsActive(owner, item.RequestId) ? SeriesImportState.Active : SeriesImportState.Interrupted);
            return new(item.RequestId, current, current == SeriesImportState.Completed, item.Operator, item.SourceKind,
                item.Requested, item.Finished, item.RunId,
                item.RunId is null ? null : state.GetImportRun(owner, item.RunId)?.Status, item.SourceFingerprint,
                item.GenerationId, item.Summary is null ? null : JsonSerializer.Deserialize<SeriesImportSummary>(item.Summary, Json));
        }

        /// <summary>
        /// A request writes its outcome before it stops being active. One that reads as
        /// unfinished and is not active may have ended between the two, so it is read again:
        /// only what is still unfinished then is reported as interrupted.
        /// </summary>
        private (SeriesImportAudit[] Items, int Total) Audits(string owner, int page, int perPage)
        {
            var result = audit.SeriesImports(owner, page, perPage);
            return result.Items.Any(item => item.Outcome is null && !IsActive(owner, item.RequestId))
                ? audit.SeriesImports(owner, page, perPage)
                : result;
        }

        private bool IsActive(string owner, string requestId) =>
            active.TryGetValue(owner, out var running) && running == requestId;

        /// <summary>The imports of an owner, newest first.</summary>
        internal SeriesImportPage History(string owner, int page, int perPage)
        {
            var (items, total) = Audits(owner, page, perPage);
            return new(items.Select(item => View(owner, item)).ToArray(), total, page, perPage);
        }

        internal SeriesImportStatusView Status(string owner, CancellationToken cancellation)
        {
            var latest = Audits(owner, 1, 1).Items.Select(item => View(owner, item)).FirstOrDefault();
            var running = latest?.State == SeriesImportState.Active || active.ContainsKey(owner);
            var generation = state.SourceGeneration(owner, cancellation);
            var series = state.ListSeries(owner, cancellation);
            int Count(NativeHistoryState value) => series.Count(item => item.HistoryState == value);
            // This non-blocking source-import status reports imported completeness only.
            // Audited native baselines have separate applicability in the factual view.
            int complete = Count(NativeHistoryState.Complete),
                pending = Count(NativeHistoryState.Pending), incomplete = Count(NativeHistoryState.Incomplete),
                conflicted = Count(NativeHistoryState.Conflicted);
            // No source lease: the status must not wait behind a source replacement.
            return new(running, latest?.State ?? SeriesImportState.NeverImported, latest,
                generation is null ? null : new(generation.Id, generation.Basis, generation.Contradiction),
                new(series.Count, complete, pending, incomplete, conflicted,
                    series.Count - complete - pending - incomplete - conflicted),
                sources.ActiveSource);
        }

        /// <summary>The current source as one captured extraction, held for one request.</summary>
        private sealed record Captured(SeriesCurrentSource Source, ILookup<string, LegacySeriesEvidence>? Series);

        private static readonly Captured NotCompared = new(new("not-compared", null), null);

        /// <summary>
        /// Captures and reads the active source. Read only: it starts no import run and writes
        /// no evidence. The source lease is released before this returns.
        /// </summary>
        private Captured Capture(string owner, CancellationToken request, bool exclusive = true)
        {
            // Background work takes a turn of its own, so an operator is never told to wait for it.
            var turn = exclusive ? comparing.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1)) : new SemaphoreSlim(1, 1);
            if (!turn.Wait(0)) throw new SeriesImportProblem("series-import-comparison-busy", 409);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(request, lifetime.ApplicationStopping);
                limit.CancelAfter(MaximumComparisonDuration);
                using var lease = sources.Acquire();
                if (string.IsNullOrWhiteSpace(lease.DatabasePath) || !File.Exists(lease.DatabasePath))
                    return new(new("unavailable", null), null);
                LegacyExtraction extraction;
                try { extraction = LegacySeriesExtractor.Extract(lease.DatabasePath, limit.Token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    return new(new("unavailable", null), null);
                }
                if (extraction.SourceFingerprint is null) return new(new("unavailable", null), null);
                // The importer's own rule for a source that says something about its series.
                if (!LegacySeriesImporter.Trusted(extraction))
                    return new(new("not-reliable", extraction.SourceFingerprint), null);
                return new(new("read", extraction.SourceFingerprint),
                    extraction.Series.ToLookup(series => series.NormalizedName, StringComparer.Ordinal));
            }
            finally { turn.Release(); }
        }

        /// <summary>The comparison of every series of an owner with one capture of the active copy. Read only.</summary>
        /// <remarks>Ambiguous is null when the names of the copy could not be read.</remarks>
        internal IReadOnlyDictionary<string, (string State, string? Reason, bool? Ambiguous)> CompareAll(string owner,
            CancellationToken cancellation, bool exclusive = true)
        {
            var captured = Capture(owner, cancellation, exclusive);
            var result = new Dictionary<string, (string, string?, bool?)>(StringComparer.Ordinal);
            // Names that more than one series of the copy claims, as itself or as an alias.
            var contested = captured.Series?.SelectMany(group => group)
                .SelectMany(series => series.Aliases.Select(alias => alias.Normalized).Append(series.NormalizedName)
                    .Distinct(StringComparer.Ordinal))
                .GroupBy(name => name, StringComparer.Ordinal).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var series in state.ListSeries(owner, cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                if (state.SeriesReport(owner, series.Id, cancellation) is not { } report) continue;
                var comparison = Compare(report, captured);
                bool? ambiguous = null;
                if (captured.Series is { } copy)
                {
                    var found = copy[report.Series.NormalizedName].ToArray();
                    ambiguous = found.Length > 1 || found.Any(LegacySeriesImporter.HasAmbiguousIdentity) ||
                        state.SeriesAliases(owner, series.Id, cancellation).Select(alias => alias.Normalized)
                            .Append(report.Series.NormalizedName).Any(contested!.Contains);
                }
                result[series.Id] = (comparison.State, comparison.Reason, ambiguous);
            }
            return result;
        }

        /// <summary>
        /// Compares the recorded series digest, of the format S2 defines, with the same digest
        /// of the captured copy.
        /// </summary>
        private static SeriesComparison Compare(NativeSeriesReport report, Captured captured)
        {
            var fingerprint = captured.Source.Fingerprint;
            bool? unchanged = fingerprint is null || report.Evidence.SourceFingerprint is null
                ? null : fingerprint == report.Evidence.SourceFingerprint;
            SeriesComparison Unknown(string reason) => new("unknown", reason, unchanged);
            if (captured.Source.State == "not-compared") return Unknown("not-compared");
            if (captured.Source.State == "unavailable") return new("unavailable", "source-unavailable", null);
            if (captured.Series is null) return Unknown("source-not-reliable");
            if (!report.Evidence.Available) return Unknown("recorded-evidence-unavailable");
            var found = captured.Series[report.Series.NormalizedName].ToArray();
            if (found.Length == 0) return new("changed", "series-not-in-source", unchanged);
            if (found.Length > 1 || LegacySeriesImporter.HasAmbiguousIdentity(found[0]))
                return Unknown("current-series-ambiguous");
            if (SeriesEvidenceDigest.Compute(found[0]) is not { } digest) return Unknown("current-evidence-incomplete");
            return digest == report.Evidence.Digest && report.Evidence.DigestFormat == SeriesEvidenceDigest.Format
                ? new("matching", null, unchanged)
                : new("changed", "series-digest-differs", unchanged);
        }

        private static SeriesReportView Project(NativeSeriesReport report, Captured captured)
        {
            var evidence = report.Evidence;
            var series = report.Series;
            return new(series.Id, series.CanonicalName, series.Identification,
                new(Code(series.HistoryState.ToString()),
                    series.HistoryState == NativeHistoryState.Complete),
                new(Code(report.Ordering.ToString()), report.Ordering == NativeOrderingStatus.Ordered),
                new(evidence.Available, evidence.Refusal, evidence.GenerationId, evidence.GenerationBasis, report.Contradiction,
                    Code(evidence.Continuity.ToString()), evidence.ContinuityReason, evidence.TitlesComplete,
                    evidence.TitledReleases, evidence.Digest, evidence.DigestFormat, evidence.SourceFingerprint),
                report.StoredOccurrences,
                report.VerifiedBy is { } run ? new(run.Id, run.Finished, run.SourceFingerprint) : null,
                Compare(report, captured), "not-provable");
        }

        /// <summary>An enumeration name as a code: <c>HistoryNotComplete</c> is <c>history-not-complete</c>.</summary>
        private static string Code(string name) => string.Concat(name.Select((c, i) =>
            char.IsUpper(c) ? (i == 0 ? "" : "-") + char.ToLowerInvariant(c) : c.ToString()));

        internal SeriesReportPage Series(string owner, int page, int perPage, bool compare, CancellationToken cancellation)
        {
            var all = state.ListSeries(owner, cancellation);
            var captured = compare ? Capture(owner, cancellation) : NotCompared;
            var items = all.Skip((int)Math.Min((long)(page - 1) * perPage, all.Count)).Take(perPage)
                .Select(series => state.SeriesReport(owner, series.Id, cancellation))
                .OfType<NativeSeriesReport>().Select(report => Project(report, captured)).ToArray();
            return new(items, all.Count, page, perPage, captured.Source);
        }

        /// <returns>Null when the owner has no such series.</returns>
        internal SeriesReportResult? One(string owner, string seriesId, bool compare, CancellationToken cancellation)
        {
            // An unknown series costs no capture.
            if (state.GetSeries(owner, seriesId, cancellation) is null) return null;
            var captured = compare ? Capture(owner, cancellation) : NotCompared;
            return state.SeriesReport(owner, seriesId, cancellation) is { } report
                ? new(Project(report, captured), captured.Source) : null;
        }
    }
}
