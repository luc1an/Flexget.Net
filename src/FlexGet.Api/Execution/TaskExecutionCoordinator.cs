using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Configuration;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.ConfigurationPreview;
using FlexGet.DecisionPreview;
using FlexGet.Notifications;
using FlexGet.Rss;
using FlexGet.TemplateCompiler;
using Microsoft.Data.Sqlite;
using FlexGet.Scheduling;

namespace FlexGet.Api.Execution
{
    public interface ITaskExecutionCoordinator
    {
        ExecutionRecord Plan(string owner, string task, string? orderingMode, CancellationToken cancellation);
        Task<ExecutionRecord> Execute(string owner, string planId, CancellationToken cancellation);
        Task<ScheduleOccurrence> ExecuteScheduled(ScheduledExecutionOwner owner, ScheduleClaimResult claim, CancellationToken cancellation);
    }

    internal sealed record PrivateExecutionPlan(string Owner, DateTimeOffset Expires, ExecutionCapture Capture, TransmissionSettings Settings, ExecutionRecord Public)
    {
        public override string ToString() => "PrivateExecutionPlan";
    }

    public sealed partial class TaskExecutionCoordinator(RssSimulations simulations, ImportedSources sources, IConfiguration configuration, ITorrentAcquirer acquirer, IExecutionHistoryStore history, TransmissionSubmissionService submissions, ExecutionGate gate, NativeStateStore state, NotificationService notifications, ILogger<TaskExecutionCoordinator> logger, IScheduledExecutionAuthorization? scheduledAuthorization = null, Trackers.PrivateTrackerStore? scheduledTrackers = null, ReleaseEvents? releaseEvents = null, Operations.OperationalRecorder? operations = null, TimeProvider? clock = null) : ITaskExecutionCoordinator
    {
        /// <summary>The time a decision is made at. The release metadata that depends on it is taken from there.</summary>
        private DateTimeOffset Now => clock?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        private readonly SemaphoreSlim running = gate.Semaphore;
        private readonly object planGate = new();
        private readonly Dictionary<string, PrivateExecutionPlan> plans = [];
        /// <summary>
        /// An eligible entry the installation would not admit for this owner is withheld at
        /// planning (S2A): suspended, another account's native authority, or outstanding
        /// per-series authority of an earlier build. The submission checks again.
        /// </summary>
        private (string Status, string Reason) Guarded(string owner, string status, string reason) =>
            status == "eligible" && (history as ExecutionHistoryStore)?.InstallationAdmission(owner) is { } withheld
                ? ("blocked", withheld) : (status, reason);

        /// <summary>
        /// Marks the releases a confirmation also authorizes. They are those set aside only
        /// because another release of their episode was selected: a later release, or a lower
        /// proper than the selected one. A fallback round turns to no other release.
        /// </summary>
        private static ContentFallbackNotice? DiscloseFallback(ExecutionCapture capture, ExecutionEntry[] entries)
        {
            if (!capture.Configuration.Mapping.ContainsKey("content_filter")) return null;
            (string, string)? Episode(string id)
            {
                var episode = Identifier(capture, Evidence(capture.Report.Entries, id));
                var series = capture.CanonicalSeries.GetValueOrDefault(id);
                return series is null || episode is null ? null : ((series.CanonicalName ?? series.Name).ToLowerInvariant(), episode);
            }
            var selected = new Dictionary<(string, string), string>();
            foreach (var entry in entries.Where(entry => entry.Status == "eligible").OrderBy(entry => SourcePosition(entry.Id)))
                if (Episode(entry.Id) is { } key) selected.TryAdd(key, entry.Id);
            for (int i = 0; i < entries.Length; i++)
                if (entries[i] is { Status: "filtered-out", Reason: "SeriesLowerCandidate" or "EpisodeNuked" } &&
                    Episode(entries[i].Id) is { } key && selected.TryGetValue(key, out var first))
                    entries[i] = entries[i] with { Fallback = "candidate", FallbackFor = first };
            return new(MaxContentRounds);
        }

        /// <summary>
        /// The identifier the series release of an entry is reserved by. The report reads a title
        /// as an episode whatever its series is, so a sequence number is only ever taken from the
        /// release the decision was made about.
        /// </summary>
        private static string? Identifier(ExecutionCapture capture, SimulationEntry entry) =>
            entry.SeriesIdentification == "sequence" ? capture.Releases.GetValueOrDefault(entry.Id)?.Episode : entry.Episode;

        /// <summary>
        /// Why a release of a sequence series cannot be acquired, or null when it can or is none.
        /// Its number has to be the one that was decided about, of the series the library verifies.
        /// Where no release was ever downloaded, a begin alone authorizes only as verified native
        /// history: a Python library can still be changed by the Python that owns it.
        /// </summary>
        internal static string? SequenceRefusal(ExecutionCapture capture, SimulationEntry entry)
        {
            if (entry.SeriesIdentification != "sequence") return null;
            if (capture.Releases.GetValueOrDefault(entry.Id) is not { CanonicalSeries: not null, Episode: { } number } ||
                !AcquisitionIdentity.IsSequence(number) || capture.SequenceEvidence.GetValueOrDefault(entry.Id) is not { } evidence)
                return AcquisitionIdentity.SequenceUnverified;
            return evidence.BeginOnly ? AcquisitionIdentity.BeginOnlyUnverified : null;
        }

        /// <summary>
        /// Whether an entry is still the release that was planned, of the series as it was then:
        /// the same numbering, number and names, and the same imported evidence and begin.
        /// Episodes are bound by the decision itself, as they always were.
        /// </summary>
        private static bool SameSequence(ExecutionCapture planned, ExecutionCapture now, string id)
        {
            bool Sequence(ExecutionCapture capture) => Evidence(capture.Report.Entries, id).SeriesIdentification == "sequence";
            if (Sequence(planned) != Sequence(now)) return false;
            return !Sequence(now) || planned.Releases.GetValueOrDefault(id) == now.Releases.GetValueOrDefault(id) &&
                planned.SequenceEvidence.GetValueOrDefault(id) == now.SequenceEvidence.GetValueOrDefault(id);
        }

        internal static string[] EpisodeKeys(IExecutionHistoryStore history, ExecutionCapture capture, SimulationEntry entry, string endpoint)
        {
            var series = capture.CanonicalSeries.GetValueOrDefault(entry.Id);
            var raw = Raw(capture.RawEntries, entry.Id);
            var keys = new List<string>();
            var identifier = Identifier(capture, entry);
            if (entry.SeriesIdentification == "sequence")
            {
                // Never by address or metadata instead: that would protect no number.
                if (series?.CanonicalName is null || identifier is null)
                    throw new ExecutionProblem(AcquisitionIdentity.SequenceUnverified, 409, definitelyNotSubmitted: true);
                return AcquisitionIdentity.Keys(history.Identity, endpoint, sequence: true, identifier, series.CanonicalName, series.Name);
            }
            if (series is not null && identifier is not null)
                // Keep the configured-spelling key so old receipts still apply.
                keys.AddRange(AcquisitionIdentity.Keys(history.Identity, endpoint, sequence: false, identifier,
                    series.CanonicalName ?? series.Name, series.Name));
            else if (capture.Configuration.Mapping.ContainsKey("seen_movies") || capture.Configuration.Mapping.ContainsKey("crossmatch"))
            {
                // Independent duplicate-protection assertions, not inferred aliases. Keep the old
                // provider-specific key format; Reserve acquires every key and the hash atomically.
                foreach (var field in MovieMetadata.Fields)
                    if (raw.Fields.TryGetValue(field, out var value) && value.Text is { } id && MovieMetadata.ValidId(field, id))
                        keys.Add(history.Identity(endpoint + ":movie:" + field + ":" + id));
            }
            if (keys.Count == 0) keys.Add(history.Identity(endpoint + ":entry:" + raw.Url));
            return keys.Distinct(StringComparer.Ordinal).ToArray();
        }

        /// <summary>What lets a higher proper stand beside an earlier reservation of its episode.</summary>
        internal static ProperClaim? ProperFor(ExecutionCapture capture, SimulationEntry entry, string[] episodeKeys) =>
            Identifier(capture, entry) is null || !capture.CanonicalSeries.ContainsKey(entry.Id) ? null
                : new(episodeKeys, capture.ProperEntries.Contains(entry.Id))
                { Downloaded = capture.Downloaded.GetValueOrDefault(entry.Id) ?? [] };

        private ExecutionCapture CaptureDecisionEvidence(string owner, SimulationInput input, CancellationToken cancellation, IReadOnlyDictionary<string, string[]>? files = null, bool deferContent = false, ImportedSources.Lease? sourceLease = null, bool refreshWatchlists = false, string? executionId = null)
        {
            using var slot = simulations.TryRun() ?? throw new ExecutionProblem("simulation-or-execution-busy", 409);
            ExecutionCapture? capture = null;
            simulations.RunForExecution(owner, input, cancellation, value => capture = value, files, deferContent, sourceLease, refreshWatchlists, executionId);
            return capture ?? throw new ExecutionProblem("execution-evidence-unavailable");
        }

        /// <summary>The configured feed of an execution, captured and recorded as operational evidence.</summary>
        private ExecutionCapture CaptureFeed(string owner, string task, string origin, Func<ExecutionCapture> capture)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var activity = Observability.OperationalTelemetry.Start("feed.capture", "rss");
            try
            {
                var captured = capture();
                operations?.Feed(owner, task, origin, watch, captured, null);
                return captured;
            }
            catch (Exception e) when (e is ExecutionProblem or SimulationProblem or IOException or UnauthorizedAccessException or HttpRequestException)
            {
                operations?.Feed(owner, task, origin, watch, null, e);
                throw;
            }
        }

        private static ExecutionProblem Busy(string operation)
        {
            Observability.OperationalTelemetry.GateBusy.Add(1, Observability.OperationalTelemetry.Tag("flexget.component", operation));
            return new ExecutionProblem("execution-busy", 409);
        }

        public ExecutionRecord Plan(string owner, string task, string? orderingMode, CancellationToken cancellation)
        {
            if (!running.Wait(0))
                throw Busy("task");
            try
            {
                using var ownership = history.AcquireExecutionLease();
                if (task.Length is 0 or > 256)
                    throw new ExecutionProblem("task-invalid", 400);
                // The ordering mode is resolved before the preview is built. An unknown mode is
                // a client error and never falls back to the default silently.
                var ordering = CandidateOrdering.Resolve(orderingMode);
                // The plan's identity becomes the receipt's: what is logged of the plan, and the
                // comparison of its capture, is correlated with the execution it may become.
                string id = "exec-" + Guid.NewGuid().ToString("N");
                using var scope = Observability.OperationalLog.Scope(("Task", task), ("ExecutionId", id), ("Owner", owner));
                // DryRun only reads configured RSS and existing evidence, never the acquirer or RPC.
                // The preview keeps the ordering mode, so a later re-evaluation of the same
                // plan produces the same order and the same candidate identities.
                var capture = CaptureFeed(owner, task, "plan", () =>
                    CaptureDecisionEvidence(owner, new(task, "", SimulationTime: Now, ShowTitles: true, FetchConfiguredRss: true, OrderingMode: ordering), cancellation, deferContent: true));
                // The parse and the origin authorization are separate. A task whose origin is not
                // approved keeps its complete eligibility preview and reports the origin as an
                // execution blocker; the rejected origin is never contacted.
                var candidate = TransmissionSettings.ReadCandidate(configuration, capture.Configuration);
                var settings = candidate.Settings;
                var endpoint = submissions.Endpoint(settings);
                // An origin that is not approved blocks the confirmed execution: the task could
                // not reach the approved daemon at all. A notification requirement never blocks
                // an execution: it is a secondary effect that is delivered after the confirmed
                // execution and whose outcome is recorded separately.
                var blocker = !candidate.OriginApproved
                    ? ExecutionBlockers.TransmissionOriginNotApproved
                    : null;
                var unsafePair = (history as ExecutionHistoryStore)?.Safety?.Refusal();
                blocker ??= unsafePair;
                var entries = capture.Report.Entries.Select(entry =>
                {
                    var (status, reason) = GetPlannedEntryStatus(owner, capture, entry, endpoint);
                    (status, reason) = Guarded(owner, status, reason);
                    // A templated download directory is resolved per candidate. A candidate whose
                    // destination cannot be resolved is blocked before it can be submitted.
                    if (status == "eligible" && settings.DirectoryTemplate is not null)
                    {
                        try { ResolveDirectory(settings, capture, entry.Id); }
                        catch (ExecutionProblem problem) { status = "blocked"; reason = problem.Message; }
                    }
                    return Planned(entry, status, reason);
                }).ToArray();
                var record = new ExecutionRecord(id, task, capture.Report.SourceGeneration, "dry-run", "planned", DateTimeOffset.UtcNow, null, entries, ExecutionBlocker: blocker, OrderingMode: ordering)
                { ContentFallback = DiscloseFallback(capture, entries) };
                lock (planGate)
                {
                    foreach (var expired in plans.Where(p => p.Value.Expires < DateTimeOffset.UtcNow).Select(p => p.Key).ToArray())
                        plans.Remove(expired);
                    if (plans.Count >= 20)
                        throw new ExecutionProblem("execution-plan-capacity", 409);
                    plans[id] = new(owner, DateTimeOffset.UtcNow.AddMinutes(10), capture, settings, record);
                }

                // No durable write from DryRun. Confirmation creates execution history.
                return record;
            }
            finally
            {
                running.Release();
            }
        }

        /// <summary>
        /// The download directory of one candidate. A literal path is used unchanged; a templated
        /// path is rendered from the verified series identity of that candidate.
        /// </summary>
        private static string? ResolveDirectory(TransmissionSettings settings, ExecutionCapture capture, string entryId)
        {
            if (settings.DirectoryTemplate is not { } template) return settings.Directory;
            var series = capture.CanonicalSeries.GetValueOrDefault(entryId);
            return template.Render(series?.Name, series?.Season);
        }

        /// <summary>
        /// Repairs a native state update that was lost between the receipt write and the state
        /// write. The store makes the replay idempotent.
        /// </summary>
        private void Replay(string owner)
        {
            try
            {
                // The durable match keys live next to the receipt, not in the public execution record.
                state.Replay(owner, history.ReplayReceipts(owner), (execution, entry) => history.StateKeys(owner, execution, entry));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            { logger.LogWarning("Native state replay failed for the current owner."); }
        }

        /// <summary>
        /// Records the confirmed outcome in the native state. Only a submitted or already-present
        /// entry is remembered; an uncertain outcome waits for its reconciliation.
        /// </summary>
        private void Remember(string owner, ExecutionRecord record, ExecutionCapture capture)
        {
            try
            {
                var policy = RetryPolicy(capture);
                foreach (var entry in record.Entries)
                {
                    if (entry.Status is "submitted" or "already-present")
                        state.Remember(owner, record.Id, record.Task, entry,
                            history.StateKeys(owner, record.Id, entry.Id));
                    else if (entry.Status == "failed")
                        state.RememberFailure(owner, record.Id, entry.Id, entry.Title, OriginalUrl(capture, entry), policy.Seconds, policy.Exponential,
                            native: RssSimulations.Authority(history) == ExecutionHistoryStore.NativeAuthority);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // The receipt is durable; the replay repairs the native state on the next run.
                logger.LogWarning("Native state update failed for receipt {Receipt}.", record.Id);
            }
        }

        private static (int Seconds, bool Exponential) RetryPolicy(ExecutionCapture capture)
        {
            if (capture.Configuration.Mapping.TryGetValue("retry_failed", out var retry) && retry.Kind == ConfigurationValueKind.Mapping)
            {
                try
                {
                    var policy = ConfigurationAdapter.RetryPolicy(retry);
                    return (policy.Seconds, policy.Exponential);
                }
                catch (Exception e) when (e is not OperationCanceledException) { }
            }
            return (3600, false);
        }

        /// <summary>The identity keys of one captured entry, or none when the entry is unknown.</summary>
        private static string[] MatchKeys(ExecutionCapture capture, string entryId)
        {
            if (!EntryIndex(entryId, out int index)) return [];
            return NativeStateStore.MatchKeys(Raw(capture.RawEntries, index).Fields);
        }

        private static string OriginalUrl(ExecutionCapture capture, ExecutionEntry entry)
        {
            if (!EntryIndex(entry.Id, out int index)) return "";
            var raw = Raw(capture.RawEntries, index);
            // The decision engine falls back to the link when the feed carries no original address.
            return raw.Fields.TryGetValue("original_url", out var value) ? value.Text ?? raw.Url : raw.Url;
        }

        /// <summary>The zero based index of an entry identifier such as "E1".</summary>
        private static bool EntryIndex(string id, out int index)
        {
            index = 0;
            return id.StartsWith('E') && int.TryParse(id.AsSpan(1), out int number) && number > 0 &&
                (index = number - 1) >= 0;
        }
        /// <summary>
        /// The canonical source position of a candidate identifier such as "E10".
        /// The comparison is numeric, so the tenth candidate follows the second
        /// one and never precedes it. An identifier that carries no number has no
        /// source position and is ordered after every numbered candidate.
        /// </summary>
        private static int SourcePosition(string id) => EntryIndex(id, out int index) ? index : int.MaxValue;
        /// <summary>
        /// The evidence of one candidate in a report. The lookup is by the candidate
        /// identifier and never by the position in the array, so a report that was ordered
        /// by another mode still resolves the evidence of the correct candidate.
        /// </summary>
        private static SimulationEntry Evidence(IReadOnlyList<SimulationEntry> entries, string id)
            => entries.FirstOrDefault(entry => entry.Id == id)
                ?? throw new ExecutionProblem("execution-entry-evidence-missing", 409);
        /// <summary>
        /// The captured feed item of one source position. The lookup is by the identifier of
        /// the item, so a feed that changed between the preview and the confirmation can
        /// never attach the address of another item to this candidate.
        /// </summary>
        private static RssEntry Raw(IReadOnlyList<RssEntry> entries, int sourceIndex)
            => entries.FirstOrDefault(entry => entry.Id == sourceIndex + 1)
                ?? throw new ExecutionProblem("execution-entry-evidence-missing", 409);
        /// <summary>
        /// The captured feed item of one candidate. The lookup resolves the source
        /// position of the candidate and then the item of that position, so the
        /// evidence of one candidate is never taken from another candidate.
        /// </summary>
        private static RssEntry Raw(IReadOnlyList<RssEntry> entries, string entryId)
        {
            if (!EntryIndex(entryId, out int index)) throw new ExecutionProblem("execution-entry-evidence-missing", 409);
            return Raw(entries, index);
        }

        /// <summary>The further rounds after content rejections: the rerun limit of pinned FlexGet.</summary>
        private const int MaxContentRounds = 5;

        private (string Status, string Reason) GetPlannedEntryStatus(string owner, ExecutionCapture capture, SimulationEntry entry, string endpoint)
        {
            if (entry.ParserStatus == FlexGet.SeriesParsing.SeriesParseStatus.OperationLimit) return ("blocked", entry.Reason);
            if (entry.Subscription == "unmatched") return ("skipped", entry.Reason);
            if (entry.Decision == "rejected") return ("filtered-out", entry.Reason);
            if (entry.Decision != "accepted" || entry.Provisional || entry.UnsupportedRules.Length > 0)
                return ("blocked", entry.Reason);
            if (SequenceRefusal(capture, entry) is { } unverified) return ("blocked", unverified);
            var keys = EpisodeKeys(history, capture, entry, endpoint);
            if (!keys.Any(history.HasIdentity)) return ("eligible", entry.Reason);
            // A preview of what the reservation will decide; the reservation decides again.
            if (history is not IProperReservations propers || ProperFor(capture, entry, keys) is not { } claim)
                return ("native-receipt-present", entry.Reason);
            var refusal = propers.ReservationRefusal(keys, new(owner, "task", capture.Releases.GetValueOrDefault(entry.Id) ?? new()) { Proper = claim });
            return refusal is null ? ("eligible", entry.Reason)
                : ("native-receipt-present", refusal == "durable-submission-reservation-present" ? entry.Reason : refusal);
        }

        /// <summary>
        /// The entry of a plan, manual or scheduled. An entry that would be submitted is
        /// withheld here when the repeated download setting says so.
        /// </summary>
        private ExecutionEntry Planned(SimulationEntry entry, string status, string reason)
        {
            if (status == "eligible" && RepeatedDownloadExecution.Withholds(configuration, entry))
                (status, reason) = ("blocked", RepeatedDownloadExecution.WithheldReason);
            return new ExecutionEntry(entry.Id, entry.Title, entry.Decision, status, reason,
                Provenance: RepeatedDownloadExecution.Trace(configuration, entry));
        }

        public async Task<ExecutionRecord> Execute(string owner, string planId, CancellationToken cancellation)
        {
            if (!TransmissionSettings.Enabled(configuration))
                throw new ExecutionProblem("execution-disabled", 403);
            if (!await running.WaitAsync(0, cancellation))
                throw Busy("task");
            try
            {
                using var ownership = history.AcquireExecutionLease();
                var previous = history.Receipt(owner, planId);
                if (previous is not null)
                    return previous;
                PrivateExecutionPlan plan;
                lock (planGate)
                {
                    if (!plans.TryGetValue(planId, out plan!) || plan.Owner != owner || plan.Expires < DateTimeOffset.UtcNow)
                        throw new ExecutionProblem("execution-plan-expired-or-unavailable", 404);
                    plans.Remove(planId);
                }

                // Run all source-lock operations on one worker: ImportedSources leases are thread-affine.
                // The guard and the ledger write happen there, in that order, so a rejected
                // execution never leaves a record behind.
                return await Task.Run(() => ExecuteWithSourceLease(owner, plan, cancellation), CancellationToken.None);
            }
            finally
            {
                running.Release();
            }
        }

        /// <summary>
        /// The current authoritative task configuration decides whether an execution may run.
        /// The configuration is validated completely: a missing, unreadable, malformed or
        /// unexpandable configuration, and a task that no longer exists, can never be mistaken
        /// for a usable configuration. A task whose Transmission configuration is unusable or
        /// whose Transmission origin is not the approved origin, is rejected before the execution
        /// ledger, a reservation, an acquisition or a Transmission submission exists. Every
        /// Transmission configuration failure keeps its own stable code, so a disabled task, an
        /// unsupported action or option and an invalid connection are never reported as an origin
        /// problem.
        /// The flag of the preview plan is never the only evidence.
        /// <para>
        /// A notification requirement never rejects an execution. The notification is a secondary
        /// effect of the execution and is delivered after it; the returned configuration is the
        /// one the notification is read from.
        /// </para>
        /// </summary>
        private ConfigurationValue RequireExecutableConfiguration(PrivateExecutionPlan plan, ImportedSources.Lease held, CancellationToken cancellation, string? scheduledFingerprint = null)
        {
            // Stores that do not belong together stop the execution before it has a receipt.
            if ((history as ExecutionHistoryStore)?.Safety?.Refusal() is { } unsafePair) throw new ExecutionProblem(unsafePair, 409);
            // The configuration that is current now. It must be readable, parsable, contain the
            // task and expand it, including the inherited templates, before anything is decided.
            var (availability, current, fingerprint) = ConfiguredTaskReader.ReadCurrentTaskSnapshot(held.ConfigurationPath, plan.Capture.Task, cancellation);
            if (availability != TaskConfigurationAvailability.Available || current is null)
                throw new ExecutionProblem(ExecutionBlockers.ConfigurationUnavailable, 409);
            if (scheduledFingerprint is not null && fingerprint != scheduledFingerprint)
                throw new ExecutionProblem(ScheduleLedgerCodes.DispatchConfigurationChanged, 409);
            // The configuration the preview was built from.
            if (plan.Capture.Configuration is null)
                throw new ExecutionProblem(ExecutionBlockers.ConfigurationUnavailable, 409);
            // The Transmission configuration of the previewed task is validated completely. The
            // origin must be the approved origin, and a configuration that cannot be used at all
            // keeps its own stable code instead of a generic origin error. A preview that was
            // already blocked stays blocked, even when the configuration is corrected afterwards;
            // only a new preview authorizes the submission.
            TransmissionSettings.ReadApproved(configuration, plan.Capture.Configuration);
            // The configuration that is current now. A task with an unusable Transmission
            // configuration or a changed origin after the preview must never reach a submission.
            TransmissionSettings.ReadApproved(configuration, current);
            return current;
        }

        private async Task<ExecutionRecord> ExecuteWithSourceLease(string owner, PrivateExecutionPlan plan, CancellationToken cancellation,
            string? scheduledFingerprint = null, string? occurrence = null)
        {
            var origin = scheduledFingerprint is null ? "confirmed" : "scheduled";
            // Everything logged until the end carries the task, the execution and the occurrence.
            using var scope = Observability.OperationalLog.Scope(("Task", plan.Capture.Task), ("ExecutionId", plan.Public.Id), ("Owner", owner),
                ("ScheduleOccurrenceId", occurrence));
            using var activity = Observability.OperationalTelemetry.Start("task.execute", "task");
            int contentRejections = 0, rounds = 0;
            ExecutionRecord result;
            try
            {
                result = await ExecuteCore();
            }
            catch (Exception e) when (e is ExecutionProblem or SimulationProblem or ScheduleLedgerException)
            {
                // Refused before anything was submitted, or failed; the caller reports which.
                operations?.Refused(owner, plan.Capture.Task, origin, e.Message, plan.Public.Id, occurrence);
                Observability.OperationalTelemetry.End(activity, "refused");
                throw;
            }
            var inspects = plan.Capture.Configuration.Mapping.ContainsKey("content_filter") || plan.Capture.Configuration.Mapping.ContainsKey("content_size");
            operations?.Finished(owner, result, new(origin, occurrence, contentRejections, rounds,
                Operations.OperationalRecorder.Timeouts(plan.Capture.Report), plan.Capture.Filesystem,
                inspects && result.Entries.Any(e => e.Attempts > 0)));
            Observability.OperationalTelemetry.End(activity, result.Status switch
            {
                "completed" => "completed", "partial" => "partial", "reconciliation-required" => "uncertain", _ => "failed"
            });
            return result;

            async Task<ExecutionRecord> ExecuteCore()
            {
            ExecutionRecord record;
            ConfigurationValue currentConfiguration;
            IReadOnlyList<NotificationPlanItem> planned;
            bool registered;
            using (var held = sources.Acquire())
            {
                // The guard runs before the execution ledger exists, so a rejected confirmation has no
                // receipt, no reservation, no acquisition and no Transmission submission.
                currentConfiguration = RequireExecutableConfiguration(plan, held, cancellation, scheduledFingerprint);
                record = plan.Public with
                {
                    Mode = "execute",
                    Status = "running",
                    StartedAt = DateTimeOffset.UtcNow
                };
                // The registration of the notifications of this execution is opened before the
                // receipt is written. A process that stops before the completion leaves an
                // open registration, and the next process recovers it as an interrupted
                // registration: a missing notification is never read as a delivered one.
                if (scheduledFingerprint is null && NotificationRequirements.Read(currentConfiguration) is not null)
                    history.BeginRegistration(owner, record.Id);
                history.Save(owner, record);
                operations?.Started(record, origin, occurrence);
                bool refreshedWatchlists = false;
                void Save() => history.Save(owner, record);
                Replay(owner);
                // Observation only: what this run saw, before anything is submitted.
                releaseEvents?.Discovered(owner, record.Id, plan.Capture);
                // Native execution (S1B): each later entry is evaluated against the established
                // history, so this run's observations and each confirmed handoff are projected as
                // they become durable, through the same idempotent projection used at the end.
                bool nativeExecution = RssSimulations.Authority(history) == ExecutionHistoryStore.NativeAuthority;
                if (nativeExecution) releaseEvents?.Project(owner);
                // The match keys of every entry are stored next to the receipt so the native state
                // can be rebuilt after a restart without exposing them in the execution record.
                for (int i = 0; i < record.Entries.Length; i++)
                {
                    var keys = MatchKeys(plan.Capture, record.Entries[i].Id);
                    if (keys.Length > 0) history.SaveStateKeys(owner, record.Id, record.Entries[i].Id, keys);
                }
                // The execution follows the canonical numeric source order of the candidates.
                // The ordering mode of a plan is a presentation order only: it never changes
                // the priority of a submission. The comparison is numeric, so the tenth
                // candidate follows the second one and never precedes it.
                var worklist = Enumerable.Range(0, record.Entries.Length)
                    .OrderBy(index => SourcePosition(record.Entries[index].Id))
                    .ToArray();
                var rejections = history as IExecutionEvidence;
                if (rejections is not null && plan.Capture.TaskDigest is { } digest)
                    rejections.ForgetContentRejections(owner, record.Task, digest);
                // A content rejection leaves its episode to the next release, as the rerun of
                // pinned FlexGet does: at most as many further rounds as it reruns a task.
                var attempted = new HashSet<int>();
                int round = 0;
                bool setAside = false;
                var queue = new Queue<int>(worklist);
                while (queue.Count > 0 || NextRound())
                {
                    int i = queue.Dequeue();
                    if (record.Entries[i].Status != "eligible" || !attempted.Add(i))
                        continue;
                    // Every cross-report lookup resolves the candidate by its identifier and by
                    // its source position. The position in the entries array is never used to
                    // attach the evidence of one candidate to another candidate, so an ordering
                    // mode can never invalidate the plan.
                    var candidateId = record.Entries[i].Id;
                    if (!EntryIndex(candidateId, out int sourceIndex))
                        throw new ExecutionProblem("execution-entry-evidence-missing", 409);
                    void Entry(ExecutionEntry entry)
                    {
                        record.Entries[i] = entry;
                        Save();
                    }

                    // Blocked, not failed: a failure would be remembered against the entry.
                    bool Withheld(SimulationEntry evidence)
                    {
                        if (!RepeatedDownloadExecution.Withholds(configuration, evidence)) return false;
                        Entry(record.Entries[i] with
                        {
                            Status = "blocked", Reason = RepeatedDownloadExecution.WithheldReason,
                            Provenance = RepeatedDownloadExecution.Trace(configuration, evidence)
                        });
                        return true;
                    }

                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var original = Evidence(plan.Capture.Report.Entries, candidateId);
                        var current = CaptureDecisionEvidence(owner, plan.Capture.CapturedInput with { SimulationTime = Now }, cancellation, deferContent: true, sourceLease: held, refreshWatchlists: !refreshedWatchlists, executionId: record.Id);
                        refreshedWatchlists = true;
                        if (current.Fingerprint != plan.Capture.Fingerprint)
                            throw new ExecutionProblem("execution-sources-changed");
                        var currentEntry = Evidence(current.Report.Entries, candidateId);
                        if (current.Remembered.Contains(candidateId) && currentEntry.Decision == "rejected")
                        {
                            // Rejected between the plan and this execution.
                            Entry(record.Entries[i] with { Status = "filtered-out", Reason = currentEntry.Reason, Decision = currentEntry.Decision, Provenance = currentEntry.Trace });
                            setAside = true;
                            continue;
                        }
                        if (currentEntry.Decision != "accepted" &&
                            currentEntry.Trace.Any(line => line.StartsWith("history:confirmed-handoff", StringComparison.Ordinal)) &&
                            EpisodeKeys(history, current, currentEntry, submissions.Endpoint(plan.Settings)).Any(history.HasIdentity))
                        {
                            // Handed off since the plan. Not a failure, which would be remembered.
                            Entry(record.Entries[i] with { Status = "native-receipt-present", Reason = "durable-submission-reservation-present", Decision = currentEntry.Decision, Provenance = currentEntry.Trace });
                            continue;
                        }
                        if (currentEntry.Decision != "accepted" && currentEntry.Reason == "series-new-baseline-unestablished")
                        {
                            // Another execution handed off a later season since the plan.
                            // Withheld, not failed, which would be remembered.
                            Entry(record.Entries[i] with { Status = "blocked", Reason = currentEntry.Reason, Decision = currentEntry.Decision, Provenance = currentEntry.Trace });
                            continue;
                        }
                        if (currentEntry.ParserStatus == FlexGet.SeriesParsing.SeriesParseStatus.OperationLimit || currentEntry.Decision != "accepted" || currentEntry.Provisional)
                            throw new ExecutionProblem("execution-entry-no-longer-eligible");
                        if (!SameSequence(plan.Capture, current, candidateId))
                            throw new ExecutionProblem("execution-evidence-changed");
                        if (SequenceRefusal(current, currentEntry) is { } unverified)
                        {
                            Entry(record.Entries[i] with { Status = "blocked", Reason = unverified });
                            continue;
                        }
                        if (Withheld(currentEntry)) continue;
                        // The download directory is resolved and validated before the torrent is
                        // acquired, so an unusable destination reserves and submits nothing.
                        try
                        {
                            ResolveDirectory(TransmissionSettings.Read(configuration, current.Configuration), current, candidateId);
                        }
                        catch (ExecutionProblem problem)
                        {
                            Entry(record.Entries[i] with { Status = "blocked", Reason = problem.Message });
                            continue;
                        }
                        Entry(record.Entries[i] with { Status = "acquiring", Attempts = record.Entries[i].Attempts + 1 });
                        var acquiring = System.Diagnostics.Stopwatch.StartNew();
                        ITorrentPayload payload;
                        try { payload = acquirer.Acquire(Raw(current.RawEntries, sourceIndex).Url, cancellation); }
                        catch { Observability.OperationalTelemetry.AcquisitionDuration.Record(acquiring.Elapsed.TotalSeconds, Observability.OperationalTelemetry.Tag("flexget.outcome", "failed")); throw; }
                        Observability.OperationalTelemetry.AcquisitionDuration.Record(acquiring.Elapsed.TotalSeconds, Observability.OperationalTelemetry.Tag("flexget.outcome", "succeeded"));
                        Entry(record.Entries[i] with { InfoHash = payload.Hash });
                        var content = payload.Files is null ? null : new Dictionary<string, string[]>
                        {
                            [original.Id] = payload.Files
                        };
                        var validated = CaptureDecisionEvidence(owner, plan.Capture.CapturedInput with { SimulationTime = Now }, cancellation, content, sourceLease: held, executionId: record.Id);
                        if (validated.Fingerprint != plan.Capture.Fingerprint)
                            throw new ExecutionProblem("execution-sources-changed");
                        var final = Evidence(validated.Report.Entries, candidateId);
                        if (final.ParserStatus == FlexGet.SeriesParsing.SeriesParseStatus.OperationLimit || final.Decision != "accepted" || final.Provisional || final.UnsupportedRules.Length > 0)
                        {
                            Entry(record.Entries[i] with { Status = "filtered-out", Reason = final.Reason, Decision = final.Decision, Provenance = final.Trace });
                            // Only a definite rejection by the content filter. A torrent that
                            // could not be fetched or read is a failure and sets nothing aside.
                            if (rejections is not null && final.Decision == "rejected" && validated.ContentRejected.Contains(candidateId) &&
                                validated.TaskDigest is { } rejectedUnder && validated.ReleaseKeys.TryGetValue(candidateId, out var releaseKey))
                            {
                                rejections.RememberContentRejection(owner, record.Task, rejectedUnder, releaseKey);
                                setAside = true;
                                contentRejections++;
                            }
                            continue;
                        }

                        // The setting is read again: it may have been withdrawn since the plan.
                        if (Withheld(final)) continue;

                        var settings = TransmissionSettings.Read(configuration, validated.Configuration);
                        var endpoint = submissions.Endpoint(settings);
                        if (endpoint != submissions.Endpoint(plan.Settings))
                            throw new ExecutionProblem("transmission-target-changed");
                        // The directory of the accepted candidate is resolved from the final evidence,
                        // before the reservation is made.
                        if (!SameSequence(plan.Capture, validated, candidateId) || SequenceRefusal(validated, final) is not null)
                            throw new ExecutionProblem("execution-evidence-changed");
                        var directory = ResolveDirectory(settings, validated, candidateId);
                        // Persist the final submission evidence, not just the earlier planning snapshot.
                        // Reconciliation and restart replay must learn this same complete identifier set.
                        history.SaveStateKeys(owner, record.Id, original.Id, MatchKeys(validated, original.Id));
                        Entry(record.Entries[i] with { Provenance = RepeatedDownloadExecution.Trace(configuration, final) });
                        void ValidateSubmissionEvidence()
                        {
                            var beforeSend = CaptureDecisionEvidence(owner, plan.Capture.CapturedInput with { SimulationTime = Now }, cancellation, content, sourceLease: held, executionId: record.Id);
                            var beforeSendEntry = Evidence(beforeSend.Report.Entries, candidateId);
                            if (beforeSend.Fingerprint != plan.Capture.Fingerprint || beforeSendEntry.ParserStatus == FlexGet.SeriesParsing.SeriesParseStatus.OperationLimit || beforeSendEntry.Decision != "accepted" || beforeSendEntry.Provisional)
                                throw new ExecutionProblem("execution-evidence-changed");
                            if (!SameSequence(plan.Capture, beforeSend, candidateId) || SequenceRefusal(beforeSend, beforeSendEntry) is not null)
                                throw new ExecutionProblem("execution-evidence-changed");
                            // The last check before the reservation and before the add.
                            if (RepeatedDownloadExecution.Withholds(configuration, beforeSendEntry))
                                throw new ExecutionProblem(RepeatedDownloadExecution.WithheldReason);
                        }
                        // For the intent only: the final evidence and the exact title it was read from.
                        var release = (validated.Releases.GetValueOrDefault(candidateId) ?? new()) with
                        { TitleDigest = ReleaseIdentity.Digest(Raw(validated.RawEntries, sourceIndex).Title) };
                        var episodeKeys = EpisodeKeys(history, validated, original, endpoint);
                        // The numbering and the begin of a sequence series are imported evidence. No
                        // import runs from the evaluation before the reservation until the outcome is
                        // durable; every other change of that evidence waits for this execution.
                        using var imports = final.SeriesIdentification == "sequence" ? gate.TryHoldImport(owner) : null;
                        if (final.SeriesIdentification == "sequence" && imports is null)
                        {
                            Entry(record.Entries[i] with { Status = "blocked", Reason = "series-import-busy" });
                            continue;
                        }
                        submissions.Submit(owner, record, i, payload, settings with { Directory = directory, DirectoryTemplate = null },
                            episodeKeys, ValidateSubmissionEvidence, cancellation, ValidateSubmissionEvidence,
                            release, ProperFor(validated, original, episodeKeys));
                        if (nativeExecution) releaseEvents?.Project(owner);
                        // The submission reports a refusal as a failure, and released what it had
                        // reserved. A withheld entry is not a failure.
                        if (record.Entries[i] is { Status: "failed", Reason: RepeatedDownloadExecution.WithheldReason })
                            Entry(record.Entries[i] with { Status = "blocked" });
                    }
                    catch (Exception e) when (e is ExecutionProblem or SimulationProblem or OperationCanceledException or IOException or UnauthorizedAccessException)
                    {
                        string code = e is ExecutionProblem or SimulationProblem ? e.Message : e is OperationCanceledException ? "execution-cancelled" : "execution-source-unavailable";
                        Entry(record.Entries[i] with { Status = "failed", Reason = code });
                    }
                }

                // The releases the remaining candidates now decide on, in feed order.
                bool NextRound()
                {
                    if (!setAside || round == MaxContentRounds || cancellation.IsCancellationRequested) return false;
                    setAside = false;
                    round++;
                    rounds = round;
                    try
                    {
                        var next = CaptureDecisionEvidence(owner, plan.Capture.CapturedInput with { SimulationTime = Now }, cancellation, deferContent: true, sourceLease: held, executionId: record.Id);
                        if (next.Fingerprint != plan.Capture.Fingerprint) return false;
                        var endpoint = submissions.Endpoint(plan.Settings);
                        foreach (int i in worklist)
                        {
                            // Only what the confirmed plan disclosed.
                            var disclosed = record.Entries[i];
                            if (attempted.Contains(i) || disclosed.Status != "filtered-out" || disclosed.Fallback != "candidate") continue;
                            var evidence = Evidence(next.Report.Entries, disclosed.Id);
                            if (evidence.Decision != "accepted") continue;
                            var (status, reason) = GetPlannedEntryStatus(owner, next, evidence, endpoint);
                            (status, reason) = Guarded(owner, status, reason);
                            record.Entries[i] = Planned(evidence, status, reason) with
                            { Fallback = status == "eligible" ? "attempted" : "candidate", FallbackFor = disclosed.FallbackFor };
                            if (record.Entries[i].Status == "eligible") queue.Enqueue(i);
                        }
                        Save();
                    }
                    catch (Exception e) when (e is ExecutionProblem or SimulationProblem or OperationCanceledException or IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning("Receipt {Receipt} could not re-evaluate after a content rejection.", record.Id);
                        return false;
                    }
                    return queue.Count > 0;
                }

                var withheld = record.Entries.Count(e => e.Reason == RepeatedDownloadExecution.WithheldReason);
                if (withheld > 0)
                    logger.LogWarning("Receipt {Receipt} withheld {Count} accepted entries of a task with repeated download history; {Setting} is not enabled.",
                        record.Id, withheld, RepeatedDownloadExecution.Setting);

                record = record with
                {
                    Status = record.Entries.Any(e => e.Status == "reconciliation-required") ? "reconciliation-required" : record.Entries.Any(e => e.Status is "failed" or "blocked") ? "partial" : "completed",
                    FinishedAt = DateTimeOffset.UtcNow
                };
                // The notifications are planned before the completion of the execution is
                // written, so the receipt and the complete registration of the notifications
                // become durable in one transaction. The plan contacts nothing: it resolves the
                // configured notifiers into the expected set of the notifications.
                planned = PlanNotifications(record, plan, currentConfiguration);
                registered = Complete(owner, record, planned);
                Remember(owner, record, plan.Capture);
                releaseEvents?.Project(owner);
            }
            // The notification is delivered after the receipt and the native state are complete and
            // after the source lease is released. It is a secondary effect: its outcome is recorded
            // separately and it never changes the outcome of the execution.
            // A registration that was interrupted is never contacted: the notifier would be
            // contacted without a durable intent, and its outcome could not be recorded.
            return await DeliverNotifications(owner, record, planned, registered, cancellation).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Plans the notifications of the execution. The plan resolves every configured notifier
        /// into one expected notification, with a stable identity, and it contacts nothing.
        /// <para>
        /// A requirement that cannot be prepared is reported as unsupported. It is never
        /// silently dropped: an execution whose notifications could not be planned still reports
        /// that outcome.
        /// </para>
        /// </summary>
        private IReadOnlyList<NotificationPlanItem> PlanNotifications(ExecutionRecord record, PrivateExecutionPlan plan,
            ConfigurationValue current)
        {
            NotificationConfiguration? configuration = NotificationRequirements.Read(current);
            if (configuration is null) return [];
            try
            {
                var context = new NotificationContext(record.Task, [.. NotificationEntries(record, plan.Capture)]);
                return notifications.Plan(configuration, context);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                logger.LogWarning("Notification delivery failed for receipt {Receipt}.", record.Id);
                return [new NotificationPlanItem("notify", NotificationConfigurationReader.PluginName, null, null, null)
                {
                    Status = NotificationStatus.Unsupported,
                    Code = "notification-plan-failed"
                }];
            }
        }

        /// <summary>
        /// Completes the execution and registers the complete expected notification set.
        /// <para>
        /// The receipt and the registration of the notifications are written in one transaction.
        /// A completed execution therefore always carries either the complete registration of
        /// its notifications or the explicit record of an interrupted registration. A missing
        /// notification is never read as a delivered one, and the interruption never repeats a
        /// Transmission submission.
        /// </para>
        /// <para>
        /// A ledger that cannot be written at all is not hidden: the failure is reported to the
        /// caller, the receipt keeps the state it had and the next process recovers the
        /// interrupted execution.
        /// </para>
        /// </summary>
        private bool Complete(string owner, ExecutionRecord record, IReadOnlyList<NotificationPlanItem> planned)
        {
            var intents = planned.Select(item =>
                new NotificationIntent(record.Id, item.Identity, item.Mechanism, item.EntryId, DateTimeOffset.UtcNow)).ToArray();
            try
            {
                history.Complete(owner, record, intents);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or SqliteException)
            {
                // The registration of the notifications could not be written. The outcome of the
                // execution is durable and every notifier of the expected set is reported as
                // interrupted: the notifiers are never contacted and their outcome is never
                // claimed.
                logger.LogWarning("The notification registration of receipt {Receipt} could not be written.", record.Id);
                try
                {
                    history.CompleteWithInterruptedRegistration(owner, record, intents);
                    return false;
                }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or SqliteException)
                {
                    // The ledger could not be written at all. The receipt keeps the state it had
                    // and the next process recovers the interrupted execution.
                    logger.LogWarning("The receipt of {Receipt} could not be completed.", record.Id);
                    throw;
                }
            }
        }

        /// <summary>
        /// Delivers the notifications of the execution and records their outcome. A delivery
        /// failure never changes the outcome of the execution, never repeats a Transmission
        /// submission and is never retried automatically.
        /// <para>
        /// The lifecycle of a notification is durable. The intent of every notifier is persisted
        /// with the completion of the execution, before any notifier is contacted, the
        /// in-progress state of a notifier is persisted before that notifier is contacted, and
        /// the outcome of every notifier is persisted on its own after its delivery. An attempt
        /// whose outcome was not persisted is reported as interrupted; it is never reported as
        /// delivered and never as definitely failed, and it is never retried automatically.
        /// </para>
        /// <para>
        /// An interrupted registration is never contacted. A notifier that has no durable intent
        /// is not contacted at all, so a delivery can never exist without the record of its
        /// attempt, and its outcome is never claimed.
        /// </para>
        /// </summary>
        private async Task<ExecutionRecord> DeliverNotifications(string owner, ExecutionRecord record,
            IReadOnlyList<NotificationPlanItem> planned, bool registered, CancellationToken cancellation)
        {
            if (registered && planned.Count > 0)
            {
                foreach (NotificationPlanItem item in planned)
                {
                    // The in-progress state is persisted before the notifier is contacted, so an
                    // interruption of the process is visible in the receipt.
                    if (!Persist(owner, new NotificationAttempt(record.Id, item.Identity, item.Mechanism, item.EntryId,
                        NotificationAttempt.InProgressStatus, StartedAt: DateTimeOffset.UtcNow)))
                    {
                        logger.LogWarning("The state of a notification could not be persisted for receipt {Receipt}.", record.Id);
                        continue;
                    }
                    NotificationOutcome outcome = await notifications.Deliver(item, cancellation).ConfigureAwait(false);
                    // The outcome of this notifier is persisted on its own. A failure of the write
                    // never changes the outcome of the execution and never repeats a submission.
                    // The outcome is not claimed when it could not be written: the attempt stays
                    // in-progress in the ledger and is reported as interrupted.
                    if (!Persist(owner, new NotificationAttempt(record.Id, item.Identity, item.Mechanism, item.EntryId,
                        NotificationStatusText.Word(outcome.Status), outcome.Code, outcome.Detail,
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)))
                    {
                        logger.LogWarning("The outcome of a notification could not be persisted for receipt {Receipt}.", record.Id);
                    }
                }
            }

            // The receipt carries the durable outcomes of the notifiers. A notification that was
            // never persisted is not part of the receipt.
            NotificationDelivery[] deliveries = Deliveries(owner, record.Id);
            if (deliveries.Length == 0) return record;
            record = record with { Notifications = deliveries };
            try
            {
                history.Save(owner, record);
                logger.LogInformation("Notification delivery finished for receipt {Receipt}.", record.Id);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or SqliteException)
            {
                // The outcomes are durable in the ledger. A receipt that could not be updated
                // does not change the outcome of the execution.
                logger.LogWarning("The notification outcomes could not be written to receipt {Receipt}.", record.Id);
            }
            return record;
        }

        /// <summary>
        /// Persists one state of a notification. The result reports whether the state was
        /// written; a failure never changes the outcome of the execution.
        /// </summary>
        private bool Persist(string owner, NotificationAttempt attempt)
        {
            try { history.SaveAttempt(owner, attempt); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or SqliteException)
            { return false; }
        }

        /// <summary>The durable outcomes of the notifiers of one execution.</summary>
        private NotificationDelivery[] Deliveries(string owner, string executionId)
        {
            try
            {
                return [.. history.Attempts(owner, executionId).Select(attempt => new NotificationDelivery(attempt.Identity,
                    attempt.Mechanism, NotificationOutcomeStatus.From(attempt.Status), attempt.Code, attempt.Detail,
                    string.IsNullOrEmpty(attempt.EntryId) ? null : attempt.EntryId))];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or SqliteException)
            {
                return [];
            }
        }

        /// <summary>
        /// The entries of the execution as the notification context. The verified series identity
        /// of a candidate is used; it is never inferred from the title of a release. A sequence
        /// release has no episode: its season is the year, as pinned FlexGet has it.
        /// </summary>
        private static NotificationEntry[] NotificationEntries(ExecutionRecord record, ExecutionCapture capture)
        {
            var entries = new List<NotificationEntry>();
            foreach (ExecutionEntry entry in record.Entries)
            {
                capture.CanonicalSeries.TryGetValue(entry.Id, out var series);
                var episode = capture.Report.Entries.FirstOrDefault(candidate => candidate.Id == entry.Id) is
                    { SeriesIdentification: not "sequence" } found ? found.Episode : null;
                entries.Add(new NotificationEntry(entry.Id, entry.Title, entry.Decision, entry.Status,
                    series?.Name, series?.Season, episode));
            }
            return [.. entries];
        }
    }
}
