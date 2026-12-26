using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using FlexGet.StatefulCompatibility;

namespace FlexGet.Api.State
{
    /// <summary>One release of the unified order.</summary>
    /// <param name="Imported">
    /// True for a release of the imported Python library, ordered by
    /// <paramref name="Position"/> as its source release id. Otherwise the position is the
    /// ledger sequence of the first verified discovery.
    /// </param>
    /// <param name="HeldBy">Null when not held; else <c>imported</c> or how a hand-off is known.</param>
    internal sealed record UnifiedRelease(bool Imported, long Position, string? GenerationId, string Episode, string Quality,
        int ProperCount, string? TitleDigest, string? HeldBy)
    {
        internal bool Held => HeldBy is not null;
    }

    /// <param name="Episode">The episode concerned, or null when the reason is not about one.</param>
    internal sealed record UnifiedRefusal(string Code, string? Episode = null);

    /// <summary>
    /// The history of one series as imported evidence followed by native events. With any
    /// refusal there are no releases: an incomplete history is never shown as a shorter one.
    /// It is not authority. Nothing decides from it.
    /// </summary>
    internal sealed record UnifiedHistory(IReadOnlyList<UnifiedRelease> Releases, IReadOnlyList<UnifiedRefusal> Refusals)
    {
        internal bool Complete => Refusals.Count == 0;

        /// <summary>
        /// Projects complete ordered evidence into the existing acceptance evaluator's input.
        /// This does not select an authority, read a database or evaluate a candidate.
        /// </summary>
        internal EpisodeAcceptanceSnapshot? Snapshot(NativeSeriesRecord series, string configuredName)
        {
            if (!Complete || !NativeIdentification.SupportsHistory(series.Identification) ||
                series.HistoryState is not (NativeHistoryState.Complete or NativeHistoryState.InitializedEmpty))
                return null;
            var releases = new List<EpisodeHistoryRecord>();
            foreach (var release in Releases)
            {
                if (LegacyHistory.StoredQuality(release.Quality) is not { } quality) return null;
                releases.Add(new("N" + (releases.Count + 1), release.Episode, quality, release.ProperCount, release.Held));
            }
            return new(configuredName, true, series.BeginIdentifier is null, true, releases, series.BeginIdentifier, series.Identification == NativeIdentification.Sequence ? "sequence" : "ep");
        }
    }

    /// <summary>
    /// An operator decision that still holds for the evidence it was made about.
    /// </summary>
    /// <param name="Series">The series an attributed manual addition belongs to.</param>
    internal sealed record ResolvedConflict(string Disposition, string? Series = null);

    /// <summary>The keys that name a conflict, shared by the reader and the recovery inventory.</summary>
    internal static class ConflictKeys
    {
        internal static string Uncertain(string execution, string entry) => $"uncertain:{execution}:{entry}";
        internal static string Manual(string execution, string entry) => $"manual:{execution}:{entry}";
        internal static string Reservation(string execution, string entry) => $"reservation:{execution}:{entry}";
        internal static string Execution(string execution) => $"execution:{execution}";
        internal static string Discovery(string? configured, string? canonical, string code) =>
            $"discovery:{SeriesReader.NormalizeName(canonical ?? configured ?? "")}:{code}";
        internal static string Generation(string generation) => $"generation:{generation}";
        internal static string Foreign(string ledger) => $"foreign:{ledger}";
    }

    /// <summary>What the unified order is read from, loaded once for any number of series.</summary>
    internal sealed record UnifiedInputs(IReleaseLedger Ledger, LedgerReleaseEvidence Evidence,
        IReadOnlyList<ReleaseObservation> Pending, IReadOnlyList<NativeReleaseEvent> Events,
        IReadOnlyList<string> Unintended, IReadOnlyList<string> Unobserved,
        IReadOnlyDictionary<string, ResolvedConflict> Resolved)
    {
        /// <summary>Facts an operator established that cannot be put in an order.</summary>
        internal IReadOnlyList<RecoveryContradiction> Contradictions { get; init; } = [];
        /// <summary>
        /// Set only by native task execution (S1, S1B), never by parity or recovery: the execution
        /// evaluating its own entries. Its own open intent is the submission it is making, not
        /// another acquisition; the open and uncertain intents of every other execution still
        /// refuse. With it, a manual submission that names its series and episode concerns that
        /// series alone and is protected per episode by the caller instead of refusing the series,
        /// and one in <see cref="ManualMovies"/> concerns no series. Every other manual
        /// submission still refuses every series: its attribution cannot be established.
        /// </summary>
        internal string? Execution { get; init; }
        /// <summary>The caller-owned source lease, used synchronously for baseline validation.</summary>
        internal Configuration.ImportedSources.Lease? SourceLease { get; init; }
        /// <summary>Manual submissions (<c>execution:entry</c>) recorded as movies, for native execution only.</summary>
        internal IReadOnlySet<string> ManualMovies { get; init; } = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>
        /// The last submission intent sequence before native authority (S1D, S1D.1), for native
        /// execution only. A manual submission after it that cannot be classified is an ordinary
        /// addition under native authority: its torrent stays reserved, and it withholds no series.
        /// One at or before it was reported at the transition and still withholds every series until
        /// an operator resolves it.
        /// </summary>
        internal long? ActivationBoundary { get; init; }

        internal static UnifiedInputs Load(NativeStateStore store, IReleaseLedger ledger, string owner,
            IReadOnlyDictionary<string, ResolvedConflict>? resolved = null, CancellationToken cancellation = default,
            IReadOnlyList<NativeReleaseEvent>? events = null)
        {
            // The ledger is read before the events: what is projected in between is then at
            // worst reported as not projected, never missed.
            var evidence = ledger.ReleaseEvidence(owner);
            var checkpoint = store.ObservationCheckpoint(owner, ledger.ReleaseLedgerId, cancellation);
            var pending = ledger.Observations(owner, checkpoint, int.MaxValue);
            var recovery = ledger as IRecoveryLedger;
            return new(ledger, evidence, pending, events ?? store.ReleaseEvents(owner, cancellation),
                recovery?.UnintendedSubmissions(owner).Select(s => ConflictKeys.Reservation(s.ExecutionId, s.EntryId)).ToArray()
                    ?? [.. Enumerable.Repeat("", evidence.SubmissionsWithoutIntent)],
                recovery?.UnobservedExecutions(owner).Select(e => ConflictKeys.Execution(e.Id)).ToArray()
                    ?? [.. Enumerable.Repeat("", evidence.ExecutionsWithoutDiscovery)],
                resolved ?? new Dictionary<string, ResolvedConflict>())
            { Contradictions = recovery?.Contradictions(owner) ?? [] };
        }
    }

    /// <summary>Reads native events beside imported history and the ledger. Writes nothing.</summary>
    internal static class UnifiedReleaseHistory
    {
        internal static UnifiedHistory Read(NativeStateStore store, IReleaseLedger ledger, string owner, string seriesId,
            CancellationToken cancellation = default, IReadOnlyDictionary<string, ResolvedConflict>? resolved = null) =>
            Read(store, UnifiedInputs.Load(store, ledger, owner, resolved, cancellation), owner, seriesId, cancellation);

        internal static UnifiedHistory Read(NativeStateStore store, UnifiedInputs inputs, string owner, string seriesId,
            CancellationToken cancellation = default)
        {
            var refusals = new List<UnifiedRefusal>();
            void Refuse(string code, string? episode = null)
            {
                var refusal = new UnifiedRefusal(code, episode);
                if (!refusals.Contains(refusal)) refusals.Add(refusal);
            }

            if (store.GetSeries(owner, seriesId, cancellation) is not { } series) return new([], [new("series-unknown")]);
            var names = store.SeriesAliases(owner, seriesId, cancellation).Select(alias => alias.Normalized)
                .Append(series.NormalizedName).ToHashSet(StringComparer.Ordinal);
            var associations = store.Associations(owner);
            bool Mine(string? eventSeries, string? configured, string? canonical, bool hasOriginalRefusal = false)
            {
                var found = associations.Resolve(eventSeries, configured, canonical);
                if (found.SeriesId is null && found.Concerns(seriesId) && !hasOriginalRefusal) Refuse("association-" + found.Kind);
                return found.Is(seriesId);
            }

            var (ledger, evidence, pending, events) = (inputs.Ledger, inputs.Evidence, inputs.Pending, inputs.Events);
            var resolved = inputs.Resolved;

            // ---- imported history, in source order ----
            var releases = new List<UnifiedRelease>();
            var imported = new List<(UnifiedRelease Release, long TitleRun)>();
            var (titleRuns, runs) = store.ImportPositions(owner, seriesId);
            var generation = store.SourceGeneration(owner, cancellation);
            if (series.HistoryState == NativeHistoryState.Complete)
            {
                var ordered = store.OrderedHistory(owner, seriesId, cancellation);
                if (ordered.Status != NativeOrderingStatus.Ordered) Refuse("imported-history-unavailable");
                if (series.Identification == NativeIdentification.Sequence &&
                    ordered.Status == NativeOrderingStatus.Ordered && ordered.Releases.Count == 0)
                {
                    // A begin without any release is history only while verified imported evidence says so.
                    if (series.BeginIdentifier is null) Refuse("sequence-empty-source-unverified");
                    else if (store.IsFrozen(owner, seriesId) ||
                        store.SourceEvidence(owner, seriesId, cancellation) is not { Refusal: null, Digest: not null, SourceFingerprint: not null })
                        Refuse("sequence-begin-only");
                }
                if (ordered.DownloadedSeasonPack) Refuse("season-pack-unsupported");
                var titles = store.ReleaseTitleDigests(owner, seriesId, cancellation);
                foreach (var row in ordered.Releases)
                    imported.Add((new(true, row.SourceReleaseId, generation?.Id, row.Identifier, row.Quality, row.ProperCount,
                            titles.GetValueOrDefault(row.SourceReleaseId), row.Downloaded ? "imported" : null),
                        titleRuns.GetValueOrDefault(row.SourceReleaseId, long.MaxValue)));
            }
            else if (series.HistoryState != NativeHistoryState.InitializedEmpty) Refuse("imported-history-unavailable");
            else if (Recovery.HistoricalBaselines.Applicability(store, ledger, owner, seriesId, cancellation, inputs.SourceLease) is { } baselineRefusal) Refuse(baselineRefusal);
            if (store.ExternalEvidence(owner, seriesId).Length != 0) Refuse("external-episode-evidence-unordered");
            if (generation?.Contradiction is not null) Refuse("source-generation-contradicted");

            // ---- native events ----
            if (events.Any(item => item.LedgerId != ledger.ReleaseLedgerId && !resolved.ContainsKey(ConflictKeys.Foreign(item.LedgerId))))
                Refuse("events-of-another-ledger");
            var mine = events.Where(item => item.LedgerId == ledger.ReleaseLedgerId &&
                Mine(item.SeriesId, item.ConfiguredSeries, item.CanonicalSeries, item.Refusal is not null)).ToArray();
            // Uncertain association withholds the release, not its original diagnostic.
            // Recovery must retain the established remedy for every concerned series.
            foreach (var item in events.Where(item => item.LedgerId == ledger.ReleaseLedgerId && item.Refusal is not null))
            {
                var association = associations.Resolve(item.SeriesId, item.ConfiguredSeries, item.CanonicalSeries);
                if (association.SeriesId is null && association.Concerns(seriesId) &&
                    (!item.IsObservation || !resolved.ContainsKey(ConflictKeys.Discovery(item.ConfiguredSeries, item.CanonicalSeries, item.Refusal!))))
                    Refuse(item.Refusal!, item.Episode);
            }
            var native = new List<(UnifiedRelease Release, string? BaselineRun)>();

            int ImportedMatch(NativeReleaseEvent item) => imported.FindIndex(row =>
                row.Release.Episode == item.Episode && row.Release.ProperCount == item.ProperCount &&
                row.Release.TitleDigest == item.TitleDigest && NativeStateStore.SameQuality(row.Release.Quality, item.Quality!));
            int NativeMatch(NativeReleaseEvent item) => native.FindIndex(row =>
                row.Release.Episode == item.Episode && row.Release.ProperCount == item.ProperCount &&
                row.Release.TitleDigest == item.TitleDigest && NativeStateStore.SameQuality(row.Release.Quality, item.Quality!));
            bool Usable(NativeReleaseEvent item)
            {
                if (item.Refusal is not null)
                {
                    // Native execution (S1B): a manual submission that names its episode has no
                    // position; the caller protects that episode, the rest of the series stays.
                    if (inputs.Execution is not null && item.Refusal == "manual-submission-unattributed" && item.Episode is not null)
                        return false;
                    // Reviewed sightings still give no position; they only stop withholding the rest.
                    if (!item.IsObservation || !resolved.ContainsKey(ConflictKeys.Discovery(item.ConfiguredSeries, item.CanonicalSeries, item.Refusal)))
                        Refuse(item.Refusal, item.Episode);
                    return false;
                }
                if (!item.HasIdentity) { Refuse("release-identity-incomplete", item.Episode); return false; }
                if (AcquisitionIdentity.Contradicts(series.Identification, item.Episode!))
                {
                    Refuse("release-identification-mismatch", item.Episode);
                    return false;
                }
                // A row without a title cannot be told from the observed release.
                if (imported.Any(row => row.Release.TitleDigest is null && row.Release.Episode == item.Episode &&
                        row.Release.ProperCount == item.ProperCount && NativeStateStore.SameQuality(row.Release.Quality, item.Quality!)))
                {
                    Refuse("imported-title-unknown", item.Episode);
                    return false;
                }
                return true;
            }

            // Observations come in ledger order, so the first one fixes the position.
            foreach (var item in mine.Where(item => item.IsObservation).OrderBy(item => item.LedgerSequence))
                if (Usable(item) && ImportedMatch(item) < 0 && NativeMatch(item) < 0)
                    native.Add((new(false, item.LedgerSequence, null, item.Episode!, item.Quality!, item.ProperCount!.Value,
                        item.TitleDigest, null), item.BaselineRun));

            foreach (var item in mine.Where(item => item.IsHandoff))
            {
                if (!Usable(item)) continue;
                var how = item.Provenance ?? item.Kind;
                if (ImportedMatch(item) is var row and >= 0)
                    imported[row] = (imported[row].Release with { HeldBy = imported[row].Release.HeldBy ?? how }, imported[row].TitleRun);
                else if (NativeMatch(item) is var found and >= 0)
                    native[found] = (native[found].Release with { HeldBy = how }, native[found].BaselineRun);
                // Held, with no verified discovery to say where in the order.
                else Refuse("handoff-without-discovery", item.Episode);
            }

            // Python may have stored these in either order relative to the native ones.
            foreach (var (release, baseline) in native)
            {
                var seen = baseline is not null ? runs.GetValueOrDefault(baseline, 0) : 0;
                if (imported.Any(row => row.Release.Episode == release.Episode && row.TitleRun > seen))
                    Refuse("native-and-imported-order-unknown", release.Episode);
            }

            // ---- what the ledger holds that is open, unprojected or unaccounted ----
            var stored = events.Where(item => item.LedgerId == ledger.ReleaseLedgerId).ToDictionary(item => item.Id);
            foreach (var intent in evidence.Intents.Where(intent => intent.Kind == "task" &&
                         Mine(null, intent.ConfiguredSeries, intent.CanonicalSeries)))
            {
                if (intent.State == IntentOutcome.ReservedState && (inputs.Execution is null || intent.ExecutionId != inputs.Execution))
                    Refuse("intent-open", intent.Episode);
                if (intent.State == IntentOutcome.UncertainState) Refuse("submission-uncertain", intent.Episode);
                if (ReleaseEvents.Outcome(intent) is not { } fact) continue;
                if (!stored.TryGetValue(NativeStateStore.ReleaseEventId(ledger.ReleaseLedgerId, fact), out var projected))
                {
                    if (fact.Kind is "handed-off" or "reconciled") Refuse("handoff-not-projected", intent.Episode);
                }
                else if (projected.Episode != intent.Episode || projected.Quality != intent.Quality ||
                         projected.ProperCount != intent.ProperCount || projected.TitleDigest != intent.TitleDigest)
                    Refuse("intent-event-conflict", intent.Episode);
            }
            // An event that says something the ledger no longer does.
            foreach (var item in mine.Where(item => !item.IsObservation))
                if (!evidence.Intents.Any(intent => intent.ExecutionId == item.ExecutionId && intent.EntryId == item.EntryId &&
                        (item.IsHandoff ? intent.State == IntentOutcome.HandedOffState
                            : intent.State == IntentOutcome.NotSubmittedState && item.Kind == "not-submitted"
                              // The record of the uncertainty an operator later concluded on stays.
                              || item.Kind == "uncertain" && (intent.State != IntentOutcome.NotSubmittedState || intent.Recovered is not null)
                              // So does a conclusion that was later superseded: only a recovery
                              // concludes not-submitted about an intent that reads handed off now.
                              || item.Kind == "not-submitted" && intent.Recovered == "happened")))
                    Refuse("intent-event-conflict", item.Episode);
            foreach (var intent in evidence.ReceiptConflicts.Where(intent => intent.Kind == "task" &&
                         Mine(null, intent.ConfiguredSeries, intent.CanonicalSeries)))
                Refuse("intent-receipt-conflict", intent.Episode);
            foreach (var item in pending.Where(item => Mine(null, item.Release.ConfiguredSeries, item.Release.CanonicalSeries)))
                Refuse("discovery-not-projected", item.Release.Episode);

            foreach (var item in inputs.Contradictions.Where(c => Mine(null, c.ConfiguredSeries, c.CanonicalSeries)))
                Refuse("recovery-contradiction", item.Episode);

            // These cannot be told to concern some series and not others.
            foreach (var intent in evidence.Intents.Where(intent => intent.Kind == "manual" && intent.State != IntentOutcome.NotSubmittedState))
            {
                // Native execution only: attributed by its own established identity (S1B).
                if (inputs.Execution is not null && !resolved.ContainsKey(ConflictKeys.Manual(intent.ExecutionId, intent.EntryId)))
                {
                    if (inputs.ManualMovies.Contains(intent.ExecutionId + ":" + intent.EntryId)) continue;
                    if (intent.Episode is not null && (intent.ConfiguredSeries ?? intent.CanonicalSeries) is not null)
                    {
                        // The episode is protected by the caller; another series is not concerned.
                        Mine(null, intent.ConfiguredSeries, intent.CanonicalSeries);
                        continue;
                    }
                    if (inputs.ActivationBoundary is { } boundary && intent.Sequence > boundary) continue;
                }
                if (!resolved.TryGetValue(ConflictKeys.Manual(intent.ExecutionId, intent.EntryId), out var decision))
                    Refuse("manual-submission-unattributed");
                // Attributed: it concerns that series alone, and still has no position in it.
                else if (decision.Series == seriesId) Refuse("manual-submission-attributed");
            }
            if (inputs.Unintended.Any(key => !resolved.ContainsKey(key))) Refuse("submission-without-intent");
            if (inputs.Unobserved.Any(key => !resolved.ContainsKey(key))) Refuse("execution-without-discovery-record");

            if (refusals.Count > 0) return new([], refusals);
            releases.AddRange(imported.Select(row => row.Release).OrderBy(row => row.Position));
            releases.AddRange(native.Select(row => row.Release).OrderBy(row => row.Position));
            return new(releases, refusals);
        }
    }
}
