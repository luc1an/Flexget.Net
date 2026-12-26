using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Series;
using FlexGet.Api.State;

namespace FlexGet.Api.Recovery
{
    /// <summary>
    /// One thing that keeps native history from being established.
    /// </summary>
    /// <param name="Revision">The digest of <paramref name="Evidence"/>: a decision binds to it.</param>
    /// <param name="Options">The decisions that may be recorded; none when only a correction elsewhere helps.</param>
    /// <param name="Procedure">What resolves it besides, or instead of, a decision.</param>
    /// <param name="Series">The native series it concerns, or null when it concerns every one.</param>
    internal sealed record Conflict(string Key, string Type, string? Series, string? SeriesName, string? Episode,
        string Revision, object Evidence, string[] Options, string Procedure)
    {
        /// <summary>The decision recorded last, when one was, whether or not it still holds.</summary>
        public RecoveryDisposition? Disposition { get; init; }
        /// <summary>It concerns no series at all, though <see cref="Series"/> is null.</summary>
        public bool OutsideSeries { get; init; }
        /// <summary>What superseding the recorded conclusion would meet.</summary>
        public Restoration? Restoration { get; init; }
        /// <summary>A decision holds for exactly this evidence.</summary>
        public bool Resolved { get; init; }
        /// <summary>A decision was made about other evidence than there is now.</summary>
        public bool Stale => Disposition is not null && !Resolved && Disposition.Disposition != ConflictInventory.Revoke;
    }

    internal sealed record Inventory(IReadOnlyList<Conflict> Conflicts, IReadOnlyList<RecoveryDisposition> Dispositions,
        IReadOnlyDictionary<string, ResolvedConflict> Resolved, bool Truncated);

    /// <summary>
    /// What is in conflict, read from the ledger and the native store. It writes nothing and
    /// contacts nothing.
    /// </summary>
    internal static class ConflictInventory
    {
        internal const string Revoke = "revoke";
        internal const int MaximumConflicts = 2000;
        private const int MaximumSeries = 4096;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        internal static readonly string[] GenerationRefusals = ["source-generation-contradicted", "source-adoption-unverified",
            "source-continuity-conflicted", "source-continuity-unestablished", "release-title-unknown", "retained-occurrence-not-in-source"];

        internal static string Revision(string key, object evidence) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key + "\n" + JsonSerializer.Serialize(evidence, Json))));

        private static object ManualEvidence(StoredSubmissionIntent intent, ExecutionEntry? entry) => new
        {
            intent.ExecutionId, intent.EntryId, intent.State, torrentHash = intent.Hash, endpointIdentity = intent.Endpoint,
            title = entry?.Title, classifiedName = entry?.Manual is null ? null : entry.Manual
        };
        private static object ReservationEvidence((string ExecutionId, string EntryId, string Hash, string Endpoint, int Identities) item, ExecutionEntry? entry) => new
        {
            executionId = item.ExecutionId, entryId = item.EntryId, torrentHash = item.Hash, endpointIdentity = item.Endpoint,
            reservations = item.Identities, title = entry?.Title, status = entry?.Status
        };
        private static object ExecutionEvidence(ExecutionRecord execution) => new
        {
            executionId = execution.Id, execution.Task, entries = execution.Entries.Length,
            sent = execution.Entries.Count(e => e.Status is "submitted" or "already-present" or "reconciliation-required")
        };
        private static object DiscoveryEvidence(string code, IEnumerable<NativeReleaseEvent> group) => new
        {
            code, sightings = group.Count(), lastSequence = group.Max(e => e.LedgerSequence),
            episodes = group.Select(e => e.Episode).Where(e => e is not null).Distinct().Order(StringComparer.Ordinal).Take(50)
        };
        private static object ForeignEvidence(string ledgerId, IEnumerable<NativeReleaseEvent> group) => new
        {
            ledgerId, events = group.Count(), lastSequence = group.Max(e => e.LedgerSequence),
            handoffsOrUncertain = group.Count(e => !e.IsObservation && e.Kind != "not-submitted")
        };

        /// <summary>Validate only decisions consumed by native evaluation, using the inventory's exact evidence identities.</summary>
        internal static IReadOnlyDictionary<string, ResolvedConflict> ApplicableDecisions(IRecoveryLedger ledger, IExecutionHistoryStore history,
            string owner, IReadOnlyList<StoredSubmissionIntent> intents, IReadOnlyList<NativeReleaseEvent> events, CancellationToken cancellation)
        {
            var latest = ledger.Dispositions(owner).GroupBy(d => d.Key, StringComparer.Ordinal)
                .Select(g => g.Last()).Where(d => d.Disposition != Revoke).ToDictionary(d => d.Key, StringComparer.Ordinal);
            var resolved = new Dictionary<string, ResolvedConflict>(StringComparer.Ordinal);
            if (latest.Count == 0) return resolved;
            void Match(string key, object evidence)
            {
                cancellation.ThrowIfCancellationRequested();
                if (latest.TryGetValue(key, out var decision) && decision.Revision == Revision(key, evidence))
                    resolved[key] = new(decision.Disposition, decision.Disposition == "attributed" ? Subject(decision, "series") : null);
            }
            var boundary = (history as ExecutionHistoryStore)?.InstallationAuthority() is { Authority: ExecutionHistoryStore.NativeAuthority } native ? native.Boundary : null;
            foreach (var intent in intents.Where(i => latest.ContainsKey(ConflictKeys.Manual(i.ExecutionId, i.EntryId))))
            {
                cancellation.ThrowIfCancellationRequested();
                if (intent.Kind != "manual" || intent.State == IntentOutcome.NotSubmittedState ||
                    boundary is { } last && (intent.Episode is not null || intent.Classification == "movie" || intent.Sequence > last)) continue;
                Match(ConflictKeys.Manual(intent.ExecutionId, intent.EntryId), ManualEvidence(intent,
                    history.Get(owner, intent.ExecutionId)?.Entries.FirstOrDefault(e => e.Id == intent.EntryId)));
            }
            if (latest.Keys.Any(k => k.StartsWith("reservation:", StringComparison.Ordinal)))
                foreach (var item in ledger.UnintendedSubmissions(owner).Where(i => latest.ContainsKey(ConflictKeys.Reservation(i.ExecutionId, i.EntryId))))
                    Match(ConflictKeys.Reservation(item.ExecutionId, item.EntryId), ReservationEvidence(item,
                        history.Get(owner, item.ExecutionId)?.Entries.FirstOrDefault(e => e.Id == item.EntryId)));
            if (latest.Keys.Any(k => k.StartsWith("execution:", StringComparison.Ordinal)))
                foreach (var execution in ledger.UnobservedExecutions(owner).Where(e => latest.ContainsKey(ConflictKeys.Execution(e.Id))))
                    Match(ConflictKeys.Execution(execution.Id), ExecutionEvidence(execution));
            foreach (var group in events.Where(e => e.LedgerId == ledger.ReleaseLedgerId && e.IsObservation && e.Refusal is not null &&
                         (e.CanonicalSeries ?? e.ConfiguredSeries) is not null && latest.ContainsKey(ConflictKeys.Discovery(e.ConfiguredSeries, e.CanonicalSeries, e.Refusal)))
                         .GroupBy(e => (Key: ConflictKeys.Discovery(e.ConfiguredSeries, e.CanonicalSeries, e.Refusal!), e.Refusal)))
                Match(group.Key.Key, DiscoveryEvidence(group.Key.Refusal!, group));
            foreach (var group in events.Where(e => e.LedgerId != ledger.ReleaseLedgerId && latest.ContainsKey(ConflictKeys.Foreign(e.LedgerId)))
                         .GroupBy(e => e.LedgerId, StringComparer.Ordinal))
                Match(ConflictKeys.Foreign(group.Key), ForeignEvidence(group.Key, group));
            return resolved;
        }

        /// <param name="sourceFingerprint">The digest of the active source file, or null when it cannot be read.</param>
        /// <param name="source">The active copy, read only when a generation has to be shown.</param>
        internal static Inventory Read(NativeStateStore state, IRecoveryLedger ledger, IExecutionHistoryStore history,
            string owner, string? sourceFingerprint, Func<LegacyExtraction?> source, CancellationToken cancellation, Configuration.ImportedSources.Lease? sourceLease = null)
        {
            HistoricalWork.Add(HistoricalWorkKind.ConflictInventory);
            var dispositions = ledger.Dispositions(owner);
            var boundary = (history as ExecutionHistoryStore)?.InstallationAuthority() is { Authority: ExecutionHistoryStore.NativeAuthority } native
                ? native.Boundary : null;
            var latest =dispositions.GroupBy(d => d.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
            var conflicts = new List<Conflict>();
            var resolved = new Dictionary<string, ResolvedConflict>(StringComparer.Ordinal);
            var series = state.ListSeries(owner, cancellation).Take(MaximumSeries).ToArray();
            var byName = series.GroupBy(s => s.NormalizedName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            NativeSeriesRecord? Named(string? configured, string? canonical) =>
                byName.GetValueOrDefault(SeriesReader.NormalizeName(canonical ?? configured ?? ""));

            void Add(string key, string type, NativeSeriesRecord? concerns, string? name, string? episode, object evidence,
                string[] options, string procedure, bool? decided = null)
            {
                var revision = Revision(key, evidence);
                var last = latest.GetValueOrDefault(key);
                var holds = decided ?? (last is not null && last.Disposition != Revoke && last.Revision == revision);
                if (holds && last is not null)
                    resolved[key] = new(last.Disposition, last.Disposition == "attributed" ? Subject(last, "series") : null);
                conflicts.Add(new(key, type, concerns?.Id, concerns?.CanonicalName ?? name, episode, revision, evidence,
                    // A decision that holds can be withdrawn, unless it made a change.
                    holds && decided is null ? [.. options, Revoke] : options, procedure)
                { Disposition = last, Resolved = holds });
            }

            var intents = ledger.SubmissionIntents(owner);
            var receipts = new Dictionary<string, ExecutionRecord?>(StringComparer.Ordinal);
            ExecutionEntry? Receipt(string execution, string entry)
            {
                if (!receipts.TryGetValue(execution, out var record)) receipts[execution] = record = history.Get(owner, execution);
                return record?.Entries.FirstOrDefault(e => e.Id == entry);
            }

            foreach (var intent in intents)
            {
                cancellation.ThrowIfCancellationRequested();
                var concerns = Named(intent.ConfiguredSeries, intent.CanonicalSeries);
                var name = intent.CanonicalSeries ?? intent.ConfiguredSeries;
                var entry = intent.State == IntentOutcome.UncertainState || intent.Recovered is not null || intent.Kind == "manual"
                    ? Receipt(intent.ExecutionId, intent.EntryId) : null;
                if (intent.State == IntentOutcome.UncertainState || intent.Recovered is not null)
                {
                    var held = ledger.Held(intent.ExecutionId, intent.EntryId);
                    // Others holding the same episode: what releasing this one would leave.
                    var others = intents.Where(o => o.Sequence != intent.Sequence && o.Episode == intent.Episode &&
                            o.Episode is not null && (o.CanonicalSeries ?? o.ConfiguredSeries) == name && o.Endpoint == intent.Endpoint)
                        .Select(o => new { o.ExecutionId, o.EntryId, o.State, o.Quality, o.ProperCount }).Take(50).ToArray();
                    var restoration = intent.Recovered == "not-happened" &&
                        latest.GetValueOrDefault(ConflictKeys.Uncertain(intent.ExecutionId, intent.EntryId)) is { } released
                        ? ledger.AssessRestoration(owner, intent.ExecutionId, intent.EntryId, released.Id) : null;
                    Add(ConflictKeys.Uncertain(intent.ExecutionId, intent.EntryId), "uncertain-submission", concerns, name, intent.Episode, new
                    {
                        intent.ExecutionId, intent.EntryId, intent.Kind, intent.ConfiguredSeries, intent.CanonicalSeries, intent.Episode,
                        intent.Quality, intent.ProperCount, intent.TitleDigest, endpointIdentity = intent.Endpoint, torrentHash = intent.Hash,
                        recordedState = IntentOutcome.UncertainState, recovered = intent.Recovered,
                        receipt = entry is null ? null : new { entry.Title, entry.Status, entry.Reason },
                        held, others, restoration
                    }, intent.Recovered switch { null => ["happened", "not-happened"], "not-happened" => ["happened"], _ => [] },
                        "reconcile-first-when-the-torrent-may-still-be-in-transmission",
                        // The ledger itself says whether a conclusion was recorded.
                        decided: intent.Recovered is not null);
                    if (restoration is not null) conflicts[^1] = conflicts[^1] with { Restoration = restoration };
                }
                else if (intent.State == IntentOutcome.ReservedState)
                    Add($"intent-open:{intent.ExecutionId}:{intent.EntryId}", "open-submission", concerns, name, intent.Episode,
                        new { intent.ExecutionId, intent.EntryId, intent.State }, [], "restart-recovery-records-it-as-uncertain");
                // S1D: under native authority a manual addition whose episode or movie was established,
                // or an ordinary one made since activation, needs no decision; only an unknown earlier one does.
                if (intent.Kind == "manual" && intent.State != IntentOutcome.NotSubmittedState &&
                    !(boundary is { } last && (intent.Episode is not null || intent.Classification == "movie" || intent.Sequence > last)))
                    Add(ConflictKeys.Manual(intent.ExecutionId, intent.EntryId), "manual-submission", null, null, null, ManualEvidence(intent, entry), ["unrelated", "attributed"], "attestation-only");
            }

            foreach (var item in ledger.Contradictions(owner))
            {
                var concerns = Named(item.ConfiguredSeries, item.CanonicalSeries);
                var name = item.CanonicalSeries ?? item.ConfiguredSeries;
                // No decision: the order of the remote submissions was never recorded.
                Add($"contradiction:{item.ExecutionId}:{item.EntryId}", "recovery-contradiction", concerns, name, item.Episode, new
                {
                    item.ExecutionId, item.EntryId, item.DispositionId, item.Quality, item.ProperCount,
                    intervening = item.Intervening, item.HeldByOtherOwners
                }, [], "no-safe-recovery-the-order-of-these-submissions-is-unknown");
                if (name is null) conflicts[^1] = conflicts[^1] with { OutsideSeries = true };
            }

            foreach (var item in ledger.UnintendedSubmissions(owner))
                Add(ConflictKeys.Reservation(item.ExecutionId, item.EntryId), "unidentified-submission", null, null, null, ReservationEvidence(item, Receipt(item.ExecutionId, item.EntryId)), ["reviewed"], "the-reservation-stays");

            foreach (var execution in ledger.UnobservedExecutions(owner))
                Add(ConflictKeys.Execution(execution.Id), "unobserved-execution", null, null, null, ExecutionEvidence(execution), ["reviewed"], "no-position-can-be-recovered");

            var events = state.ReleaseEvents(owner, cancellation);
            foreach (var group in events.Where(e => e.LedgerId == ledger.ReleaseLedgerId && e.IsObservation && e.Refusal is not null &&
                         (e.CanonicalSeries ?? e.ConfiguredSeries) is not null)
                         .GroupBy(e => (Key: ConflictKeys.Discovery(e.ConfiguredSeries, e.CanonicalSeries, e.Refusal!), e.Refusal)))
            {
                var first = group.First();
                Add(group.Key.Key, "unverified-discovery", Named(first.ConfiguredSeries, first.CanonicalSeries),
                    first.CanonicalSeries ?? first.ConfiguredSeries, null, DiscoveryEvidence(group.Key.Refusal!, group), ["reviewed"], "no-position-is-established");
            }
            foreach (var group in events.Where(e => e.LedgerId != ledger.ReleaseLedgerId).GroupBy(e => e.LedgerId, StringComparer.Ordinal))
            {
                var holds = group.Count(e => !e.IsObservation && e.Kind != "not-submitted");
                Add(ConflictKeys.Foreign(group.Key), "foreign-ledger-events", null, null, null, ForeignEvidence(group.Key, group), holds == 0 ? ["acknowledged"] : [], holds == 0 ? "or-restore-that-ledger" : "restore-that-ledger");
            }

            var generation = state.SourceGeneration(owner, cancellation);
            if (generation is not null)
            {
                var affected = series.Select(s => (Series: s, Refusal: state.SourceEvidence(owner, s.Id, cancellation).Refusal,
                        s.HistoryState))
                    .Where(s => s.HistoryState == NativeHistoryState.Conflicted || s.Refusal is not null && GenerationRefusals.Contains(s.Refusal))
                    .Select(s => new { id = s.Series.Id, name = s.Series.CanonicalName, refusal = s.Refusal, history = s.HistoryState.ToString().ToLowerInvariant() })
                    .OrderBy(s => s.id, StringComparer.Ordinal).ToArray();
                if (generation.Contradiction is not null || generation.Basis == "adopted-changed-source" || affected.Length > 0)
                {
                    // The whole library of the owner: what the decision reaches, not only what
                    // raised it. A change of any of it makes the review stale.
                    var scope = state.PreviewRetirement(owner, cancellation);
                    Add(ConflictKeys.Generation(generation.Id), "source-generation", null, null, null, new
                    {
                        generationId = generation.Id, generation.Basis, generation.Contradiction, currentSource = sourceFingerprint,
                        affectedSeries = affected.Length, series = affected.Take(200),
                        differences = GenerationDifferences.Read(state, owner, source(), cancellation),
                        scope = new
                        {
                            ownerSeries = scope.Series, scope.SeriesBecomingPending, tables = scope.Tables, scope.Digest,
                            currentFingerprints = scope.SourceFingerprints, proposedFingerprint = sourceFingerprint,
                            reimportRequired = true, reversible = false
                        }
                    }, sourceFingerprint is null ? [] : ["accept-new-generation"], "or-restore-the-source-and-import");
                }
            }
            // The two stores have to tell the same story: a restore of one of them breaks it.
            var retirements = state.Retirements(owner);
            foreach (var decision in dispositions.Where(d => d.Type == "source-generation" && d.Applied && d.Disposition == "accept-new-generation"))
            {
                var retired = decision.Key[(decision.Key.IndexOf(':') + 1)..];
                if (!retirements.Any(r => r.GenerationId == retired))
                    Add($"stores-retirement-missing:{retired}", "state-older-than-ledger", null, null, null,
                        new { generationId = retired, dispositionId = decision.Id }, [], "restore-the-paired-databases-and-keep-execution-disabled");
            }
            foreach (var (retired, decision) in retirements)
                if (!dispositions.Any(d => d.Id == decision))
                    Add($"stores-decision-missing:{retired}", "ledger-older-than-state", null, null, null,
                        new { generationId = retired, dispositionId = decision }, [], "restore-the-paired-databases-and-keep-execution-disabled");

            foreach (var run in state.ImportRuns(owner, cancellation).OrderByDescending(r => r.Started).Take(1))
            {
                if (run.Status != "completed")
                    Add($"import-incomplete:{run.Id}", "partial-import", null, null, null, new { run.Id, run.Status }, [], "run-the-import-again");
                foreach (var item in state.ImportConflicts(owner, run.Id, cancellation).Where(c => !c.Resolved))
                    Add($"import-conflict:{item.Id}", "import-conflict", series.FirstOrDefault(s => s.Id == item.SeriesId), null, null,
                        new { item.Kind, item.Detail, runId = run.Id }, [], "correct-the-source-and-import");
            }

            // What only the unified order shows, per series.
            var inputs = UnifiedInputs.Load(state, ledger, owner, resolved, cancellation) with { SourceLease = sourceLease };
            foreach (var one in series)
            {
                cancellation.ThrowIfCancellationRequested();
                if (conflicts.Count >= MaximumConflicts) break;
                foreach (var refusal in UnifiedReleaseHistory.Read(state, inputs, owner, one.Id, cancellation).Refusals)
                {
                    if (!Informational.TryGetValue(refusal.Code, out var procedure)) continue;
                    Add($"{refusal.Code}:{one.Id}:{refusal.Episode}", refusal.Code, one, null, refusal.Episode,
                        new { refusal.Code, refusal.Episode }, [], procedure);
                }
            }
            return new([.. conflicts.Take(MaximumConflicts)], dispositions, resolved, conflicts.Count > MaximumConflicts);
        }

        /// <summary>Unified refusals that no decision can lift, and what does.</summary>
        private static readonly Dictionary<string, string> Informational = new(StringComparer.Ordinal)
        {
            ["imported-history-unavailable"] = "import",
            ["season-pack-unsupported"] = "unsupported",
            ["series-identity-ambiguous"] = "correct-the-source-or-aliases-and-import",
            ["imported-title-unknown"] = "import-a-copy-with-the-title-or-accept-a-new-generation",
            ["handoff-without-discovery"] = "record-it-in-python-and-import",
            ["native-and-imported-order-unknown"] = "no-safe-recovery-the-order-was-never-recorded",
            ["intent-event-conflict"] = "no-safe-recovery-restore-a-consistent-backup",
            ["intent-receipt-conflict"] = "no-safe-recovery-restore-a-consistent-backup",
            ["discovery-not-projected"] = "replay-the-projection",
            ["handoff-not-projected"] = "replay-the-projection",
            ["manual-submission-attributed"] = "record-it-in-python-and-import-then-withdraw-the-attribution"
        };

        internal static string? Subject(RecoveryDisposition disposition, string name)
        {
            using var document = JsonDocument.Parse(disposition.Subject);
            return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
    }
}
