using System.Text.Json;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

public enum RecoveryAcknowledgementReason { OperatorReview, InvestigatingExternally, NoReplayRequested, LegacyOperatorAcknowledgement }
public sealed record RecoveryAcknowledgement(string OccurrenceId, string? Actor, string? RequestId, long ExpectedVersion,
    long AuditVersion, RecoveryAcknowledgementReason Reason, DateTimeOffset At);
public sealed record RecoveryReceipt(string Id, string Task, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int EntryCount);
public sealed record RecoveryNotificationStatus(string Status, long Count);
public sealed record ReservationEvidence(string EntryId, string? InfoHash, string? EndpointIdentity, long IdentityCount);
public sealed record ScheduleRecoveryItem(ScheduleOccurrence Occurrence, long Version, RecoveryAcknowledgement? Acknowledgement,
    RecoveryReceipt? Receipt, string? NotificationRegistrationState, IReadOnlyList<RecoveryNotificationStatus> NotificationStatuses, long ReservationCount,
    DateTimeOffset RecoveryAt, ScheduleOccurrenceReason? ReconciliationReason)
{
    public bool Active => Acknowledgement is null && Occurrence.State is ScheduleOccurrenceState.Claimed or ScheduleOccurrenceState.Running or ScheduleOccurrenceState.Interrupted or ScheduleOccurrenceState.ReconciliationRequired;
    public bool CanAcknowledge => Active && Occurrence.State is ScheduleOccurrenceState.Claimed or ScheduleOccurrenceState.Interrupted or ScheduleOccurrenceState.ReconciliationRequired;
}
public interface IScheduleRecoveryRepository
{
    IReadOnlyList<ScheduleRecoveryItem> ListActiveRecovery(string owner, string? afterId = null, int limit = 100, CancellationToken cancellation = default);
    ScheduleRecoveryItem? GetRecovery(string owner, string occurrenceId, CancellationToken cancellation = default);
    ScheduleRecoveryItem? GetExecutionRecovery(string owner, string executionId, CancellationToken cancellation = default);
    RecoveryAcknowledgement AcknowledgeRecovery(string owner, string occurrenceId, long expectedVersion, string requestId, RecoveryAcknowledgementReason reason, CancellationToken cancellation = default);
    IReadOnlyList<ScheduleOccurrenceTransition> ListRecoveryAudit(string owner, string occurrenceId, long afterSequence = 0, int limit = 100, CancellationToken cancellation = default);
    IReadOnlyList<ReservationEvidence> ListRecoveryReservations(string owner, string occurrenceId, string? afterEntryId = null, int limit = 100, CancellationToken cancellation = default);
}

public sealed partial class ExecutionHistoryStore : IScheduleRecoveryRepository
{
    private static void InitializeRecoverySchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var schema = ScheduleCommand(db, tx, """
            CREATE UNIQUE INDEX IF NOT EXISTS schedule_ack_binding ON schedule_occurrences(id,owner);
            CREATE INDEX IF NOT EXISTS schedule_unresolved_owner_id ON schedule_occurrences(owner,id)
                WHERE state IN ('Claimed','Running','Interrupted','ReconciliationRequired');
            CREATE INDEX IF NOT EXISTS reservation_execution_entry ON submission_reservations(execution_id,entry_id);
            CREATE TABLE IF NOT EXISTS schedule_recovery_acknowledgements(
                occurrence_id TEXT PRIMARY KEY NOT NULL, owner TEXT NOT NULL, actor TEXT, request_id TEXT,
                expected_sequence INTEGER NOT NULL CHECK(expected_sequence>=1 AND typeof(expected_sequence)='integer'),
                audit_sequence INTEGER NOT NULL CHECK(audit_sequence=expected_sequence+1 AND typeof(audit_sequence)='integer'),
                reason TEXT NOT NULL CHECK(reason IN ('OperatorReview','InvestigatingExternally','NoReplayRequested','LegacyOperatorAcknowledgement')),
                at_ticks INTEGER NOT NULL,
                FOREIGN KEY(occurrence_id,owner) REFERENCES schedule_occurrences(id,owner),
                FOREIGN KEY(occurrence_id,audit_sequence) REFERENCES schedule_transitions(occurrence_id,sequence),
                CHECK((reason='LegacyOperatorAcknowledgement' AND actor IS NULL AND request_id IS NULL)
                  OR (reason<>'LegacyOperatorAcknowledgement' AND actor=owner AND actor IS NOT NULL AND length(request_id)=32 AND request_id IS NOT NULL)));
            INSERT INTO schedule_recovery_acknowledgements
            SELECT o.id,o.owner,NULL,NULL,a.sequence-1,a.sequence,'LegacyOperatorAcknowledgement',a.at_ticks
            FROM schedule_occurrences o JOIN schedule_transitions a ON a.occurrence_id=o.id
            WHERE a.reason='OperatorAcknowledged' AND a.from_state=a.to_state
              AND NOT EXISTS(SELECT 1 FROM schedule_recovery_acknowledgements existing WHERE existing.occurrence_id=o.id)
              AND a.to_state IN ('Claimed','Interrupted','ReconciliationRequired')
              AND a.sequence=(SELECT MIN(t.sequence) FROM schedule_transitions t WHERE t.occurrence_id=o.id
                    AND t.reason='OperatorAcknowledged' AND t.from_state=t.to_state AND t.to_state IN ('Claimed','Interrupted','ReconciliationRequired'));
            """);
        schema.ExecuteNonQuery();
    }
    private static RecoveryAcknowledgement? ReadAcknowledgement(SqliteConnection db, SqliteTransaction? tx, string owner, string id)
    {
        using var read = ScheduleCommand(db, tx, "SELECT actor,request_id,expected_sequence,audit_sequence,reason,at_ticks FROM schedule_recovery_acknowledgements WHERE owner=@owner AND occurrence_id=@id", ("@owner", owner), ("@id", id));
        using var row = read.ExecuteReader();
        return row.Read() ? new(id, row.IsDBNull(0) ? null : row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.GetInt64(2), row.GetInt64(3), Enum.Parse<RecoveryAcknowledgementReason>(row.GetString(4)), ScheduleTime(row.GetInt64(5))) : null;
    }
    private static long OccurrenceVersion(SqliteConnection db, SqliteTransaction? tx, string id)
    {
        using var version = ScheduleCommand(db, tx, "SELECT COALESCE(MAX(sequence),0) FROM schedule_transitions WHERE occurrence_id=@id", ("@id", id));
        return (long)version.ExecuteScalar()!;
    }
    private static bool HasRecoveryAcknowledgement(SqliteConnection db, SqliteTransaction? tx, string owner, string id) => ReadAcknowledgement(db, tx, owner, id) is not null;

    public RecoveryAcknowledgement AcknowledgeRecovery(string owner, string occurrenceId, long expectedVersion, string requestId,
        RecoveryAcknowledgementReason reason, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (expectedVersion < 1 || requestId is not { Length: 32 } || !Guid.TryParseExact(requestId, "N", out var key) ||
            reason is not (RecoveryAcknowledgementReason.OperatorReview or RecoveryAcknowledgementReason.InvestigatingExternally or RecoveryAcknowledgementReason.NoReplayRequested))
            throw ScheduleError(ScheduleLedgerCodes.RecoveryRequestInvalid);
        requestId = key.ToString("N");
        using var lease = AcquireExecutionLease(); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: false);
        var occurrence = ReadOccurrence(db, tx, owner, occurrenceId) ?? throw ScheduleError(ScheduleLedgerCodes.OccurrenceNotFound);
        var existing = ReadAcknowledgement(db, tx, owner, occurrenceId);
        if (existing is not null)
        {
            if (existing.RequestId != requestId) throw ScheduleError(ScheduleLedgerCodes.RecoveryAlreadyAcknowledged);
            if (existing.ExpectedVersion != expectedVersion || existing.Reason != reason) throw ScheduleError(ScheduleLedgerCodes.RecoveryRequestConflict);
            cancellation.ThrowIfCancellationRequested(); return existing;
        }
        if (OccurrenceVersion(db, tx, occurrenceId) != expectedVersion) throw ScheduleError(ScheduleLedgerCodes.StateConflict);
        if (occurrence.State is not (ScheduleOccurrenceState.Claimed or ScheduleOccurrenceState.Interrupted or ScheduleOccurrenceState.ReconciliationRequired))
            throw ScheduleError(ScheduleLedgerCodes.TransitionNotAllowed);
        if (expectedVersion == long.MaxValue) throw ScheduleError(ScheduleLedgerCodes.RecoveryRequestInvalid);
        long now = ScheduleNow(occurrence.UpdatedAt.UtcTicks);
        InsertScheduleTransition(db, tx, occurrenceId, occurrence.State, occurrence.State, now, ScheduleOccurrenceReason.OperatorAcknowledged, occurrence.ExecutionId);
        var result = new RecoveryAcknowledgement(occurrenceId, owner, requestId, expectedVersion, expectedVersion + 1, reason, ScheduleTime(now));
        using (var insert = ScheduleCommand(db, tx, "INSERT INTO schedule_recovery_acknowledgements VALUES(@id,@owner,@owner,@request,@expected,@audit,@reason,@now)",
            ("@id", occurrenceId), ("@owner", owner), ("@request", requestId), ("@expected", expectedVersion), ("@audit", result.AuditVersion), ("@reason", reason.ToString()), ("@now", now))) insert.ExecuteNonQuery();
        cancellation.ThrowIfCancellationRequested(); tx.Commit(); return result;
    }

    private static string Status(string value) => value is "planned" or "running" or "completed" or "partial" or "failed" or "reconciliation-required" or "pending" or "in-progress" or "delivered" or "timed-out" or "skipped" or "unsupported" or "interrupted" or "registered" ? value : "unknown";
    private static ScheduleRecoveryItem ReadRecovery(SqliteConnection db, SqliteTransaction tx, ScheduleOccurrence occurrence)
    {
        RecoveryReceipt? receipt = null; string? registration = null;
        var notifications = new List<RecoveryNotificationStatus>(); long reservations = 0;
        if (occurrence.ExecutionId is { } executionId)
        {
            using (var read = ScheduleCommand(db, tx, "SELECT body FROM executions WHERE owner=@owner AND id=@id", ("@owner", occurrence.Owner), ("@id", executionId)))
            {
                if (read.ExecuteScalar() is string body)
                {
                    var execution = JsonSerializer.Deserialize<ExecutionRecord>(body) ?? throw new InvalidDataException();
                    receipt = new(execution.Id, occurrence.Task, Status(execution.Status), execution.StartedAt, execution.FinishedAt, execution.Entries.Length);
                }
            }
            if (receipt is not null)
            {
                using (var read = ScheduleCommand(db, tx, "SELECT state FROM notification_registrations WHERE owner=@owner AND execution_id=@id", ("@owner", occurrence.Owner), ("@id", executionId)))
                    if (read.ExecuteScalar() is string state) registration = Status(state);
                using (var read = ScheduleCommand(db, tx, """
                    SELECT CASE WHEN status IN ('pending','in-progress','delivered','failed','timed-out','skipped','unsupported','interrupted') THEN status ELSE 'unknown' END AS safe_status,count(*)
                    FROM notification_attempts WHERE owner=@owner AND execution_id=@id GROUP BY safe_status ORDER BY safe_status LIMIT 9
                    """, ("@owner", occurrence.Owner), ("@id", executionId)))
                using (var rows = read.ExecuteReader()) while (rows.Read()) notifications.Add(new(rows.GetString(0), rows.GetInt64(1)));
                using (var read = ScheduleCommand(db, tx, "SELECT (SELECT count(*) FROM submission_reservations WHERE execution_id=@id)+(SELECT count(*) FROM episode_proper_claims WHERE execution_id=@id)", ("@id", executionId))) reservations = (long)read.ExecuteScalar()!;
            }
        }
        DateTimeOffset recoveryAt = occurrence.UpdatedAt;
        ScheduleOccurrenceReason? recoveryReason = occurrence.Reason == ScheduleOccurrenceReason.OperatorAcknowledged ? null : occurrence.Reason;
        using (var read = ScheduleCommand(db, tx, "SELECT at_ticks,reason FROM schedule_transitions WHERE occurrence_id=@id AND (reason IS NULL OR reason<>'OperatorAcknowledged') ORDER BY sequence DESC LIMIT 1", ("@id", occurrence.Id)))
        using (var row = read.ExecuteReader()) if (row.Read()) { recoveryAt = ScheduleTime(row.GetInt64(0)); recoveryReason = row.IsDBNull(1) ? null : Enum.Parse<ScheduleOccurrenceReason>(row.GetString(1)); }
        return new(occurrence, OccurrenceVersion(db, tx, occurrence.Id), ReadAcknowledgement(db, tx, occurrence.Owner, occurrence.Id), receipt, registration, notifications, reservations, recoveryAt, recoveryReason);
    }
    public IReadOnlyList<ScheduleRecoveryItem> ListActiveRecovery(string owner, string? afterId = null, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: true);
        var occurrences = new List<ScheduleOccurrence>();
        using (var read = ScheduleCommand(db, tx, OccurrenceSelect + """
             WHERE owner=@owner AND id>@after AND state IN ('Claimed','Running','Interrupted','ReconciliationRequired')
             AND NOT EXISTS(SELECT 1 FROM schedule_recovery_acknowledgements a WHERE a.occurrence_id=schedule_occurrences.id)
             ORDER BY id LIMIT @limit
            """, ("@owner", owner), ("@after", afterId ?? ""), ("@limit", limit)))
        using (var rows = read.ExecuteReader()) while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); occurrences.Add(ReadOccurrenceRow(rows)); }
        var result = new List<ScheduleRecoveryItem>();
        foreach (var occurrence in occurrences) { cancellation.ThrowIfCancellationRequested(); result.Add(ReadRecovery(db, tx, occurrence)); }
        return result;
    }
    public ScheduleRecoveryItem? GetRecovery(string owner, string occurrenceId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: true);
        var occurrence = ReadOccurrence(db, tx, owner, occurrenceId); return occurrence is null ? null : ReadRecovery(db, tx, occurrence);
    }
    public ScheduleRecoveryItem? GetExecutionRecovery(string owner, string executionId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: true);
        ScheduleOccurrence? occurrence;
        using (var read = ScheduleCommand(db, tx, OccurrenceSelect + " WHERE owner=@owner AND execution_id=@id", ("@owner", owner), ("@id", executionId)))
        using (var rows = read.ExecuteReader()) occurrence = rows.Read() ? ReadOccurrenceRow(rows) : null;
        return occurrence is null ? null : ReadRecovery(db, tx, occurrence);
    }
    public IReadOnlyList<ScheduleOccurrenceTransition> ListRecoveryAudit(string owner, string occurrenceId, long afterSequence = 0, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); if (afterSequence < 0) throw ScheduleError(ScheduleLedgerCodes.PageLimitInvalid);
        using var db = OpenSchedule(); using var read = ScheduleCommand(db, null, """
            SELECT t.sequence,t.from_state,t.to_state,t.at_ticks,t.reason,t.execution_id FROM schedule_transitions t
            JOIN schedule_occurrences o ON o.id=t.occurrence_id WHERE o.owner=@owner AND o.id=@id AND t.sequence>@after ORDER BY t.sequence LIMIT @limit
            """, ("@owner", owner), ("@id", occurrenceId), ("@after", afterSequence), ("@limit", limit));
        using var rows = read.ExecuteReader(); var result = new List<ScheduleOccurrenceTransition>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(new(rows.GetInt64(0), rows.IsDBNull(1) ? null : Enum.Parse<ScheduleOccurrenceState>(rows.GetString(1)), Enum.Parse<ScheduleOccurrenceState>(rows.GetString(2)),
            ScheduleTime(rows.GetInt64(3)), rows.IsDBNull(4) ? null : Enum.Parse<ScheduleOccurrenceReason>(rows.GetString(4)), rows.IsDBNull(5) ? null : rows.GetString(5))); } return result;
    }
    public IReadOnlyList<ReservationEvidence> ListRecoveryReservations(string owner, string occurrenceId, string? afterEntryId = null, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, """
            SELECT r.entry_id, CASE WHEN count(DISTINCT r.hash)=1 THEN MIN(r.hash) END,
                CASE WHEN count(DISTINCT r.endpoint)=1 THEN MIN(r.endpoint) END,count(*)
            FROM (SELECT identity,execution_id,entry_id,hash,endpoint FROM submission_reservations
                UNION ALL SELECT c.identity,c.execution_id,c.entry_id,i.hash,i.endpoint FROM episode_proper_claims c
                    JOIN submission_intents i ON i.execution_id=c.execution_id AND i.entry_id=c.entry_id) r
            JOIN executions e ON e.id=r.execution_id
            JOIN schedule_occurrences o ON o.execution_id=e.id AND o.owner=e.owner
            WHERE o.owner=@owner AND o.id=@id AND r.entry_id>@after GROUP BY r.entry_id ORDER BY r.entry_id LIMIT @limit
            """, ("@owner", owner), ("@id", occurrenceId), ("@after", afterEntryId ?? ""), ("@limit", limit));
        using var rows = read.ExecuteReader(); var result = new List<ReservationEvidence>();
        static string? Digest(SqliteDataReader row, int index, int length) => !row.IsDBNull(index) && row.GetString(index) is { } value && value.Length == length && value.All(char.IsAsciiHexDigit) ? value : null;
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(new(rows.GetString(0), Digest(rows, 1, 40), Digest(rows, 2, 64), rows.GetInt64(3))); } return result;
    }
}
