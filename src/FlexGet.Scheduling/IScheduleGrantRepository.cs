namespace FlexGet.Scheduling;

public enum ScheduleGrantState { Active, Revoked, Invalidated }
public enum ScheduleGrantReason { ExplicitGrant, ExplicitRevocation, ScheduleChanged, ScheduleDeleted }
public sealed record ScheduleGrant(string Id, string ScheduleId, string Owner, string Task, long Revision,
    string ConfigurationFingerprint, ScheduleGrantState State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? EndedAt);
public sealed record ScheduleGrantTransition(long Sequence, string GrantId, ScheduleGrantState? From,
    ScheduleGrantState To, ScheduleGrantReason Reason, string Actor, DateTimeOffset At);
public sealed record ScheduleAuthority(long Version, ScheduleGrant? ActiveGrant, ScheduleGrantState? LastState = null);

/// <summary>Owner-scoped standing consent. Version is the schedule's authorization audit sequence.
/// A request ID is an idempotency key, never a new grant after revocation.</summary>
public interface IScheduleGrantRepository
{
    ScheduleAuthority GetScheduleAuthority(string owner, string scheduleId, CancellationToken cancellation = default);
    ScheduleGrant CreateScheduleGrant(string owner, string scheduleId, long expectedRevision, string fingerprint,
        long expectedAuthorizationVersion, string requestId, CancellationToken cancellation = default);
    ScheduleGrant RevokeScheduleGrant(string owner, string scheduleId, string grantId, long expectedAuthorizationVersion, CancellationToken cancellation = default);
    IReadOnlyList<ScheduleGrant> ListScheduleGrants(string owner, string scheduleId, string? afterId = null, int limit = 100, CancellationToken cancellation = default);
    IReadOnlyList<ScheduleGrantTransition> ListGrantTransitions(string owner, string scheduleId, long afterSequence = 0, int limit = 100, CancellationToken cancellation = default);
    bool HasStandingGrant(string owner, ScheduleOccurrence occurrence, CancellationToken cancellation = default);
    IReadOnlyList<StoredSchedule> ListScheduleRevisions(string owner, string scheduleId, long afterRevision = 0, int limit = 100, CancellationToken cancellation = default);
    IReadOnlyList<ScheduleOccurrence> ListScheduleOccurrences(string owner, string scheduleId, string? afterId = null, int limit = 100, CancellationToken cancellation = default);
    string? GetOccurrenceGrantId(string owner, string scheduleId, string occurrenceId, CancellationToken cancellation = default);
}
