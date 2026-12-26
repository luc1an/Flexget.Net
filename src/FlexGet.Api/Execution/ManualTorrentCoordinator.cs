using System.Text.Json;
using Microsoft.Data.Sqlite;
using FlexGet.Api.State;

namespace FlexGet.Api.Execution
{
    public sealed class ManualTorrentCoordinator(IConfiguration configuration, ITorrentAcquirer acquirer, TorrentClassifier classifier, IExecutionHistoryStore history, TransmissionSubmissionService submissions, ExecutionGate gate, TimeProvider timeProvider, NativeStateStore state, ReleaseEvents? releaseEvents = null, Operations.OperationalRecorder? operations = null)
    {
        private readonly Dictionary<string, PrivateManualPlan> plans = [];
        private readonly object planGate = new();
        private string Fingerprint(TransmissionSettings settings, ManualDestination[] destinations) => history.Identity(JsonSerializer.Serialize(new { endpoint = settings.Endpoint.AbsoluteUri, settings.Username, settings.Password, settings.TimeoutSeconds, destinations }));
        private void RemoveExpiredPlans()
        {
            foreach (var id in plans.Where(p => p.Value.Public.ExpiresAt <= timeProvider.GetUtcNow()).Select(p => p.Key).ToArray())
                plans.Remove(id);
        }

        /// <param name="expected">The verified sequence release the address was simulated as; the payload has to be it.</param>
        public ManualTorrentPlan Inspect(string owner, string url, CancellationToken cancellation, ReleaseIdentity? expected = null)
        {
            if (url.Length is 0 or > 8192 || url.Any(char.IsControl) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "magnet"))
                throw new ExecutionProblem("manual-url-invalid", 400);
            // A magnet link is read here; anything else is fetched, and nothing is fetched for
            // an addition that is already refused.
            return InspectCore(owner, () => acquirer.AcquireManual(url, cancellation), cancellation, fetches: uri.Scheme != "magnet", expected);
        }

        public const int MaximumUploadBytes = 1048576;
        public ManualTorrentPlan InspectFile(string owner, byte[] metainfo, CancellationToken cancellation)
        {
            if (metainfo.Length > MaximumUploadBytes) throw new ExecutionProblem("manual-file-size-limit", 413);
            if (metainfo.Length == 0) throw new ExecutionProblem("manual-file-empty", 400);
            return InspectCore(owner, () => TorrentMetainfo.Parse(metainfo), cancellation);
        }

        /// <summary>
        /// Why no manual addition can be submitted now: the stores are not paired, or per-series
        /// authority an earlier build left is outstanding (S2A). Shown at inspection; the
        /// submission and the ledger refuse by themselves.
        /// </summary>
        private string? Restriction()
        {
            if ((history as ExecutionHistoryStore)?.Safety?.Refusal() is { } refused) return refused;
            return null;
        }

        private ManualTorrentPlan InspectCore(string owner, Func<ITorrentPayload> acquire, CancellationToken cancellation, bool fetches = false, ReleaseIdentity? expected = null)
        {
            if (!gate.Semaphore.Wait(0))
            {
                Observability.OperationalTelemetry.GateBusy.Add(1, Observability.OperationalTelemetry.Tag("flexget.component", "content"));
                throw new ExecutionProblem("execution-busy", 409);
            }
            try
            {
                using var ownership = history.AcquireExecutionLease();
                cancellation.ThrowIfCancellationRequested();
                lock (planGate)
                {
                    RemoveExpiredPlans();
                    if (plans.Count >= 10)
                        throw new ExecutionProblem("manual-plan-capacity", 409);
                }

                var restriction = Restriction();
                if (fetches) restriction ??= (history as ExecutionHistoryStore)?.InstallationAdmission(owner);
                if (fetches && restriction is not null) throw new ExecutionProblem(restriction, 409);
                var settings = TransmissionSettings.Read(configuration);
                var destinations = ManualDestinations.Read(configuration);
                var payload = acquire();
                var classified = classifier.Classify(payload, cancellation, DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime));
                // Names the classifier cannot read may still be a number of a series this owner has.
                var sequence = classified.Kind == "Unknown" || expected is not null ? Attribute(owner, payload, classified, "SeriesEpisode", cancellation) : null;
                bool verified = sequence is { Sequence: true, Identifier: not null };
                if (expected is not null && (!verified || sequence!.Identifier != expected.Episode || sequence.Series.CanonicalName != expected.CanonicalSeries))
                    throw new ExecutionProblem(AcquisitionIdentity.SequenceUnverified, 409);
                string? kind = verified ? "SeriesEpisode" : classified.Kind == "Unknown" ? null : classified.Kind;
                var plan = CreatePublicPlan(owner, payload, classified, destinations, kind, cancellation);
                plan = plan with { Restriction = restriction ?? plan.Restriction };
                lock (planGate)
                    plans.Add(plan.Id, new(owner, payload, Fingerprint(settings, destinations), plan, false)
                    { Detected = classified, Expected = expected, SequenceOnly = verified });
                return plan;
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }

        private ManualAttribution? Attribute(string owner, ITorrentPayload payload, TorrentClassification detected, string? kind, CancellationToken cancellation) =>
            AcquisitionIdentity.Attribute(state, owner, payload, detected, kind, DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime), cancellation);

        private ManualTorrentPlan CreatePublicPlan(string owner, ITorrentPayload payload, TorrentClassification classification, ManualDestination[] destinations, string? kind,
            CancellationToken cancellation)
        {
            string? restriction = Restriction();
            if (Attribute(owner, payload, classification, kind, cancellation) is { Sequence: true } sequence)
            {
                if (sequence.Identifier is { } number)
                    classification = classification with
                    {
                        Kind = "SeriesEpisode", Title = sequence.Series.CanonicalName, Series = sequence.Series.CanonicalName, SequenceNumber = number,
                        Season = null, Episode = null, Year = null, Confidence = "high", Explanation = "verified-sequence-number"
                    };
                restriction ??= SequenceRefusal(owner, sequence, "", cancellation);
            }
            string? category = kind is null ? null : ManualDestinations.Category(kind);
            string? destination = ManualDestinations.Resolve(destinations.SingleOrDefault(d => d.Category == category)?.Path, kind, classification, timeProvider.GetUtcNow().UtcDateTime.Year);
            return new("exec-" + Guid.NewGuid().ToString("N"), timeProvider.GetUtcNow().AddMinutes(10), classification, kind, category, destination, destinations, kind is null, TransmissionSettings.Enabled(configuration), payload.Metainfo is null ? "magnet" : "metainfo") { Restriction = restriction };
        }

        /// <summary>
        /// Why a manual addition that concerns a sequence series cannot be submitted, or null when
        /// it can. A person may add any number, also one below the begin, but not one nothing
        /// verifies, nor past the history that says whether it is already there: that is read from
        /// native history alone, as a task reads it. A number that is held or manually added stays
        /// refused by its reservation, which nothing here filters.
        /// </summary>
        private string? SequenceRefusal(string owner, ManualAttribution sequence, string executionId, CancellationToken cancellation)
        {
            if (sequence.Identifier is not { } number) return AcquisitionIdentity.SequenceUnverified;
            if (history is not ExecutionHistoryStore ledger || ledger.InstallationAuthority() is not { Authority: ExecutionHistoryStore.NativeAuthority } authority ||
                authority.Owner != owner) return "sequence-manual-requires-native-history";
            try
            {
                var inputs = Simulation.RssSimulations.NativeInputs(state, ledger, owner, authority.Boundary, executionId, cancellation);
                var unified = UnifiedReleaseHistory.Read(state, inputs, owner, sequence.Series.Id, cancellation);
                if (unified.Snapshot(sequence.Series, sequence.Name) is null)
                    return "native-history-" + (unified.Refusals.FirstOrDefault()?.Code ?? "unsupported");
                return unified.Releases.Any(release => release.Held && release.Episode == number) ? "sequence-number-already-acquired" : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or SqliteException or NativeHistoryOverflowException)
            { return "native-history-unavailable"; }
        }

        public ManualTorrentPlan Select(string owner, string id, string kind, CancellationToken cancellation)
        {
            if (!gate.Semaphore.Wait(0))
                throw new ExecutionProblem("execution-busy", 409);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                ManualDestinations.Category(kind);
                lock (planGate)
                {
                    RemoveExpiredPlans();
                    if (!plans.TryGetValue(id, out var previous) || previous.Owner != owner)
                        throw new ExecutionProblem("manual-plan-unavailable", 404);
                    var settings = TransmissionSettings.Read(configuration);
                    var destinations = ManualDestinations.Read(configuration);
                    if (Fingerprint(settings, destinations) != previous.Fingerprint)
                        throw new ExecutionProblem("manual-configuration-changed");
                    // What is verified as a number of a series is not added as something else, which
                    // would pass by everything that protects that number.
                    if (previous.SequenceOnly && kind != "SeriesEpisode")
                        throw new ExecutionProblem("manual-sequence-release-kind-fixed", 409);
                    var updated = CreatePublicPlan(owner, previous.Payload, previous.Detected, destinations, kind, cancellation) with
                    {
                        ExpiresAt = previous.Public.ExpiresAt
                    };
                    plans.Remove(id);
                    plans.Add(updated.Id, previous with { Public = updated, UserSelected = true });
                    return updated;
                }
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }

        public async Task<ExecutionRecord> Confirm(string owner, string id, CancellationToken cancellation)
        {
            if (!TransmissionSettings.Enabled(configuration))
                throw new ExecutionProblem("execution-disabled", 403);
            if (!await gate.Semaphore.WaitAsync(0, cancellation))
                throw new ExecutionProblem("execution-busy", 409);
            try
            {
                using var ownership = history.AcquireExecutionLease();
                if (history.Receipt(owner, id) is { } previous)
                    return previous.Origin == "manual" ? previous : throw new ExecutionProblem("manual-plan-unavailable", 404);
                if (Restriction() is { } restricted) throw new ExecutionProblem(restricted, 409);
                var plan = TakeConfirmedPlan(owner, id);
                var settings = TransmissionSettings.Read(configuration);
                var destinations = ManualDestinations.Read(configuration);
                if (Fingerprint(settings, destinations) != plan.Fingerprint)
                    throw new ExecutionProblem("manual-configuration-changed");
                var (episodeKeys, release, sequence) = ManualEpisodeKeys(owner, plan, settings, cancellation);
                // The history a sequence addition is admitted by stays what it is until the outcome
                // is durable, exactly as for a task.
                using var imports = sequence ? gate.TryHoldImport(owner) ?? throw new ExecutionProblem("series-import-busy", 409) : null;
                void RequireSequence()
                {
                    if (!sequence) return;
                    if (Attribute(owner, plan.Payload, plan.Detected, plan.Public.SelectedKind, cancellation) is not { Sequence: true } now ||
                        now.Identifier != release!.Episode || now.Series.CanonicalName != release.CanonicalSeries)
                        throw new ExecutionProblem(AcquisitionIdentity.SequenceUnverified, 409);
                    if (SequenceRefusal(owner, now, id, cancellation) is { } refused) throw new ExecutionProblem(refused, 409);
                }
                if (sequence) releaseEvents?.Project(owner);
                RequireSequence();
                var record = CreateReceipt(id, plan, settings);
                history.Save(owner, record);
                record.Entries[0] = await Task.Run(() => submissions.Submit(owner, record, 0, plan.Payload, settings with { Directory = plan.Public.Destination }, episodeKeys, () =>
                {
                    EnsureConfigurationUnchanged(plan);
                    RequireSequence();
                }, cancellation, sequence ? RequireSequence : null, release), CancellationToken.None);
                record = record with
                {
                    Status = record.Entries[0].Status == "reconciliation-required" ? "reconciliation-required" : record.Entries[0].Status == "blocked" ? "blocked" : record.Entries[0].Status == "failed" ? "partial" : "completed",
                    FinishedAt = timeProvider.GetUtcNow()
                };
                history.Save(owner, record);
                Remember(owner, record);
                // A manual add names no verified release: it is recorded as unattributed.
                releaseEvents?.Project(owner);
                operations?.Finished(owner, record, new("manual", null, 0, 0, 0, Simulation.FilesystemProvenance.NotApplicable, false));
                return record;
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }

        /// <summary>Remembers a confirmed manual submission in the native state.</summary>
        private void Remember(string owner, ExecutionRecord record)
        {
            try
            {
                foreach (var entry in record.Entries)
                    if (entry.Status is "submitted" or "already-present")
                        state.Remember(owner, record.Id, record.Task, entry);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // The receipt is durable; the next execution replays the missing state.
            }
        }

        private PrivateManualPlan TakeConfirmedPlan(string owner, string id)
        {
            lock (planGate)
            {
                RemoveExpiredPlans();
                if (!plans.TryGetValue(id, out var plan) || plan.Owner != owner)
                    throw new ExecutionProblem("manual-plan-unavailable", 404);
                if (plan.Public.SelectedKind is null)
                    throw new ExecutionProblem("manual-category-required", 400);
                if (plan.Public.Destination is null)
                    throw new ExecutionProblem("manual-destination-not-configured");
                plans.Remove(id);
                return plan;
            }
        }

        private ExecutionRecord CreateReceipt(string id, PrivateManualPlan plan, TransmissionSettings settings)
        {
            var classification = plan.Public.Classification;
            var selectedKind = plan.Public.SelectedKind!;
            bool isSeries = selectedKind is "SeriesEpisode" or "SeriesSeasonPack";
            var metadata = new ManualSubmissionMetadata(
                DetectedKind: classification.Kind,
                SelectedKind: selectedKind,
                Title: classification.Title,
                Series: isSeries ? classification.Series : null,
                Season: isSeries ? classification.Season : null,
                Episode: selectedKind == "SeriesEpisode" ? classification.Episode : null,
                Year: selectedKind == "Movie" ? classification.Year : null,
                Quality: classification.Quality,
                Confidence: classification.Confidence,
                Explanation: classification.Explanation,
                DestinationCategory: plan.Public.DestinationCategory!,
                UserSelected: plan.UserSelected,
                Source: classification.Source)
            { SequenceNumber = selectedKind == "SeriesEpisode" ? classification.SequenceNumber : null };
            var entry = new ExecutionEntry(
                "E1", classification.Title, "accepted", "acquiring",
                "manual-user-confirmed-no-task-filters", plan.Payload.Hash, Attempts: 1,
                Provenance: ["input:manual", "classification:" + classification.Kind,
                    "destination-category:" + plan.Public.DestinationCategory, "task-filters:not-applied"],
                Manual: metadata);
            return new ExecutionRecord(
                id, "Manual add", "src-" + history.Identity(plan.Fingerprint + plan.Payload.Hash)[..16],
                "execute", "running", timeProvider.GetUtcNow(), null, [entry],
                Origin: "manual", ReconciliationTarget: history.Identity(settings.Endpoint.AbsoluteUri));
        }


        /// <summary>
        /// The episode reservation keys of a manual addition (S1, replacing the M4 receipt check
        /// where it can): the same keys a task reserves for an episode, so a task never submits that
        /// episode again while the reservation holds. Only when the identity is established safely:
        /// a series episode classified with high confidence, kept as a series episode, of a series
        /// the native store resolves unambiguously. A key already held is left out, so a deliberate
        /// manual addition is never refused by it. A definitely failed submission releases its
        /// reservation as before; removing the receipt does not.
        /// <para>
        /// A sequence number is not such a deliberate second copy: none of its keys is left out,
        /// so a reservation that holds the number refuses the addition.
        /// </para>
        /// </summary>
        /// <returns>
        /// The keys, and the release identity the intent records (S1B): the series and episode
        /// only, never a quality, proper count or title, which nothing verified. It attributes the
        /// submission to that episode; it is never acquisition history. A submission detected and
        /// kept as a movie is recorded as one (S1C), with no identifier.
        /// </returns>
        private (string[] Keys, ReleaseIdentity? Release, bool Sequence) ManualEpisodeKeys(string owner, PrivateManualPlan plan, TransmissionSettings settings,
            CancellationToken cancellation)
        {
            var c = plan.Public.Classification;
            if (c.Kind == "Movie" && plan.Public.SelectedKind == "Movie") return ([], new() { Classification = "movie" }, false);
            if (Attribute(owner, plan.Payload, plan.Detected, plan.Public.SelectedKind, cancellation) is not { } attributed)
                return ([], null, false);
            var (native, series, episode) = attributed;
            if (attributed.Sequence || c.SequenceNumber is not null)
            {
                // What was confirmed is what was shown.
                if (episode is null || !attributed.Sequence || episode != c.SequenceNumber || native.CanonicalName != c.Series)
                    throw new ExecutionProblem(AcquisitionIdentity.SequenceUnverified, 409);
                return (AcquisitionIdentity.Keys(history.Identity, submissions.Endpoint(settings), sequence: true, episode, native.CanonicalName, series),
                    new(series, native.CanonicalName) { Episode = episode }, true);
            }
            return ([.. AcquisitionIdentity.Keys(history.Identity, submissions.Endpoint(settings), sequence: false, episode!, native.CanonicalName, series)
                .Where(key => !history.HasIdentity(key))], new(series, native.CanonicalName) { Episode = episode }, false);
        }

        private void EnsureConfigurationUnchanged(PrivateManualPlan plan)
        {
            var settings = TransmissionSettings.Read(configuration);
            var destinations = ManualDestinations.Read(configuration);
            if (Fingerprint(settings, destinations) != plan.Fingerprint)
                throw new ExecutionProblem("manual-configuration-changed");
        }
    }
}
