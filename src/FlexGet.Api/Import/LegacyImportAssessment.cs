using System.Diagnostics;
using FlexGet.Api.Configuration;
using FlexGet.Api.Series;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Import
{
    /// <summary>What to assess.</summary>
    /// <param name="DatabasePath">The legacy database. Only a private captured copy of it is queried.</param>
    /// <param name="StatePath">A native state database whose import records are read, never written.</param>
    /// <param name="Owner">The owner whose import records are read. Required with <paramref name="StatePath"/>.</param>
    /// <param name="PreviousFingerprint">The fingerprint of an earlier assessment, to compare with.</param>
    internal sealed record LegacyAssessmentRequest(string DatabasePath, string? StatePath = null, string? Owner = null,
        string? PreviousFingerprint = null, LegacyExtractionLimits? Limits = null);

    /// <summary>
    /// Says what an import of a legacy database would do, without doing it.
    /// <para>
    /// It writes nothing: not to the source, not to any native state, and it starts no import
    /// run. The only file it creates is the private temporary copy of the source that the
    /// extraction reads, which is removed again.
    /// </para>
    /// <para>
    /// The extraction is <see cref="LegacySeriesExtractor"/> and the per series decisions are
    /// those of <see cref="LegacySeriesImporter"/>. The prediction is for an import into a
    /// native store that holds none of these series: how an existing native history would
    /// reconcile with the source is not assessed.
    /// </para>
    /// </summary>
    internal static class LegacyImportAssessment
    {
        internal const int ReportVersion = 1;
        internal const int MaximumParentSample = 20;

        private static readonly string[] UnsupportedCodes =
        [
            "unsupported-series-name", "unsupported-series-identification", "unsupported-episode-identification",
            "special-episode-unsupported", "untyped-episode", "unsupported-begin-episode", "unsupported-alias"
        ];

        /// <param name="beforeVerify">Called before the source is compared with the captured copy.</param>
        /// <exception cref="OperationCanceledException">Cancelled. There is no partial report.</exception>
        internal static LegacyAssessmentReport Assess(LegacyAssessmentRequest request, CancellationToken cancellation = default,
            Action? beforeVerify = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.DatabasePath);
            if (request.StatePath is not null && request.Owner is null)
                throw new ArgumentException("An owner is required to read import records.", nameof(request));
            cancellation.ThrowIfCancellationRequested();
            var clock = Stopwatch.StartNew();
            var limits = request.Limits ?? new();
            var size = Size(request.DatabasePath);

            var inspection = new LegacySourceInspection();
            var extraction = LegacySeriesExtractor.Extract(request.DatabasePath, cancellation, limits, beforeVerify,
                db => inspection.Run(db, cancellation));
            cancellation.ThrowIfCancellationRequested();

            var passes = LegacySeriesImporter.Trusted(extraction);
            var series = extraction.Series.Select(evidence => Evaluate(evidence, extraction.HistoryRead, passes)).ToArray();

            var diagnostics = extraction.Diagnostics.Concat(extraction.Series.SelectMany(item => item.Diagnostics))
                .Select(Diagnostic).ToList();
            diagnostics.AddRange(CaptureDiagnostics(request.DatabasePath, extraction, size));
            if (inspection.Failed)
                diagnostics.Add(new("assessment-inspection-failed", LegacyDiagnosticSeverity.Warning, LegacyDiagnosticImpact.None, null, null, 1));
            var ordered = diagnostics.OrderBy(item => item.LegacySeriesId ?? long.MinValue)
                .ThenBy(item => item.Code, StringComparer.Ordinal).ToArray();

            var blockers = ordered.Where(item => item.Impact == LegacyDiagnosticImpact.Source)
                .Select(item => item.Code).Distinct().ToList();
            // Preflight can fail without a finding of its own; never leave that unexplained.
            if (!passes && blockers.Count == 0) blockers.Add("series-list-not-read");

            var ready = series.Count(item => item.Readiness == LegacySeriesReadiness.Ready);
            var importable = series.Count(item => item.ExpectedImportStatus == LegacyImportSeriesStatus.Completed);
            var verdict = !passes ? LegacyAssessmentVerdict.Blocked
                : series.Length == 0 ? LegacyAssessmentVerdict.Empty
                : importable == series.Length ? LegacyAssessmentVerdict.Ready
                : importable > 0 ? LegacyAssessmentVerdict.Partial
                : LegacyAssessmentVerdict.NoneImportable;
            var readiness = new LegacyAssessmentReadiness(verdict, passes, extraction.HistoryRead, series.Length, importable,
                series.Length - importable, ready,
                series.Count(item => item.Readiness == LegacySeriesReadiness.Incomplete),
                series.Count(item => item.Readiness == LegacySeriesReadiness.Conflicted),
                series.Count(item => item.Readiness == LegacySeriesReadiness.Unsupported),
                series.Count(item => item.Readiness == LegacySeriesReadiness.Unknown),
                series.Count(item => item.ExceedsLimits), blockers);

            var identity = Identity(request, extraction, cancellation);
            var source = Source(extraction, inspection, size);
            // How many orphans are harmless is what the extraction decided; it is not judged twice.
            var harmless = extraction.Diagnostics
                .Where(diagnostic => diagnostic.Code is "orphan-season-empty" or "orphan-season-undownloaded")
                .Sum(diagnostic => (long)diagnostic.Occurrences);
            var orphans = inspection.Orphans
                .Select(item => item.Category == "seasons-without-series" ? item with { HarmlessRows = harmless } : item).ToArray();
            var review = Review(extraction, readiness, identity);
            if (harmless > 0) review.Add("orphan-seasons-excluded");

            return new(ReportVersion, source,
                source.Integrity == "failed" ? null : inspection.Library,
                source.Integrity == "failed" ? [] : orphans,
                readiness, identity, review, Changes(ordered, blockers),
                Features(extraction, inspection), series, ordered, limits,
                new(clock.ElapsedMilliseconds));
        }

        private static long? Size(string path)
        {
            try { return new FileInfo(path) is { Exists: true } file ? file.Length : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }

        private static bool IsLimit(string code) => code.EndsWith("-limit", StringComparison.Ordinal);

        private static LegacyAssessmentSeries Evaluate(LegacySeriesEvidence evidence, bool historyRead, bool passes)
        {
            // The series' own findings only: what concerns the source is reported separately.
            var own = evidence.Diagnostics.Where(diagnostic => diagnostic.Kind != LegacyDiagnosticKind.Information).ToArray();
            var conflicted = own.Any(diagnostic => diagnostic.Kind == LegacyDiagnosticKind.Conflict);
            var skipped = LegacySeriesImporter.CannotBeNamed(evidence);
            var merged = LegacySeriesImporter.Merge(evidence);
            var tooLarge = LegacySeriesImporter.ExceedsNativeLimits(merged.Keys, evidence.Seasons.Count, evidence.Tasks.Count);

            // The order of the importer: a name it cannot hold, then contradictions, then gaps.
            var expected = skipped ? LegacyImportSeriesStatus.Skipped
                : LegacySeriesImporter.HasAmbiguousIdentity(evidence) || conflicted ? LegacyImportSeriesStatus.Conflicted
                : own.Length > 0 || !historyRead || tooLarge ? LegacyImportSeriesStatus.Incomplete
                : LegacyImportSeriesStatus.Completed;
            var readiness = conflicted && !skipped ? LegacySeriesReadiness.Conflicted
                : own.Length > 0 && own.All(diagnostic => UnsupportedCodes.Contains(diagnostic.Code)) ? LegacySeriesReadiness.Unsupported
                : skipped ? LegacySeriesReadiness.Unsupported
                : own.Length > 0 || tooLarge ? LegacySeriesReadiness.Incomplete
                : !historyRead ? LegacySeriesReadiness.Unknown
                : LegacySeriesReadiness.Ready;

            var codes = evidence.Diagnostics.Select(diagnostic => diagnostic.Code)
                .Concat(tooLarge ? ["native-history-limit"] : []).Distinct().Order(StringComparer.Ordinal).ToArray();
            return new(evidence.SourceId, readiness, passes ? expected : null, codes.Any(IsLimit), evidence.Identification, codes,
                evidence.Counts.Episodes, evidence.Counts.Releases, evidence.Counts.DownloadedReleases,
                evidence.Counts.DownloadedSeasonPacks, evidence.Counts.SkippedRows, merged.Count);
        }

        private static LegacyAssessmentDiagnostic Diagnostic(LegacyDiagnostic diagnostic)
        {
            var severity = diagnostic.Kind switch
            {
                LegacyDiagnosticKind.Conflict => LegacyDiagnosticSeverity.Error,
                LegacyDiagnosticKind.Incomplete => LegacyDiagnosticSeverity.Warning,
                _ => LegacyDiagnosticSeverity.Information
            };
            var impact = diagnostic.Kind == LegacyDiagnosticKind.Information ? LegacyDiagnosticImpact.None
                : diagnostic.SeriesId is null ? LegacyDiagnosticImpact.Source
                : LegacyDiagnosticImpact.Series;
            return new(diagnostic.Code, severity, impact, diagnostic.SeriesId, diagnostic.FirstRowId, diagnostic.Occurrences);
        }

        /// <summary>Says why a source could not be captured, where that can be told from the file itself.</summary>
        private static IEnumerable<LegacyAssessmentDiagnostic> CaptureDiagnostics(string path, LegacyExtraction extraction, long? size)
        {
            if (extraction.SourceFingerprint is not null) yield break;
            static LegacyAssessmentDiagnostic Blocker(string code) =>
                new(code, LegacyDiagnosticSeverity.Warning, LegacyDiagnosticImpact.Source, null, null, 1);
            if (size is null) { yield return Blocker("source-not-found"); yield break; }
            if (size > ImportedSources.MaxDatabaseBytes) yield return Blocker("source-size-limit");
            if (new[] { "-journal", "-wal" }.Any(suffix => Size(path + suffix) > 0)) yield return Blocker("source-has-journal");
            var header = new byte[20];
            var read = 0;
            try
            {
                using var file = File.OpenRead(path);
                read = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (read < header.Length || !header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8))
                yield return Blocker("source-not-sqlite");
            else if (header[18] != 1 || header[19] != 1)
                yield return Blocker("source-wal-mode");
        }

        private static LegacyAssessmentSource Source(LegacyExtraction extraction, LegacySourceInspection inspection, long? size)
        {
            var codes = extraction.Diagnostics.Select(diagnostic => diagnostic.Code).ToHashSet(StringComparer.Ordinal);
            var captured = extraction.SourceFingerprint is not null;
            var unreadable = codes.Contains("legacy-database-unreadable");
            var integrity = codes.Contains("legacy-database-integrity") || unreadable ? "failed" : captured && inspection.Ran ? "ok" : "not-checked";
            var readable = captured && integrity == "ok";
            var consistency = !captured ? "not-verified"
                : codes.Contains("mounted-history-changed-during-simulation") ? "changed"
                // Without a completed read the source was never compared again.
                : unreadable || codes.Contains("legacy-history-unavailable") || codes.Contains("standalone-history-snapshot-required") ? "not-verified"
                : "consistent";
            var schema = !readable || inspection.Failed ? "not-checked" : inspection.MissingSchema.Count == 0 ? "compatible" : "incompatible";
            return new(extraction.SourceFingerprint, size, readable, captured ? "captured" : "not-captured", consistency, integrity,
                schema, readable ? inspection.MissingSchema : []);
        }

        private static LegacyAssessmentIdentity Identity(LegacyAssessmentRequest request, LegacyExtraction extraction,
            CancellationToken cancellation)
        {
            bool? same = request.PreviousFingerprint is null || extraction.SourceFingerprint is null
                ? null
                : request.PreviousFingerprint == extraction.SourceFingerprint;
            LegacyAssessmentIdentity Without(string history) => new(false, history, "not-checked", null, null, null, null, null, null, same);
            if (request.StatePath is null) return Without("not-consulted");

            // The names an import would resolve. Without a series list absence means nothing.
            HashSet<string>? names = null;
            if (LegacySeriesImporter.Trusted(extraction) || extraction.Series.Count > 0)
                names = extraction.Series.Where(series => !LegacySeriesImporter.CannotBeNamed(series))
                    .SelectMany(series => series.Aliases.Select(alias => SeriesReader.NormalizeName(alias.Name)).Append(series.NormalizedName))
                    .ToHashSet(StringComparer.Ordinal);
            NativeImportEvidence found;
            try
            {
                found = NativeStateStore.ReadImportEvidence(request.StatePath, request.Owner!, extraction.SourceFingerprint, names,
                    LegacySeriesImporter.Origin, LegacySeriesImporter.CursorPrefix, cancellation);
            }
            catch (InvalidDataException) { return Without("unavailable"); }

            var status = extraction.SourceFingerprint is null ? "unknown"
                : found.TotalRuns == 0 ? "no-previous-import"
                : found.LatestCompletedFingerprint == extraction.SourceFingerprint ? "same-as-latest-completed-import"
                : found.RunsWithFingerprint > 0 ? "same-as-earlier-run"
                : "differs-from-previous-runs";
            return new(false, "consulted", status, found.TotalRuns, found.RunsWithFingerprint, found.CompletedRunsWithFingerprint,
                found.LatestCompletedFingerprint, found.ImportedSeries, found.ImportedSeriesAbsent, same);
        }

        private static List<string> Review(LegacyExtraction extraction, LegacyAssessmentReadiness readiness, LegacyAssessmentIdentity identity)
        {
            // Always: no property of a database proves it is the intended source.
            var review = new List<string> { "source-identity-unverified" };
            if (readiness.PassesPreflight && extraction.Series.Count == 0) review.Add("source-is-empty");
            else if (readiness.PassesPreflight && extraction.Series.All(series => series.Counts.Releases == 0 && series.Seasons.Count == 0))
                review.Add("source-holds-no-history");
            if (identity.ImportHistory == "not-consulted") review.Add("native-history-not-consulted");
            if (identity.ImportHistory == "unavailable") review.Add("native-history-unavailable");
            if (identity.Status == "differs-from-previous-runs") review.Add("fingerprint-differs-from-previous-runs");
            if (identity.ImportedSeries > 0) review.Add("existing-native-history-not-reconciled");
            if (identity.ImportedSeriesAbsentFromSource > 0) review.Add("imported-series-absent-from-source");
            if (identity.SameAsPreviousAssessment == false) review.Add("source-differs-from-previous-assessment");
            return review;
        }

        private static LegacyAssessmentChange[] Changes(LegacyAssessmentDiagnostic[] diagnostics, List<string> blockers) =>
            diagnostics.Where(item => item.Impact != LegacyDiagnosticImpact.None).Select(item => item.Code).Concat(blockers)
                .Distinct().Order(StringComparer.Ordinal).Select(code => new LegacyAssessmentChange(code, Action(code))).ToArray();

        /// <summary>What it would take. Nothing here is ever done automatically.</summary>
        private static string Action(string code) => code switch
        {
            "source-not-found" => "Supply the path of an existing database.",
            "source-size-limit" => "The database exceeds the supported size; importer support for larger sources is needed.",
            "source-has-journal" or "source-wal-mode" or "standalone-history-snapshot-required" =>
                "Supply a standalone rollback-journal copy, taken with Python FlexGet stopped.",
            "source-not-sqlite" or "legacy-database-unreadable" or "legacy-database-integrity" =>
                "Supply an intact SQLite copy of the database.",
            "legacy-history-unavailable" => "Make the database readable and not locked, then assess again.",
            "mounted-history-changed-during-simulation" => "Assess a copy that nothing writes to.",
            "series-list-not-read" => "Resolve the findings that keep the series list from being read.",
            _ when code.StartsWith("legacy-schema-missing-", StringComparison.Ordinal) =>
                "Supply a database with the series schema of a supported FlexGet version.",
            _ when code.StartsWith("orphan-", StringComparison.Ordinal) =>
                "Decide how rows without a parent are handled. The source is not repaired and no row is ignored.",
            _ when IsLimit(code) => "A bound is exceeded; the importer's limits would have to support this size.",
            _ when code.StartsWith("unsupported", StringComparison.Ordinal) || code is "special-episode-unsupported" or "untyped-episode" =>
                "Importer support for this feature is needed; until then the series is not imported.",
            _ when code.StartsWith("malformed", StringComparison.Ordinal) =>
                "The rows cannot be interpreted; inspect them in a copy of the source.",
            _ => "The source contradicts itself; an operator has to decide which of the rows is right."
        };

        private static LegacyAssessmentFeature[] Features(LegacyExtraction extraction, LegacySourceInspection inspection)
        {
            var result = new List<LegacyAssessmentFeature>();
            void Add(string category, int series, long occurrences)
            {
                if (series > 0 || occurrences > 0) result.Add(new(category, series, occurrences));
            }
            void Codes(string category, Func<LegacySeriesEvidence, LegacyDiagnostic, bool> matches)
            {
                var found = extraction.Series
                    .Select(series => series.Diagnostics.Where(diagnostic => matches(series, diagnostic)).ToArray())
                    .Where(diagnostics => diagnostics.Length > 0).ToArray();
                Add(category, found.Length, found.Sum(diagnostics => (long)diagnostics.Sum(diagnostic => diagnostic.Occurrences)));
            }
            void Mode(string category, params string[] modes)
            {
                var count = extraction.Series.Count(series => modes.Contains(series.Identification));
                Add(category, count, count);
            }
            static bool NonAscii(LegacySeriesEvidence series) => series.Name.Any(c => c > 127);

            Codes("alias-conflicts", (_, d) => d.Code is "malformed-alias" or "unsupported-alias" or "alias-normalization-mismatch");
            Codes("ambiguous-identity", (_, d) => d.Code is "ambiguous-series-name" or "series-name-normalization-mismatch" or "duplicate-series-row");
            Mode("date-identification", "date");
            Codes("extraction-limits", (_, d) => IsLimit(d.Code));
            Codes("invalid-begin", (_, d) => d.Code is "invalid-begin-episode" or "unsupported-begin-episode");
            Codes("malformed-releases", (_, d) => d.Code == "malformed-release");
            Codes("non-ascii-names", (series, d) => d.Code == "unsupported-series-name" && NonAscii(series));
            Mode("other-identification", "id", "unsupported");
            Codes("other-unrepresentable-names", (series, d) => d.Code == "unsupported-series-name" && !NonAscii(series));
            Mode("sequence-identification", "sequence");
            Codes("specials", (_, d) => d.Code == "special-episode-unsupported");
            // Episodes of another type inside a series that is otherwise identified by episode.
            Codes("mixed-episode-identification", (series, d) => d.Code == "unsupported-episode-identification"
                && series.Identification is "ep" or "auto");
            Codes("unsupported-identifier-formats", (_, d) => d.Code is "malformed-episode" or "untyped-episode");
            Add("unsupported-release-quality", inspection.UnsupportedQualitySeries, inspection.UnsupportedQualityReleases);
            return result.OrderBy(feature => feature.Category, StringComparer.Ordinal).ToArray();
        }
    }
}
