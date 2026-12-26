using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using FlexGet.Api.Configuration;
using FlexGet.Api.Simulation;
using FlexGet.Notifications;
using FlexGet.Scheduling;

namespace FlexGet.Api.Execution;

public sealed partial class TaskExecutionCoordinator
{
    // Shared gate; scheduled callers wait at most five seconds. Manual admission keeps its existing policy.
    public async Task<ScheduleOccurrence> ExecuteScheduled(ScheduledExecutionOwner owner, ScheduleClaimResult claim, CancellationToken cancellation)
    {
        if (history is not IScheduleRepository repository || history is not IScheduledExecutionStore dispatch)
            throw new ExecutionProblem("schedule-dispatch-store-unavailable", 503);
        if (claim.Status != ScheduleClaimStatus.Claimed || claim.Occurrence is not { } occurrence ||
            string.IsNullOrWhiteSpace(owner.UserId) || occurrence.Owner != owner.UserId)
            throw new ExecutionProblem(ScheduleLedgerCodes.DispatchClaimInvalid, 403);
        if (repository.GetOccurrence(owner.UserId, occurrence.Id) != occurrence || occurrence.State != ScheduleOccurrenceState.Claimed || occurrence.Reason == ScheduleOccurrenceReason.OperatorAcknowledged)
            throw new ExecutionProblem(ScheduleLedgerCodes.DispatchClaimInvalid, 409);

        ScheduleOccurrence ObserveConflict() => repository.GetOccurrence(owner.UserId, occurrence.Id)
            ?? throw new ScheduleLedgerException(ScheduleLedgerCodes.OccurrenceNotFound);

        ScheduleOccurrence Reject(ScheduleOccurrenceState target, ScheduleOccurrenceReason reason)
        {
            try { return repository.TransitionOccurrence(owner.UserId, occurrence.Id, ScheduleOccurrenceState.Claimed, target, reason); }
            catch (ScheduleLedgerException e) when (e.Code == ScheduleLedgerCodes.StateConflict)
            { return ObserveConflict(); } // The winning dispatcher owns the outcome; never overwrite it.
        }

        bool admitted;
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        try { admitted = await running.WaitAsync(TimeSpan.FromSeconds(5), cancellation); }
        catch (OperationCanceledException) { return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Cancelled); }
        Observability.OperationalTelemetry.Admission.Record(waiting.Elapsed.TotalSeconds,
            Observability.OperationalTelemetry.Tag("flexget.outcome", admitted ? "claimed" : "blocked"));
        if (!admitted)
        {
            Observability.OperationalLog.Write(logger, Observability.OperationalEvents.SchedulerAdmission, ("Task", occurrence.Task),
                ("ScheduleOccurrenceId", occurrence.Id), ("DurationMs", (long)waiting.Elapsed.TotalMilliseconds));
            return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Busy);
        }
        bool handedOff = false;
        IDisposable? ownership = null;
        try
        {
            ownership = history.AcquireExecutionLease();
            return await Task.Run(async () =>
            {
                PrivateExecutionPlan plan;
                using (var held = sources.Acquire())
                {
                    cancellation.ThrowIfCancellationRequested();
                    var schedule = repository.GetSchedule(owner.UserId, occurrence.ScheduleId, includeDeleted: true, cancellation: cancellation);
                    if (schedule is null || schedule.DeletedAt is not null || !schedule.Definition.Enabled)
                        return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Disabled);
                    if (schedule.Definition.Revision != occurrence.Revision || schedule.Definition.Task != occurrence.Task)
                        return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.ConfigurationChanged);
                    if (scheduledAuthorization?.IsAuthorized(owner, occurrence, cancellation) != true)
                        return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized);
                    var (availability, current, fingerprint) = ConfiguredTaskReader.ReadCurrentTaskSnapshot(held.ConfigurationPath, occurrence.Task, cancellation);
                    if (availability == TaskConfigurationAvailability.TaskMissing)
                        return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskMissing);
                    if (availability != TaskConfigurationAvailability.Available || current is null)
                        return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskInvalid);
                    if (fingerprint != occurrence.ConfigurationFingerprint || fingerprint != schedule.ConfigurationFingerprint)
                        return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.ConfigurationChanged);
                    var readiness = new TaskReadinessEvaluator(null, configuration, scheduledTrackers).Evaluate(cancellation, held.ConfigurationPath);
                    if (readiness.Server.State != "ready" || readiness.Tasks.SingleOrDefault(t => t.Name == occurrence.Task)?.Execution.State != "ready")
                        return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskInvalid);
                    var settings = TransmissionSettings.ReadApproved(configuration, current);
                    if ((history as ExecutionHistoryStore)?.Safety?.Refusal() is { } unsafePair)
                    {
                        logger.LogWarning("A scheduled execution was withheld: {Code}.", unsafePair);
                        return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized);
                    }
                    // Recheck revocation and source bytes immediately before durable authorization.
                    if (scheduledAuthorization.IsAuthorized(owner, occurrence, cancellation) != true)
                        return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized);
                    if (ReadScheduleFingerprint(held.ConfigurationPath) != fingerprint)
                        return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.ConfigurationChanged);
                    var receipt = new ExecutionRecord("exec-" + Guid.NewGuid().ToString("N"), occurrence.Task,
                        fingerprint, "execute", "running", DateTimeOffset.UtcNow, null, []);
                    dispatch.BeginScheduledExecution(owner, claim, fingerprint, receipt, NotificationRequirements.Read(current) is not null, cancellation);
                    handedOff = true;
                    using var scope = Observability.OperationalLog.Scope(("Task", occurrence.Task), ("ExecutionId", receipt.Id),
                        ("ScheduleOccurrenceId", occurrence.Id), ("Owner", owner.UserId));
                    // All feed fetching and evidence acquisition start after the handoff commits.
                    var capture = CaptureFeed(owner.UserId, occurrence.Task, "scheduled", () =>
                        CaptureDecisionEvidence(owner.UserId, new(occurrence.Task, "", SimulationTime: Now, ShowTitles: true, FetchConfiguredRss: true),
                            cancellation, deferContent: true, sourceLease: held,
                            // A scheduled run plans and executes at once: its plan reads the watchlist
                            // fresh, so the cache never makes it differ from the confirmation refresh.
                            refreshWatchlists: true));
                    var endpoint = submissions.Endpoint(settings);
                    var entries = capture.Report.Entries.Select(e =>
                    {
                        var (status, reason) = GetPlannedEntryStatus(owner.UserId, capture, e, endpoint);
                        (status, reason) = Guarded(owner.UserId, status, reason);
                        if (status == "eligible")
                            try { ResolveDirectory(settings, capture, e.Id); }
                            catch (ExecutionProblem p) { status = "blocked"; reason = p.Message; }
                        return Planned(e, status, reason);
                    }).ToArray();
                    var notice = DiscloseFallback(capture, entries);
                    plan = new(owner.UserId, DateTimeOffset.UtcNow.AddMinutes(1), capture, settings, receipt with { Entries = entries, ContentFallback = notice });
                }
                var result = await ExecuteWithSourceLease(owner.UserId, plan, cancellation, occurrence.ConfigurationFingerprint, occurrence.Id);
                return dispatch.FinishScheduledExecution(owner.UserId, occurrence.Id, result);
            }, CancellationToken.None);
        }
        catch (Exception e) when (handedOff)
        {
            // Never retry after durable authorization. Preserve the receipt and remote evidence.
            try { dispatch.RequireScheduledReconciliation(owner.UserId, occurrence.Id); }
            catch (ExecutionProblem stopping) when (stopping.Message == "execution-ledger-stopping")
            {
                logger.LogWarning("Scheduled reconciliation could not be persisted during shutdown for {Occurrence}; the receipt remains unresolved for restart recovery.", occurrence.Id);
                ExceptionDispatchInfo.Throw(e);
            }
            logger.LogWarning("Scheduled execution requires reconciliation for {Occurrence} ({Failure}).", occurrence.Id, e.GetType().Name);
            return repository.GetOccurrence(owner.UserId, occurrence.Id)!;
        }
        catch (ScheduleLedgerException e) when (e.Code is ScheduleLedgerCodes.StateConflict or ScheduleLedgerCodes.RecoveryAlreadyAcknowledged)
        { return ObserveConflict(); }
        catch (ScheduleLedgerException e) when (e.Code == ScheduleLedgerCodes.DispatchUnauthorized)
        { return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized); }
        catch (OperationCanceledException) { return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Cancelled); }
        catch (ScheduleLedgerException e) when (e.Code is ScheduleLedgerCodes.DispatchExpired or ScheduleLedgerCodes.DispatchInstantInvalid)
        { return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.RequestExpired); }
        catch (ScheduleLedgerException e) when (e.Code is ScheduleLedgerCodes.DispatchDisabled or ScheduleLedgerCodes.DispatchConfigurationChanged)
        { return Reject(ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.ConfigurationChanged); }
        catch (Exception e) when (e is ExecutionProblem or SimulationProblem or IOException or UnauthorizedAccessException or InvalidDataException)
        { return Reject(ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskInvalid); }
        finally { ownership?.Dispose(); running.Release(); }
    }

    /// <summary>SHA-256 of the exact authoritative YAML bytes, including templates and task ordering.
    /// Conservative policy: any byte change requires a new persisted schedule revision.</summary>
    internal static string ReadScheduleFingerprint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length > TaskYamlMetadata.MaximumBytes) throw new InvalidDataException();
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
