using FlexGet.Scheduling;

namespace FlexGet.Api.Execution;

/// <summary>Bounded, serialized discovery/claim adapter for the existing execution coordinator.</summary>
internal sealed class ScheduleDispatcher(IScheduleDiscovery discovery, IScheduleRepository repository,
    ITaskExecutionCoordinator coordinator, IExecutionHistoryStore history, IScheduleEvaluator evaluator,
    TimeProvider clock, ILogger<ScheduleDispatcher> logger, Operations.OperationalRecorder? operations = null)
{
    internal const int PageSize = 100;
    private DateTimeOffset observed, roundStarted, highWater;
    private string? cursor;
    private bool started;

    internal void StartObservation()
    {
        // The shared store constructor has completed schema initialization, M6 recovery and
        // scheduled recovery before it can be resolved. Never inspect/replay old claims here.
        history.EnsureOwnership();
        observed = roundStarted = highWater = clock.GetUtcNow();
        cursor = null;
        started = true;
        if (history is ExecutionHistoryStore { OwnershipAcquisition: { } acquisition })
            Observability.OperationalLog.Write(logger, Observability.OperationalEvents.LedgerOwnershipAcquired,
                ("DurationMs", acquisition.Milliseconds), ("PreviousOwner", acquisition.Previous));
    }

    /// <summary>
    /// An occurrence this poll found claimed already: settled, being run by this process, or
    /// left unsettled from before this process started observing, as an abandoned owner leaves
    /// it. Diagnosis only (OV1.9); recovery of such occurrences is unchanged.
    /// </summary>
    private string ClaimObservation(ScheduleOccurrence? occurrence) => occurrence?.State switch
    {
        null => "unknown",
        ScheduleOccurrenceState.Finished or ScheduleOccurrenceState.Skipped or ScheduleOccurrenceState.Blocked => "settled",
        ScheduleOccurrenceState.Claimed or ScheduleOccurrenceState.Running when occurrence.ClaimedAt < observed => "unsettled-before-start",
        ScheduleOccurrenceState.Claimed or ScheduleOccurrenceState.Running => "in-progress",
        _ => "recovery"
    };

    internal async Task PollAsync(CancellationToken cancellation)
    {
        if (!started) throw new InvalidOperationException("scheduler-not-started");
        cancellation.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (now < highWater)
        {
            logger.LogDebug("Scheduler clock is behind its observation watermark; discovery deferred.");
            return;
        }
        highWater = now;
        if (cursor is null) roundStarted = now;
        // One page per poll, not an unbounded sweep or a growing per-schedule cache.
        var page = discovery.ListScheduleIdentities(cursor, PageSize, cancellation);
        foreach (var identity in page)
        {
            cancellation.ThrowIfCancellationRequested();
            string phase = "repository-read";
            long? revision = null;
            string? occurrenceId = null;
            try
            {
                var schedule = repository.GetSchedule(identity.Owner, identity.Id, cancellation: cancellation);
                if (schedule is null || !schedule.Definition.Enabled) continue;
                revision = schedule.Definition.Revision;
                phase = "evaluation";
                var validation = evaluator.Validate(schedule.Definition);
                if (!validation.IsValid)
                {
                    logger.LogWarning("Schedule {Schedule} owner {Owner} revision {Revision}: invalid-definition ({Codes}).",
                        identity.Id, identity.Owner, revision, string.Join(',', validation.Diagnostics.Select(d => d.Code)));
                    continue;
                }
                now = clock.GetUtcNow();
                if (now < highWater) continue;
                highWater = now;
                long lower = Math.Max(observed.UtcTicks, schedule.ModifiedAt.UtcTicks);
                // Jump over history in O(1) before calling the evaluator. The half-open one-minute
                // window contains at most one tick for supported triggers (minimum period 60s).
                lower = Math.Max(lower, Math.Max(0, now.UtcTicks - ExecutionHistoryStore.DispatchWindow.Ticks));
                var calculation = evaluator.GetNextOccurrence(schedule.Definition, new DateTimeOffset(lower, TimeSpan.Zero), cancellation);
                if (!calculation.IsSuccess)
                {
                    logger.LogWarning("Schedule {Schedule} owner {Owner} revision {Revision}: evaluation-failed ({Codes}).",
                        identity.Id, identity.Owner, revision, string.Join(',', calculation.Diagnostics.Select(d => d.Code)));
                    continue;
                }
                if (calculation.Occurrences.Count == 0 || calculation.Occurrences[0] > now) continue;
                var due = calculation.Occurrences[0];
                phase = "repository-revalidation";
                if (repository.GetSchedule(identity.Owner, identity.Id, cancellation: cancellation) != schedule)
                {
                    logger.LogDebug("Schedule {Schedule} owner {Owner} revision {Revision}: definition-changed-before-claim.", identity.Id, identity.Owner, revision);
                    continue;
                }
                now = clock.GetUtcNow();
                if (now < highWater || due > now || now - due >= ExecutionHistoryStore.DispatchWindow) continue;
                highWater = now;
                phase = "claim";
                cancellation.ThrowIfCancellationRequested();
                var claim = repository.ClaimDueOccurrence(identity.Owner, identity.Id, revision.Value, due, schedule.ConfigurationFingerprint, cancellation);
                occurrenceId = claim.Occurrence?.Id;
                if (claim.Status != ScheduleClaimStatus.Claimed)
                {
                    logger.LogDebug("Schedule {Schedule} owner {Owner} revision {Revision} occurrence {Occurrence}: claim-observation {ClaimStatus}.",
                        identity.Id, identity.Owner, revision, occurrenceId, claim.Status);
                    if (claim.Status == ScheduleClaimStatus.Existing)
                        Observability.OperationalLog.Write(logger, Observability.OperationalEvents.SchedulerClaimObserved,
                            ("ScheduleOccurrenceId", occurrenceId), ("Outcome", ClaimObservation(claim.Occurrence)));
                    continue;
                }
                var age = (clock.GetUtcNow() - due).TotalMilliseconds;
                Observability.OperationalTelemetry.ClaimAge.Record(Math.Max(0, age) / 1000.0);
                Observability.OperationalLog.Write(logger, Observability.OperationalEvents.SchedulerOccurrenceClaimed,
                    ("ScheduleOccurrenceId", occurrenceId), ("AgeMs", (long)Math.Max(0, age)));
                phase = "dispatch";
                cancellation.ThrowIfCancellationRequested();
                var outcome = await coordinator.ExecuteScheduled(new(identity.Owner), claim, cancellation).ConfigureAwait(false);
                operations?.Occurrence(occurrenceId, outcome.State.ToString(), outcome.Reason?.ToString());
                logger.LogInformation("Schedule {Schedule} owner {Owner} revision {Revision} occurrence {Occurrence}: dispatch-outcome {State} {Reason}.",
                    identity.Id, identity.Owner, revision, occurrenceId, outcome.State, outcome.Reason);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (ScheduleLedgerException error) when (phase == "claim" && error.Code == ScheduleLedgerCodes.DispatchExpired)
            {
                logger.LogDebug("Schedule {Schedule} owner {Owner} revision {Revision}: {Code}; no occurrence claimed.",
                    identity.Id, identity.Owner, revision, error.Code);
            }
            catch (Exception error)
            {
                // No exception text, YAML, URLs or notification payloads. Storage failures remain
                // errors, not successful conflicts. One bad definition never stops later identities.
                logger.LogError("Schedule {Schedule} owner {Owner} revision {Revision} occurrence {Occurrence}: {FailureCategory} failed ({Code}).",
                    identity.Id, identity.Owner, revision, occurrenceId, phase, SafeCode(error));
            }
        }
        cursor = page.Count == PageSize ? page[^1].Id : null;
        if (cursor is null) observed = roundStarted > observed ? roundStarted : observed;
    }

    internal static string SafeCode(Exception error) => error switch
    {
        ScheduleLedgerException domain => domain.Code,
        ExecutionProblem execution => execution.Message,
        _ => error.GetType().Name
    };
}
