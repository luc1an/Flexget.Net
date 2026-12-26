namespace FlexGet.Scheduling;

/// <summary>A native, owner-scoped definition snapshot. Deletion is a durable tombstone.</summary>
public sealed record StoredSchedule(ScheduleDefinition Definition, string ConfigurationFingerprint,
    DateTimeOffset CreatedAt, DateTimeOffset ModifiedAt, DateTimeOffset? DeletedAt);

public enum ScheduleOccurrenceState { Claimed, Running, Finished, Skipped, Blocked, Interrupted, ReconciliationRequired }
public enum ScheduleOccurrenceReason { Disabled, ConfigurationChanged, TaskMissing, Busy, Cancelled, ProcessInterrupted, ExecutionUncertain, OperatorResolved, Unauthorized, RequestExpired, TaskInvalid, OperatorAcknowledged }
public enum ScheduleClaimStatus { Claimed, Existing, NotFound, Deleted, Disabled, RevisionConflict, FingerprintConflict }

/// <summary>A durable reservation keyed by schedule and UTC instant, never proof that a task executed.
/// Revision is immutable claim-time evidence, not part of claim exclusivity.</summary>
public sealed record ScheduleOccurrence(string Id, string ScheduleId, long Revision, DateTimeOffset ScheduledAt,
    string Owner, string Task, string ConfigurationFingerprint, ScheduleOccurrenceState State,
    DateTimeOffset ClaimedAt, DateTimeOffset UpdatedAt, string? ExecutionId, ScheduleOccurrenceReason? Reason);
public sealed record ScheduleClaimResult(ScheduleClaimStatus Status, ScheduleOccurrence? Occurrence = null);
public sealed record ScheduleOccurrenceTransition(long Sequence, ScheduleOccurrenceState? From,
    ScheduleOccurrenceState To, DateTimeOffset At, ScheduleOccurrenceReason? Reason, string? ExecutionId);

/// <summary>Stable domain error; SQLite and I/O failures propagate rather than becoming success.</summary>
public sealed class ScheduleLedgerException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Native persistence only. No source loading, timers, execution, transport or recovery replay.
/// Mutation methods require the existing execution-ledger owner. Revision conflicts fail closed.
/// Stage 3 must add a transaction coupling execution-dependent transitions to their receipt evidence.
/// </summary>
public interface IScheduleRepository
{
    StoredSchedule CreateSchedule(ScheduleDefinition definition, string configurationFingerprint, CancellationToken cancellation = default);
    /// <summary>Definition.Revision is the expected current revision; the repository allocates the next one.</summary>
    StoredSchedule UpdateSchedule(ScheduleDefinition definition, string configurationFingerprint, CancellationToken cancellation = default);
    StoredSchedule DeleteSchedule(string owner, string id, long expectedRevision, CancellationToken cancellation = default);
    StoredSchedule? GetSchedule(string owner, string id, bool includeDeleted = false, CancellationToken cancellation = default);
    StoredSchedule? GetScheduleRevision(string owner, string id, long revision, CancellationToken cancellation = default);
    IReadOnlyList<StoredSchedule> ListSchedules(string owner, string? afterId = null, int limit = 100, CancellationToken cancellation = default);
    /// <summary>Existing instants return their original record across revisions. Unclaimed instants require the current revision.</summary>
    ScheduleClaimResult ClaimOccurrence(string owner, string scheduleId, long revision, DateTimeOffset scheduledUtc,
        string configurationFingerprint, CancellationToken cancellation = default);
    /// <summary>The same atomic claim, restricted to a due instant younger than the dispatch window.
    /// Window validation occurs under the write transaction and before commit; expiry rolls back.</summary>
    ScheduleClaimResult ClaimDueOccurrence(string owner, string scheduleId, long revision, DateTimeOffset scheduledUtc,
        string configurationFingerprint, CancellationToken cancellation = default);
    ScheduleOccurrence? GetOccurrence(string owner, string id, CancellationToken cancellation = default);
    /// <summary>Only pre-execution Claimed -> Skipped/Blocked/Interrupted transitions are available in Stage 2.</summary>
    ScheduleOccurrence TransitionOccurrence(string owner, string id, ScheduleOccurrenceState expected,
        ScheduleOccurrenceState target, ScheduleOccurrenceReason reason, CancellationToken cancellation = default);
    IReadOnlyList<ScheduleOccurrenceTransition> GetOccurrenceTransitions(string owner, string id, CancellationToken cancellation = default);
    /// <summary>Read-only, paginated inspection of unresolved state, including durable claims and Interrupted
    /// occurrences awaiting explicit future acknowledgement. Never repairs or replays.</summary>
    IReadOnlyList<ScheduleOccurrence> InspectScheduleRecovery(string owner, string? afterId = null, int limit = 100,
        CancellationToken cancellation = default);
}
