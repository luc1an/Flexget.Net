using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;

namespace FlexGet.Api.Import
{
    /// <summary>The points of an import a caller can observe.</summary>
    internal enum LegacyImportStage
    {
        Extracted,
        /// <summary>Before a series is acquired.</summary>
        SeriesAcquiring,
        /// <summary>After one history record was handed to the store.</summary>
        RecordWritten,
        /// <summary>
        /// After one release occurrence was handled, inside the transaction of the series. An
        /// observer must not call the store here.
        /// </summary>
        OccurrenceWritten,
        /// <summary>After every series was written, before the source is compared again.</summary>
        Verifying,
        /// <summary>After the shared history was published, before the run completes (S1C.1).</summary>
        SharedHistoryPublished,
        /// <summary>After the run completed, before a series is completed.</summary>
        Publishing
    }

    /// <summary>
    /// Transfers extracted legacy evidence into the native store, when a caller asks for it.
    /// Nothing reads the result: the legacy database stays authoritative for every decision.
    /// <para>
    /// An import is <b>not</b> one transaction. Each store operation commits on its own, so a
    /// stopped import leaves what it had written. What it never leaves is a complete history:
    /// a series is marked pending before its first write and completed only after the run
    /// finished, by a run that still holds it.
    /// </para>
    /// <para>
    /// Every attempt is a new run. A stopped run is never resumed.
    /// </para>
    /// </summary>
    internal sealed class LegacySeriesImporter(NativeStateStore store)
    {
        /// <summary>The origin of everything an import writes.</summary>
        internal const string Origin = "legacy-import";
        /// <summary>The cursor of an import run starts with this, which marks it as one.</summary>
        internal const string CursorPrefix = "legacy-series:";
        private const int MaximumStoredSeries = 200;
        private const int MaximumStoredReport = 65536;
        private const int MaximumProvenance = 256;

        private static readonly string[] AmbiguousIdentityCodes =
            ["ambiguous-series-name", "series-name-normalization-mismatch", "alias-normalization-mismatch"];

        /// <summary>The imports of one owner into one store take turns.</summary>
        private static readonly ConditionalWeakTable<NativeStateStore, ConcurrentDictionary<string, SemaphoreSlim>> Turns = new();

        /// <summary>
        /// Imports one legacy database for one owner. An import of the same owner into the
        /// same store waits for the one before it and reads its source only then, so an older
        /// reading of the source never overtakes a newer one.
        /// </summary>
        /// <param name="started">
        /// Called with the new run before anything is written under it, so a caller can record
        /// who asked for it. When it throws, the run fails without having touched a series.
        /// </param>
        /// <returns>The report of the run. A cancellation after the run started is reported, not thrown.</returns>
        /// <exception cref="OperationCanceledException">Cancelled before anything was stored.</exception>
        /// <param name="acknowledged">An operator's acknowledgement of imported seen records that left the source (S1D).</param>
        internal LegacyImportReport Import(string owner, string databasePath, CancellationToken cancellation = default,
            LegacyExtractionLimits? limits = null, Action<LegacyImportStage, long?>? observe = null,
            Action<NativeImportRunRecord>? started = null, string? acknowledged = null)
        {
            var turn = Turns.GetOrCreateValue(store).GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
            turn.Wait(cancellation);
            try { return ImportInTurn(owner, databasePath, cancellation, limits, observe, started, acknowledged); }
            finally { turn.Release(); }
        }

        private LegacyImportReport ImportInTurn(string owner, string databasePath, CancellationToken cancellation,
            LegacyExtractionLimits? limits, Action<LegacyImportStage, long?>? observe, Action<NativeImportRunRecord>? started,
            string? acknowledged)
        {
            var extraction = LegacySeriesExtractor.Extract(databasePath, cancellation, limits);
            observe?.Invoke(LegacyImportStage.Extracted, null);
            var run = store.StartImportRun(owner, extraction.SourceFingerprint, cancellation);
            var session = new Session(store, owner, run.Id, cancellation, observe);
            session.Issues.AddRange(extraction.Diagnostics.Select(Issue));
            var finished = false;
            try
            {
                started?.Invoke(run);
                foreach (var diagnostic in extraction.Diagnostics.Where(d => d.Kind == LegacyDiagnosticKind.Conflict))
                    session.RunConflict(diagnostic.Code, "source");
                // Preflight. A source that cannot be trusted as a whole establishes nothing,
                // so it must not withdraw anything either: no series is acquired or touched.
                if (!Trusted(extraction))
                    return session.Abandon(extraction.SourceFingerprint, LegacyImportOutcome.SourceRejected, null);
                // S1C: from here until this run publishes it, the shared history reads as incomplete.
                store.BeginSharedHistory(owner, run.Id);

                // Before any write: what is already stored is compared with the whole source.
                session.SurveySource(extraction);
                foreach (var series in extraction.Series.OrderBy(series => series.SourceId))
                    session.ImportSeries(series);
                session.ReportMissing();

                observe?.Invoke(LegacyImportStage.Verifying, null);
                var unchanged = SourceUnchanged(databasePath, extraction.SourceFingerprint!, cancellation);
                if (!unchanged) session.Issues.Add(new(LegacyImportIssueKind.Extraction, "source-changed"));
                session.WithholdConflicted(cancellation);
                cancellation.ThrowIfCancellationRequested();

                // Series are already acquired here, so those still held become incomplete.
                if (!unchanged)
                    return session.Abandon(extraction.SourceFingerprint, LegacyImportOutcome.SourceRejected, null);
                ImportSharedHistory(owner, run.Id, databasePath, extraction.SourceFingerprint!, session, cancellation, observe, acknowledged);
                var stored = session.StoredReport(extraction.SourceFingerprint, "verified-awaiting-completion");
                store.FinishImportRun(owner, run.Id, NativeStateStore.ImportStatusCompleted, stored, CancellationToken.None);
                finished = true;
                return session.Publish(extraction.SourceFingerprint);
            }
            catch (SupersededException) when (!finished)
            {
                return session.Abandon(extraction.SourceFingerprint, LegacyImportOutcome.Superseded,
                    new(LegacyImportIssueKind.Authority, "superseded"));
            }
            catch (OperationCanceledException) when (!finished && cancellation.IsCancellationRequested)
            {
                return session.Abandon(extraction.SourceFingerprint, LegacyImportOutcome.Cancelled,
                    new(LegacyImportIssueKind.Cancellation, "cancelled"));
            }
            catch (Exception e) when (!finished && e is not OutOfMemoryException)
            {
                return session.Abandon(extraction.SourceFingerprint, LegacyImportOutcome.PersistenceFailed,
                    new(LegacyImportIssueKind.Persistence, e is NativeHistoryOverflowException ? "native-limit" : "write-failed"));
            }
        }

        /// <summary>
        /// S1C: the seen, movie and retry history of the same library, read from the same verified
        /// bytes and published in one transaction. When it cannot be read it stays incomplete and
        /// the run says so; the series it imported are not affected.
        /// </summary>
        private void ImportSharedHistory(string owner, string runId, string databasePath, string fingerprint, Session session,
            CancellationToken cancellation, Action<LegacyImportStage, long?>? observe, string? acknowledged)
        {
            SharedHistoryExtract? extract;
            try { extract = LegacySharedHistory.Read(databasePath, fingerprint, store.HistoricalConfiguration["FLEXGET_LEGACY_TIME_ZONE"], cancellation); }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidCastException)
            {
                cancellation.ThrowIfCancellationRequested();
                extract = null;
            }
            if (extract is null) { session.Issues.Add(new(LegacyImportIssueKind.Extraction, "shared-history-unavailable")); return; }
            // S1C.1: a source that is not a later state of the imported one is not published; the
            // shared history stays incomplete and the conflict is recorded with the run.
            if (store.PublishSharedHistory(owner, runId, extract, acknowledged) is { } refused)
            {
                // S1D: records that left the source are named by the acknowledgement that would accept exactly them.
                if (refused.Code != NativeStateStore.SharedHistorySuperseded)
                    store.RecordConflict(owner, runId, refused.Code, refused.Acknowledgement is { } token
                        ? $"missing-seen-records:{refused.Missing}:{token}" : "shared-history", null, cancellation);
                session.Issues.Add(new(LegacyImportIssueKind.Reconciliation, refused.Code));
            }
            else observe?.Invoke(LegacyImportStage.SharedHistoryPublished, null);
            foreach (var (part, state) in new[] { ("seen", extract.SeenState), ("retry", extract.FailureState) })
                if (state != LegacySharedHistory.Imported)
                    session.Issues.Add(new(state == LegacySharedHistory.Missing ? LegacyImportIssueKind.Information : LegacyImportIssueKind.Unsupported,
                        $"unsupported-{part}-history-{state}"));
        }

        /// <summary>
        /// Whether the source as a whole can be relied on: it was captured, nothing was found
        /// that concerns every series, and its list of series was read. Findings about one
        /// series do not count here; they keep only that series from completing.
        /// </summary>
        internal static bool Trusted(LegacyExtraction extraction) => extraction.SourceFingerprint is not null
            && extraction.Diagnostics.All(diagnostic => diagnostic.Kind == LegacyDiagnosticKind.Information)
            && (extraction.Series.Count > 0 || extraction.Status == LegacyExtractionStatus.Complete);

        /// <summary>The native store cannot hold the name, so the series has no native record.</summary>
        internal static bool CannotBeNamed(LegacySeriesEvidence evidence) =>
            evidence.Diagnostics.Any(diagnostic => diagnostic.Code == "unsupported-series-name");

        /// <summary>The legacy names do not say which series this is, so nothing is merged.</summary>
        internal static bool HasAmbiguousIdentity(LegacySeriesEvidence evidence) =>
            evidence.Diagnostics.Any(diagnostic => AmbiguousIdentityCodes.Contains(diagnostic.Code));

        /// <summary>Whether the history after a write could no longer be read in full.</summary>
        /// <param name="releases">The distinct release keys the series would hold.</param>
        internal static bool ExceedsNativeLimits(IReadOnlyCollection<ReleaseKey> releases, int seasons, int tasks) =>
            releases.Count > NativeStateStore.MaximumEpisodeHistory
            || releases.GroupBy(key => key.Identifier).Any(group => group.Count() > NativeStateStore.MaximumEpisodeReleases)
            || seasons > NativeStateStore.MaximumSeasonHistory
            || tasks > 256;

        private static bool SourceUnchanged(string databasePath, string fingerprint, CancellationToken cancellation)
        {
            var blockers = new List<string>();
            using var current = LegacyDatabaseSnapshot.Capture(databasePath, blockers, cancellation);
            return current is not null && blockers.Count == 0 && current.Fingerprint == fingerprint;
        }

        private static LegacyImportIssue Issue(LegacyDiagnostic diagnostic) => new(diagnostic.Kind switch
        {
            LegacyDiagnosticKind.Information => LegacyImportIssueKind.Information,
            _ when diagnostic.Code.StartsWith("unsupported", StringComparison.Ordinal)
                || diagnostic.Code is "special-episode-unsupported" or "untyped-episode" => LegacyImportIssueKind.Unsupported,
            _ when AmbiguousIdentityCodes.Contains(diagnostic.Code) => LegacyImportIssueKind.Identity,
            _ => LegacyImportIssueKind.Extraction
        }, diagnostic.Code);

        /// <summary>
        /// Several legacy releases can share one native key. They become one record, which
        /// is downloaded when any of them is.
        /// </summary>
        internal static SortedDictionary<ReleaseKey, Merged> Merge(LegacySeriesEvidence evidence)
        {
            var result = new SortedDictionary<ReleaseKey, Merged>(Comparer<ReleaseKey>.Create((left, right) =>
            {
                var order = string.CompareOrdinal(left.Identifier, right.Identifier);
                if (order == 0) order = string.CompareOrdinal(left.Quality, right.Quality);
                return order != 0 ? order : left.ProperCount.CompareTo(right.ProperCount);
            }));
            foreach (var episode in evidence.Episodes)
                foreach (var release in episode.Releases)
                {
                    var key = new ReleaseKey(episode.Identifier, CanonicalQuality(release.Quality), release.ProperCount);
                    if (!result.TryGetValue(key, out var merged)) result[key] = merged = new();
                    merged.Downloaded |= release.Downloaded;
                    merged.Rows.Add(release.SourceId);
                }
            return result;
        }

        /// <summary>Every release row of the evidence, in the order of the legacy release ids.</summary>
        internal static NativeSourceOccurrence[] Occurrences(LegacySeriesEvidence evidence) =>
            evidence.Episodes.SelectMany(episode => episode.Releases.Select(release => new NativeSourceOccurrence(
                    release.SourceId, episode.Identifier, CanonicalQuality(release.Quality), release.ProperCount, release.Downloaded,
                    evidence.TitleDigests.GetValueOrDefault(release.SourceId))))
                .OrderBy(occurrence => occurrence.SourceReleaseId).ToArray();

        /// <summary>One spelling for one quality, when that spelling reads back as the same quality.</summary>
        internal static string CanonicalQuality(string stored)
        {
            var value = LegacyHistory.StoredQuality(stored)!;
            var name = value.Name;
            return name.Length is > 0 and <= 128 && LegacyHistory.StoredQuality(name) is { } read && read.Equals(value) ? name : stored;
        }

        /// <summary>Stops the import: another run holds a series this one was writing.</summary>
        private sealed class SupersededException : Exception;

        private sealed class Entry(long? legacyId)
        {
            internal long? LegacyId => legacyId;
            internal string? SeriesId { get; set; }
            internal LegacyImportSeriesStatus Status { get; set; } = LegacyImportSeriesStatus.Pending;
            internal List<LegacyImportIssue> Issues { get; } = [];
        }

        internal readonly record struct ReleaseKey(string Identifier, string Quality, int ProperCount);

        internal sealed class Merged
        {
            internal bool Downloaded { get; set; }
            internal List<long> Rows { get; } = [];
        }

        private sealed class Session(NativeStateStore store, string owner, string runId, CancellationToken cancellation,
            Action<LegacyImportStage, long?>? observe)
        {
            private readonly List<Entry> entries = [];
            /// <summary>The native series the source knows, whether or not they could be imported.</summary>
            private readonly HashSet<string> known = new(StringComparer.Ordinal);
            private readonly HashSet<string> conflicted = new(StringComparer.Ordinal);
            private int seriesRead, seriesWritten, releasesRead, rowsWritten, seasonsProcessed, seasonRowsWritten, conflicts;
            private SourceContinuity continuity = new([]);
            private NativeSourceGeneration generation = null!;
            private string? contradiction;
            /// <summary>
            /// Set when a stored release of a series was not observed again as stored: it is
            /// missing from the source, or its stored title can no longer be read.
            /// </summary>
            private bool unobserved;

            internal List<LegacyImportIssue> Issues { get; } = [];

            internal void RunConflict(string code, string detail)
            {
                store.RecordConflict(owner, runId, code, detail, null, cancellation);
                conflicts++;
            }

            /// <summary>Records a conflict about a native series, acquiring it first when needed.</summary>
            private void SeriesConflict(string seriesId, string code, string detail)
            {
                // A frozen series is not acquired: what concerns it is kept as a finding of the run.
                if (store.IsFrozen(owner, seriesId))
                {
                    RunConflict("frozen-series-" + code, detail);
                    return;
                }
                store.VerifyImportSeries(owner, runId, seriesId, cancellation);
                store.RecordConflict(owner, runId, code, detail, seriesId, cancellation);
                conflicted.Add(seriesId);
                conflicts++;
            }

            /// <summary>
            /// Opens the source generation and compares every stored release with the source.
            /// A contradiction is recorded at once, so an interrupted run keeps it.
            /// </summary>
            internal void SurveySource(LegacyExtraction extraction)
            {
                generation = store.BeginSourceGeneration(owner, runId, cancellation);
                continuity = new(store.SourceReleases(owner, cancellation));
                contradiction = continuity.Contradiction(extraction.Series.Select(series =>
                    (CannotBeNamed(series) ? null : store.ResolveSeries(owner, series.Name, cancellation)?.Id, series)));
                if (contradiction is null) return;
                store.ContradictSourceGeneration(owner, runId, contradiction, cancellation);
                Issues.Add(new(LegacyImportIssueKind.Reconciliation, contradiction));
            }

            internal void ImportSeries(LegacySeriesEvidence evidence)
            {
                cancellation.ThrowIfCancellationRequested();
                seriesRead++;
                var entry = new Entry(evidence.SourceId);
                entries.Add(entry);
                entry.Issues.AddRange(evidence.Diagnostics.Select(Issue));
                var source = $"legacy series {evidence.SourceId}";

                if (CannotBeNamed(evidence))
                {
                    entry.Status = LegacyImportSeriesStatus.Skipped;
                    Progress(evidence.SourceId);
                    return;
                }
                if (Reconcile(evidence, entry, source) is not { } series)
                {
                    Progress(evidence.SourceId);
                    return;
                }

                entry.SeriesId = series.Id;
                known.Add(series.Id);
                observe?.Invoke(LegacyImportStage.SeriesAcquiring, evidence.SourceId);
                // Its own outcome: the series is left as it is and every other one is imported.
                if (store.IsFrozen(owner, series.Id))
                {
                    Frozen(entry);
                    Progress(evidence.SourceId);
                    return;
                }
                try
                {
                    store.MarkHistoryPending(owner, series.Id, runId, cancellation);
                    Write(evidence, series, entry, source);
                }
                // Frozen between the check and the write; the transaction refused it.
                catch (NativeSeriesFrozenException)
                {
                    Frozen(entry);
                }
                catch (NativeSeriesConflictException error) when (error.Message == "identification-mismatch")
                {
                    Reject(series.Id, entry, error.Message, source);
                }
                catch (NativeSeriesConflictException) when (!store.HoldsAuthority(owner, runId, series.Id))
                {
                    entry.Status = LegacyImportSeriesStatus.Superseded;
                    entry.Issues.Add(new(LegacyImportIssueKind.Authority, "superseded"));
                    throw new SupersededException();
                }
                Progress(evidence.SourceId);
            }

            private static void Frozen(Entry entry)
            {
                entry.Status = LegacyImportSeriesStatus.Frozen;
                entry.Issues.Add(new(LegacyImportIssueKind.Authority, "series-frozen"));
            }

            /// <summary>
            /// The native series of a legacy series, registered when it is new. Null when the
            /// names do not say which series it is; nothing is merged then.
            /// </summary>
            private NativeSeriesRecord? Reconcile(LegacySeriesEvidence evidence, Entry entry, string source)
            {
                var byName = store.ResolveSeries(owner, evidence.Name, cancellation);
                var byAlias = evidence.Aliases.Select(alias => store.ResolveSeries(owner, alias.Name, cancellation))
                    .OfType<NativeSeriesRecord>().DistinctBy(series => series.Id).ToArray();
                var code = HasAmbiguousIdentity(evidence) ? "ambiguous-series-name"
                    : byName is not null && byName.NormalizedName != evidence.NormalizedName ? "name-is-alias-of-another-series"
                    : byAlias.Any(series => series.Id != byName?.Id) ? "alias-belongs-to-another-series"
                    : null;
                if (code is null)
                    return byName ?? store.RegisterSeries(owner, evidence.Name,
                        evidence.Status == LegacyExtractionStatus.Complete ? evidence.Identification : NativeIdentification.Auto,
                        Origin, cancellation);

                entry.Status = LegacyImportSeriesStatus.Conflicted;
                entry.Issues.Add(new(LegacyImportIssueKind.Identity, code));
                var involved = byAlias.Concat(byName is null ? [] : [byName]).DistinctBy(series => series.Id)
                    .OrderBy(series => series.Id, StringComparer.Ordinal).ToArray();
                foreach (var series in involved)
                {
                    known.Add(series.Id);
                    SeriesConflict(series.Id, code, source);
                }
                if (involved.Length == 0) RunConflict(code, source);
                else entry.SeriesId = byName?.Id;
                return null;
            }

            private void Write(LegacySeriesEvidence evidence, NativeSeriesRecord series, Entry entry, string source)
            {
                var found = evidence.Diagnostics.Where(diagnostic => diagnostic.Kind == LegacyDiagnosticKind.Conflict)
                    .Select(diagnostic => diagnostic.Code).ToArray();
                if (found.Length > 0)
                    SeriesConflict(series.Id, found[0], source + "; codes " + string.Join(',', found));
                // Evidence that is not complete is never written: history cannot be taken back.
                if (evidence.Status != LegacyExtractionStatus.Complete)
                {
                    Withhold(series.Id, entry);
                    return;
                }
                if (!NativeIdentification.SupportsHistory(series.Identification) ||
                    series.Identification != evidence.Identification &&
                    (series.Identification == NativeIdentification.Sequence ||
                     evidence.Identification == NativeIdentification.Sequence && series.Identification != NativeIdentification.Auto))
                {
                    Reject(series.Id, entry, "identification-mismatch", source);
                    return;
                }

                var releases = Merge(evidence);
                releasesRead += evidence.Episodes.Sum(episode => episode.Releases.Count);
                var episodes = store.EpisodeHistory(owner, series.Id, cancellation)
                    .ToDictionary(row => new ReleaseKey(row.Identifier, row.Quality, row.ProperCount));
                var seasons = store.SeasonHistory(owner, series.Id, cancellation).ToDictionary(row => row.Season);
                var packs = evidence.Seasons.ToDictionary(season => season.Season, season => season.PackDownloaded);

                // What an earlier import established as downloaded must still be in the source.
                // Native history is never removed, so a source without it cannot be verified.
                var imported = episodes.Where(row => row.Value.Origin == Origin).ToArray();
                if (imported.Any(row => row.Value.Downloaded && !(releases.TryGetValue(row.Key, out var now) && now.Downloaded)))
                {
                    RejectSource(series.Id, entry, "downloaded-release-not-in-source", source);
                    return;
                }
                if (seasons.Values.Any(row => row.Origin == Origin && row.PackDownloaded && !packs.GetValueOrDefault(row.Season)))
                {
                    RejectSource(series.Id, entry, "season-pack-not-in-source", source);
                    return;
                }
                if (imported.Any(row => !releases.ContainsKey(row.Key)))
                    entry.Issues.Add(new(LegacyImportIssueKind.Information, "retained-release"));

                // The stored release rows establish an order. A row that was downloaded has to be
                // in the source still, and no row may have become something else.
                var occurrences = Occurrences(evidence);
                var inSource = occurrences.ToDictionary(occurrence => occurrence.SourceReleaseId);
                var stored = store.ReleaseOccurrences(owner, series.Id, cancellation);
                if (stored.Any(row => inSource.TryGetValue(row.SourceReleaseId, out var now) && !row.SameRelease(now)))
                {
                    RejectSource(series.Id, entry, "release-occurrence-changed", source);
                    return;
                }
                if (stored.Any(row => row.Downloaded && !(inSource.TryGetValue(row.SourceReleaseId, out var now) && now.Downloaded)))
                {
                    RejectSource(series.Id, entry, "downloaded-occurrence-not-in-source", source);
                    return;
                }
                // The exact title is part of what a release id denotes.
                var held = store.ReleaseTitleDigests(owner, series.Id, cancellation);
                if (occurrences.Any(now => now.TitleDigest is not null && held.TryGetValue(now.SourceReleaseId, out var title)
                        && title != now.TitleDigest))
                {
                    RejectSource(series.Id, entry, "release-title-changed", source);
                    return;
                }
                if (occurrences.Any(now => continuity.HeldByAnotherSeries(series.Id, now.SourceReleaseId)))
                {
                    RejectSource(series.Id, entry, SourceContinuity.ReusedReleaseId, source);
                    return;
                }
                var retained = stored.Count(row => !inSource.ContainsKey(row.SourceReleaseId));
                if (retained > 0) entry.Issues.Add(new(LegacyImportIssueKind.Information, "retained-occurrence"));

                // The store must still be readable in full after the writes.
                var tasks = store.SeriesTasks(owner, series.Id, cancellation);
                var keys = episodes.Keys.Union(releases.Keys).ToArray();
                if (ExceedsNativeLimits(keys, seasons.Keys.Union(packs.Keys).Count(),
                        tasks.Union(evidence.Tasks, StringComparer.Ordinal).Count())
                    || occurrences.Length + retained > NativeStateStore.MaximumEpisodeHistory)
                {
                    entry.Issues.Add(new(LegacyImportIssueKind.Reconciliation, "native-history-limit"));
                    Withhold(series.Id, entry);
                    return;
                }

                var identification = evidence.Identification == NativeIdentification.Auto ? series.Identification : evidence.Identification;
                var aliases = evidence.Aliases.Select(alias => alias.Name).ToArray();
                store.ApplyImportIdentity(owner, runId, series.Id, identification, evidence.BeginIdentifier, aliases, evidence.Tasks, cancellation);

                var prefix = "episode_releases:";
                foreach (var (key, release) in releases)
                {
                    cancellation.ThrowIfCancellationRequested();
                    // A release that was not downloaded is only known to exist. It is not
                    // evidence of a submission.
                    if (store.RecordEpisode(owner, series.Id, key.Identifier, key.Quality, key.ProperCount,
                            release.Downloaded ? NativeEpisodeState.Downloaded : NativeEpisodeState.Discovered,
                            Origin, Provenance(prefix, release.Rows), runId, cancellation))
                        rowsWritten++;
                    observe?.Invoke(LegacyImportStage.RecordWritten, evidence.SourceId);
                }
                // A pack is evidence about a season. No episode is derived from it.
                foreach (var season in evidence.Seasons)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (store.RecordSeason(owner, series.Id, season.Season, season.PackDownloaded, Origin, runId, cancellation))
                        seasonRowsWritten++;
                    seasonsProcessed++;
                    observe?.Invoke(LegacyImportStage.RecordWritten, evidence.SourceId);
                }
                // Last, and as a whole: the order is established only for a history that is written.
                var record = SourceRecord(series.Id, evidence, occurrences, stored, held, retained);
                store.RecordImportOccurrences(owner, runId, series.Id, occurrences,
                    () => observe?.Invoke(LegacyImportStage.OccurrenceWritten, evidence.SourceId), cancellation, record);
                seriesWritten++;

                if (!Persisted(series.Id, evidence, releases, identification))
                {
                    entry.Issues.Add(new(LegacyImportIssueKind.Persistence, "verification-failed"));
                    Withhold(series.Id, entry);
                    return;
                }
                if (!store.HoldsAuthority(owner, runId, series.Id, cancellation))
                    throw new NativeSeriesConflictException("The import run is no longer the verification authority of the series.");
                if (store.SeriesAliases(owner, series.Id, cancellation).Count > aliases.Length
                    || store.SeriesTasks(owner, series.Id, cancellation).Count > evidence.Tasks.Count)
                    entry.Issues.Add(new(LegacyImportIssueKind.Information, "retained-name-or-task"));
            }

            /// <summary>
            /// What this import establishes about the source of a series that passed every
            /// check. A history none of whose stored releases is left in the source is not
            /// shown to continue, and stays so while any stored release is missing from it.
            /// </summary>
            private NativeSeriesSourceInput SourceRecord(string seriesId, LegacySeriesEvidence evidence,
                NativeSourceOccurrence[] occurrences, IReadOnlyList<NativeReleaseOccurrence> stored,
                IReadOnlyDictionary<long, string> held, int retained)
            {
                var lost = stored.Count > 0 && retained == stored.Count
                    || retained > 0 && store.SeriesSource(owner, seriesId, cancellation)?.Reason == NativeStateStore.NoSurvivingRelease;
                // Whatever conflicted with such a release cannot be said to be resolved.
                unobserved |= retained > 0
                    || occurrences.Any(now => now.TitleDigest is null && held.ContainsKey(now.SourceReleaseId));
                var present = occurrences.Select(occurrence => occurrence.SourceReleaseId).ToHashSet();
                var absent = stored.Where(row => !present.Contains(row.SourceReleaseId)).ToArray();
                // The current source has to know the title; a retained release has to have had one.
                var titled = occurrences.Count(occurrence => occurrence.TitleDigest is not null)
                    + absent.Count(row => held.ContainsKey(row.SourceReleaseId));
                var releases = occurrences.Length + absent.Length;
                // The digest is of the source, so it says nothing about a retained release.
                return new(generation.Id, lost ? NativeSourceContinuity.Unestablished : NativeSourceContinuity.Established,
                    lost ? NativeStateStore.NoSurvivingRelease : retained > 0 ? NativeStateStore.RetainedOccurrence : null,
                    releases, titled,
                    retained == 0 && titled == releases ? SeriesEvidenceDigest.Compute(evidence) : null, SeriesEvidenceDigest.Format);
            }

            /// <summary>Reads the series back and compares it with the evidence.</summary>
            private bool Persisted(string seriesId, LegacySeriesEvidence evidence, SortedDictionary<ReleaseKey, Merged> releases,
                string identification)
            {
                var series = store.GetSeries(owner, seriesId, cancellation)!;
                var episodes = store.EpisodeHistory(owner, seriesId, cancellation)
                    .ToDictionary(row => new ReleaseKey(row.Identifier, row.Quality, row.ProperCount));
                var seasons = store.SeasonHistory(owner, seriesId, cancellation).ToDictionary(row => row.Season);
                var aliases = store.SeriesAliases(owner, seriesId, cancellation).Select(alias => alias.Normalized).ToHashSet(StringComparer.Ordinal);
                var tasks = store.SeriesTasks(owner, seriesId, cancellation).ToHashSet(StringComparer.Ordinal);
                var occurrences = store.ReleaseOccurrences(owner, seriesId, cancellation).ToDictionary(row => row.SourceReleaseId);
                var titles = store.ReleaseTitleDigests(owner, seriesId, cancellation);
                return Occurrences(evidence).All(release => occurrences.TryGetValue(release.SourceReleaseId, out var row)
                        && row.SameRelease(release) && (row.Downloaded || !release.Downloaded)
                        && (release.TitleDigest is null || titles.GetValueOrDefault(release.SourceReleaseId) == release.TitleDigest))
                    && series.Identification == identification && series.BeginIdentifier == evidence.BeginIdentifier
                    && releases.All(release => episodes.TryGetValue(release.Key, out var row) && (row.Downloaded || !release.Value.Downloaded))
                    && evidence.Seasons.All(season => seasons.TryGetValue(season.Season, out var row) && (row.PackDownloaded || !season.PackDownloaded))
                    && evidence.Aliases.All(alias => alias.Normalized == series.NormalizedName || aliases.Contains(alias.Normalized))
                    && evidence.Tasks.All(tasks.Contains);
            }

            /// <summary>The legacy rows behind a record; a long list is summarized by its digest.</summary>
            private static string Provenance(string prefix, List<long> rows)
            {
                rows.Sort();
                var list = string.Join(',', rows);
                if (prefix.Length + list.Length <= MaximumProvenance) return prefix + list;
                return $"{prefix}count={rows.Count};first={rows[0]};sha256={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(list)))}";
            }

            private void Reject(string seriesId, Entry entry, string code, string source)
            {
                entry.Issues.Add(new(LegacyImportIssueKind.Reconciliation, code));
                SeriesConflict(seriesId, code, source);
                Withhold(seriesId, entry);
            }

            /// <summary>A rejection because the source contradicts the stored history.</summary>
            private void RejectSource(string seriesId, Entry entry, string code, string source)
            {
                entry.Issues.Add(new(LegacyImportIssueKind.Reconciliation, code));
                SeriesConflict(seriesId, code, source);
                // While the run still holds the series.
                store.RecordSourceConflict(owner, runId, seriesId, code, cancellation);
                Withhold(seriesId, entry);
            }

            private void Withhold(string seriesId, Entry entry)
            {
                store.WithholdImportSeries(owner, runId, seriesId, cancellation);
                entry.Status = Withheld(seriesId);
            }

            private LegacyImportSeriesStatus Withheld(string seriesId) =>
                store.ReadHistoryState(owner, seriesId, cancellation) == NativeHistoryState.Conflicted
                    ? LegacyImportSeriesStatus.Conflicted
                    : LegacyImportSeriesStatus.Incomplete;

            /// <summary>
            /// A series an import established that the source no longer knows is kept as it is
            /// and marked conflicted: a missing row does not prove it should be forgotten.
            /// </summary>
            internal void ReportMissing()
            {
                foreach (var series in store.SeriesFromOrigin(owner, Origin, CursorPrefix, cancellation).Where(series => !known.Contains(series.Id)))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (store.IsFrozen(owner, series.Id))
                    {
                        var kept = new Entry(null) { SeriesId = series.Id };
                        Frozen(kept);
                        entries.Add(kept);
                        RunConflict("frozen-series-missing-from-source", "native series absent from the source");
                        continue;
                    }
                    var entry = new Entry(null) { SeriesId = series.Id, Status = LegacyImportSeriesStatus.Conflicted };
                    entry.Issues.Add(new(LegacyImportIssueKind.Reconciliation, "series-missing-from-source"));
                    entries.Add(entry);
                    SeriesConflict(series.Id, "series-missing-from-source", "native series absent from the source");
                    store.RecordSourceConflict(owner, runId, series.Id, "series-missing-from-source", cancellation);
                }
            }

            /// <summary>A conflict can arrive after a series was written, or concern one that was not imported.</summary>
            internal void WithholdConflicted(CancellationToken token)
            {
                foreach (var seriesId in conflicted.Order(StringComparer.Ordinal))
                {
                    if (store.IsFrozen(owner, seriesId)) continue;
                    store.WithholdImportSeries(owner, runId, seriesId, token);
                    foreach (var entry in entries.Where(entry => entry.SeriesId == seriesId && entry.Status == LegacyImportSeriesStatus.Pending))
                        entry.Status = LegacyImportSeriesStatus.Conflicted;
                }
            }

            /// <summary>Finishes the run as failed, which leaves no series it holds complete.</summary>
            internal LegacyImportReport Abandon(string? fingerprint, LegacyImportOutcome outcome, LegacyImportIssue? issue)
            {
                if (issue is not null) Issues.Add(issue);
                var status = NativeStateStore.ImportStatusRunning;
                try
                {
                    // First, so that a recorded conflict is not overwritten by the failure.
                    WithholdConflicted(CancellationToken.None);
                    store.FinishImportRun(owner, runId, NativeStateStore.ImportStatusFailed, StoredReport(fingerprint, outcome.ToString()), CancellationToken.None);
                    status = NativeStateStore.ImportStatusFailed;
                    foreach (var entry in entries.Where(entry => entry.Status == LegacyImportSeriesStatus.Pending))
                        entry.Status = LegacyImportSeriesStatus.Incomplete;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // The run stays running and its series stay pending, which is never complete.
                    Issues.Add(new(LegacyImportIssueKind.Persistence, "run-not-finished"));
                }
                return Report(fingerprint, outcome, status);
            }

            /// <summary>
            /// Completes the verified series of a completed run. Not cancellable: the run is
            /// already complete and a series left out would only wait for another import.
            /// </summary>
            internal LegacyImportReport Publish(string? fingerprint)
            {
                var failed = false;
                foreach (var entry in entries.Where(entry => entry.Status == LegacyImportSeriesStatus.Pending))
                {
                    try
                    {
                        observe?.Invoke(LegacyImportStage.Publishing, entry.LegacyId);
                        store.MarkHistoryComplete(owner, entry.SeriesId!, runId, CancellationToken.None);
                        entry.Status = LegacyImportSeriesStatus.Completed;
                    }
                    catch (NativeSeriesConflictException)
                    {
                        // Refused: another run or an invalidation got there after verification.
                        entry.Status = LegacyImportSeriesStatus.Superseded;
                        entry.Issues.Add(new(LegacyImportIssueKind.Authority, "completion-refused"));
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        failed = true;
                        entry.Issues.Add(new(LegacyImportIssueKind.Persistence, "completion-failed"));
                    }
                }
                ClearContradiction();
                var outcome = failed ? LegacyImportOutcome.PersistenceFailed
                    : entries.All(entry => entry.Status == LegacyImportSeriesStatus.Completed) ? LegacyImportOutcome.Completed
                    : LegacyImportOutcome.Partial;
                return Report(fingerprint, outcome, NativeStateStore.ImportStatusCompleted);
            }

            /// <summary>
            /// An earlier contradiction is withdrawn only when this run found none, completed
            /// every series that holds stored releases and observed every stored release again.
            /// A conflicting release that merely disappeared is therefore not a resolution.
            /// </summary>
            private void ClearContradiction()
            {
                if (contradiction is not null || generation.Contradiction is null) return;
                var completed = entries.Where(entry => entry.Status == LegacyImportSeriesStatus.Completed)
                    .Select(entry => entry.SeriesId!).ToHashSet(StringComparer.Ordinal);
                if (!continuity.SeriesWithReleases.All(completed.Contains) || unobserved) return;
                try { store.ClearSourceContradiction(owner, runId); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // It stays recorded, which withholds evidence and nothing else.
                    Issues.Add(new(LegacyImportIssueKind.Persistence, "source-state-not-cleared"));
                }
            }

            private void Progress(long legacyId) => store.UpdateImportRun(owner, runId, seriesRead, seriesWritten,
                releasesRead, rowsWritten, conflicts, CursorPrefix + legacyId, cancellation);

            private LegacyImportCounts Counts() =>
                new(seriesRead, seriesWritten, releasesRead, rowsWritten, seasonsProcessed, seasonRowsWritten, conflicts);

            private LegacyImportReport Report(string? fingerprint, LegacyImportOutcome outcome, string status) =>
                new(runId, fingerprint, outcome, status, Counts(),
                    entries.Select(entry => new LegacyImportSeriesResult(entry.LegacyId, entry.SeriesId, entry.Status, entry.Issues.ToArray())).ToArray(),
                    Issues.Distinct().ToArray());

            /// <summary>
            /// The report kept with the run. It is written when the run finishes, so it cannot
            /// say which series were completed afterwards; the series themselves do.
            /// </summary>
            internal string StoredReport(string? fingerprint, string outcome)
            {
                var notable = entries.Where(entry => entry.Status is not LegacyImportSeriesStatus.Pending).ToArray();
                for (var take = MaximumStoredSeries; ; take /= 2)
                {
                    var report = JsonSerializer.Serialize(new
                    {
                        outcome,
                        source = fingerprint,
                        counts = Counts(),
                        issues = Issues.Concat(entries.SelectMany(entry => entry.Issues))
                            .GroupBy(issue => issue.Kind + ":" + issue.Code).OrderBy(group => group.Key, StringComparer.Ordinal)
                            .ToDictionary(group => group.Key, group => group.Count()),
                        verified = entries.Count - notable.Length,
                        series = notable.Take(take).Select(entry => new
                        {
                            legacy = entry.LegacyId,
                            native = entry.SeriesId,
                            status = entry.Status.ToString(),
                            codes = entry.Issues.Select(issue => issue.Code)
                        }),
                        truncated = notable.Length > take
                    });
                    if (report.Length <= MaximumStoredReport || take == 0) return report;
                }
            }
        }
    }
}
