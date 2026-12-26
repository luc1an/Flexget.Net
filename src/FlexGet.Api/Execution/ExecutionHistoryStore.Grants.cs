using System.Text.Json;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

public sealed partial class ExecutionHistoryStore : IScheduleGrantRepository
{
    private static void InitializeGrantSchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var schema = ScheduleCommand(db, tx, """
            CREATE UNIQUE INDEX IF NOT EXISTS schedule_grant_binding ON schedule_definitions(id,owner,task);
            CREATE TABLE IF NOT EXISTS schedule_grants(
                id TEXT PRIMARY KEY NOT NULL, schedule_id TEXT NOT NULL, owner TEXT NOT NULL, task TEXT NOT NULL,
                revision INTEGER NOT NULL, fingerprint TEXT NOT NULL CHECK(length(fingerprint)=64 AND fingerprint NOT GLOB '*[^0-9a-f]*'),
                state TEXT NOT NULL CHECK(state IN ('Active','Revoked','Invalidated')),
                created_ticks INTEGER NOT NULL, updated_ticks INTEGER NOT NULL, ended_ticks INTEGER,
                FOREIGN KEY(schedule_id,revision) REFERENCES schedule_revisions(schedule_id,revision),
                FOREIGN KEY(schedule_id,owner,task) REFERENCES schedule_definitions(id,owner,task),
                CHECK((state='Active' AND ended_ticks IS NULL) OR (state<>'Active' AND ended_ticks IS NOT NULL)));
            CREATE UNIQUE INDEX IF NOT EXISTS schedule_one_active_grant ON schedule_grants(schedule_id) WHERE state='Active';
            CREATE INDEX IF NOT EXISTS schedule_grant_owner ON schedule_grants(owner,schedule_id,id);
            CREATE TABLE IF NOT EXISTS schedule_grant_transitions(
                schedule_id TEXT NOT NULL REFERENCES schedule_definitions(id), sequence INTEGER NOT NULL CHECK(sequence>=1 AND typeof(sequence)='integer'),
                grant_id TEXT NOT NULL REFERENCES schedule_grants(id), from_state TEXT CHECK(from_state IN ('Active','Revoked','Invalidated')),
                to_state TEXT NOT NULL CHECK(to_state IN ('Active','Revoked','Invalidated')),
                reason TEXT NOT NULL CHECK(reason IN ('ExplicitGrant','ExplicitRevocation','ScheduleChanged','ScheduleDeleted')),
                actor TEXT NOT NULL, at_ticks INTEGER NOT NULL, PRIMARY KEY(schedule_id,sequence));
            CREATE TABLE IF NOT EXISTS schedule_execution_authorizations(
                execution_id TEXT PRIMARY KEY NOT NULL REFERENCES executions(id),
                grant_id TEXT NOT NULL REFERENCES schedule_grants(id), admitted_ticks INTEGER NOT NULL);
            """);
        schema.ExecuteNonQuery();
    }

    private const string GrantSelect = "SELECT id,schedule_id,owner,task,revision,fingerprint,state,created_ticks,updated_ticks,ended_ticks FROM schedule_grants";
    private static ScheduleGrant ReadGrantRow(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
        row.GetInt64(4), row.GetString(5), Enum.Parse<ScheduleGrantState>(row.GetString(6)), ScheduleTime(row.GetInt64(7)),
        ScheduleTime(row.GetInt64(8)), row.IsDBNull(9) ? null : ScheduleTime(row.GetInt64(9)));
    private static ScheduleGrant? ReadGrant(SqliteConnection db, SqliteTransaction? tx, string owner, string scheduleId, string? id = null)
    {
        using var read = ScheduleCommand(db, tx, GrantSelect + " WHERE owner=@owner AND schedule_id=@schedule AND " + (id is null ? "state='Active'" : "id=@id"),
            ("@owner", owner), ("@schedule", scheduleId), ("@id", id));
        using var rows = read.ExecuteReader();
        return rows.Read() ? ReadGrantRow(rows) : null;
    }
    private static long AuthorizationVersion(SqliteConnection db, SqliteTransaction? tx, string id)
    {
        using var read = ScheduleCommand(db, tx, "SELECT COALESCE(MAX(sequence),0) FROM schedule_grant_transitions WHERE schedule_id=@id", ("@id", id));
        return (long)read.ExecuteScalar()!;
    }
    private static void InsertGrantTransition(SqliteConnection db, SqliteTransaction tx, ScheduleGrant grant,
        ScheduleGrantState? from, ScheduleGrantReason reason, long now)
    {
        using var audit = ScheduleCommand(db, tx, """
            INSERT INTO schedule_grant_transitions
            SELECT @schedule,COALESCE(MAX(sequence),0)+1,@id,@from,@to,@reason,@actor,@now
            FROM schedule_grant_transitions WHERE schedule_id=@schedule
            """, ("@schedule", grant.ScheduleId), ("@id", grant.Id), ("@from", from?.ToString()), ("@to", grant.State.ToString()),
            ("@reason", reason.ToString()), ("@actor", grant.Owner), ("@now", now));
        audit.ExecuteNonQuery();
    }
    private ScheduleGrant EndGrant(SqliteConnection db, SqliteTransaction tx, ScheduleGrant previous, ScheduleGrantState target, ScheduleGrantReason reason)
    {
        long now = GrantNow(db, tx, previous.ScheduleId, previous.UpdatedAt.UtcTicks);
        using var update = ScheduleCommand(db, tx, "UPDATE schedule_grants SET state=@state,updated_ticks=@now,ended_ticks=@now WHERE id=@id AND owner=@owner",
            ("@state", target.ToString()), ("@now", now), ("@id", previous.Id), ("@owner", previous.Owner));
        update.ExecuteNonQuery();
        var result = previous with { State = target, UpdatedAt = ScheduleTime(now), EndedAt = ScheduleTime(now) };
        InsertGrantTransition(db, tx, result, previous.State, reason, now);
        return result;
    }
    private long GrantNow(SqliteConnection db, SqliteTransaction tx, string scheduleId, long minimum)
    {
        using var read = ScheduleCommand(db, tx, "SELECT COALESCE(MAX(at_ticks),0) FROM schedule_grant_transitions WHERE schedule_id=@id", ("@id", scheduleId));
        return ScheduleNow(Math.Max(minimum, (long)read.ExecuteScalar()!));
    }
    private void InvalidateStandingGrant(SqliteConnection db, SqliteTransaction tx, string owner, string id, bool deleted)
    {
        var active = ReadGrant(db, tx, owner, id);
        if (active is not null) EndGrant(db, tx, active, ScheduleGrantState.Invalidated,
            deleted ? ScheduleGrantReason.ScheduleDeleted : ScheduleGrantReason.ScheduleChanged);
    }

    public ScheduleAuthority GetScheduleAuthority(string owner, string scheduleId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: true);
        _ = ReadSchedule(db, tx, owner, scheduleId) ?? throw ScheduleError(ScheduleLedgerCodes.NotFound);
        using var last = ScheduleCommand(db, tx, "SELECT to_state FROM schedule_grant_transitions WHERE schedule_id=@id ORDER BY sequence DESC LIMIT 1", ("@id", scheduleId));
        var state = last.ExecuteScalar() as string;
        return new(AuthorizationVersion(db, tx, scheduleId), ReadGrant(db, tx, owner, scheduleId), state is null ? null : Enum.Parse<ScheduleGrantState>(state));
    }
    public ScheduleGrant CreateScheduleGrant(string owner, string scheduleId, long expectedRevision, string fingerprint,
        long expectedAuthorizationVersion, string requestId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidateFingerprint(fingerprint);
        if (!Guid.TryParseExact(requestId, "N", out _) || expectedAuthorizationVersion < 0) throw ScheduleError(ScheduleLedgerCodes.GrantRequestInvalid);
        using var lease = AcquireExecutionLease(); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: false);
        var schedule = ReadSchedule(db, tx, owner, scheduleId) ?? throw ScheduleError(ScheduleLedgerCodes.NotFound);
        string id = "grant-" + Identity(JsonSerializer.Serialize(new[] { owner, scheduleId, requestId }));
        var previous = ReadGrant(db, tx, owner, scheduleId, id);
        if (previous is not null)
        {
            if (previous.Revision != expectedRevision || previous.ConfigurationFingerprint != fingerprint) throw ScheduleError(ScheduleLedgerCodes.GrantRequestConflict);
            cancellation.ThrowIfCancellationRequested(); return previous; // A retry can never resurrect revoked/invalidated authority.
        }
        CheckScheduleRevision(schedule, expectedRevision);
        if (!schedule.Definition.Enabled) throw ScheduleError(ScheduleLedgerCodes.GrantDisabled);
        if (schedule.ConfigurationFingerprint != fingerprint) throw ScheduleError(ScheduleLedgerCodes.GrantFingerprintConflict);
        if (AuthorizationVersion(db, tx, scheduleId) != expectedAuthorizationVersion) throw ScheduleError(ScheduleLedgerCodes.GrantVersionConflict);
        if (ReadGrant(db, tx, owner, scheduleId) is not null) throw ScheduleError(ScheduleLedgerCodes.GrantAlreadyActive);
        long now = GrantNow(db, tx, scheduleId, schedule.ModifiedAt.UtcTicks);
        var grant = new ScheduleGrant(id, scheduleId, owner, schedule.Definition.Task, expectedRevision, fingerprint, ScheduleGrantState.Active, ScheduleTime(now), ScheduleTime(now), null);
        using (var insert = ScheduleCommand(db, tx, "INSERT INTO schedule_grants VALUES(@id,@schedule,@owner,@task,@revision,@fingerprint,'Active',@now,@now,NULL)",
            ("@id", id), ("@schedule", scheduleId), ("@owner", owner), ("@task", grant.Task), ("@revision", expectedRevision), ("@fingerprint", fingerprint), ("@now", now))) insert.ExecuteNonQuery();
        InsertGrantTransition(db, tx, grant, null, ScheduleGrantReason.ExplicitGrant, now);
        cancellation.ThrowIfCancellationRequested(); tx.Commit(); return grant;
    }
    public ScheduleGrant RevokeScheduleGrant(string owner, string scheduleId, string grantId, long expectedAuthorizationVersion, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); using var lease = AcquireExecutionLease(); using var db = OpenSchedule(); using var tx = db.BeginTransaction(deferred: false);
        _ = ReadSchedule(db, tx, owner, scheduleId) ?? throw ScheduleError(ScheduleLedgerCodes.NotFound);
        var grant = ReadGrant(db, tx, owner, scheduleId, grantId) ?? throw ScheduleError(ScheduleLedgerCodes.GrantNotFound);
        if (grant.State != ScheduleGrantState.Active) { cancellation.ThrowIfCancellationRequested(); return grant; }
        if (AuthorizationVersion(db, tx, scheduleId) != expectedAuthorizationVersion) throw ScheduleError(ScheduleLedgerCodes.GrantVersionConflict);
        var result = EndGrant(db, tx, grant, ScheduleGrantState.Revoked, ScheduleGrantReason.ExplicitRevocation);
        cancellation.ThrowIfCancellationRequested(); tx.Commit(); return result;
    }
    private static bool HasStandingGrant(SqliteConnection db, SqliteTransaction? tx, string owner, ScheduleOccurrence occurrence)
    {
        using var check = ScheduleCommand(db, tx, """
            SELECT 1 FROM schedule_grants g
            JOIN schedule_definitions d ON d.id=g.schedule_id AND d.owner=g.owner AND d.task=g.task AND d.revision=g.revision
            JOIN schedule_revisions r ON r.schedule_id=d.id AND r.revision=d.revision AND r.fingerprint=g.fingerprint
            WHERE g.owner=@owner AND g.schedule_id=@id AND g.task=@task AND g.revision=@revision
              AND g.fingerprint=@fingerprint AND g.state='Active' AND d.deleted_ticks IS NULL AND r.enabled=1
            """, ("@owner", owner), ("@id", occurrence.ScheduleId), ("@task", occurrence.Task), ("@revision", occurrence.Revision), ("@fingerprint", occurrence.ConfigurationFingerprint));
        return occurrence.Owner == owner && check.ExecuteScalar() is not null;
    }
    public bool HasStandingGrant(string owner, ScheduleOccurrence occurrence, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); using var db = OpenSchedule(); return HasStandingGrant(db, null, owner, occurrence);
    }
    public IReadOnlyList<ScheduleGrant> ListScheduleGrants(string owner, string scheduleId, string? afterId = null, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, GrantSelect + " WHERE owner=@owner AND schedule_id=@schedule AND id>@after ORDER BY id LIMIT @limit",
            ("@owner", owner), ("@schedule", scheduleId), ("@after", afterId ?? ""), ("@limit", limit));
        using var rows = read.ExecuteReader(); var result = new List<ScheduleGrant>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(ReadGrantRow(rows)); } return result;
    }
    public IReadOnlyList<ScheduleGrantTransition> ListGrantTransitions(string owner, string scheduleId, long afterSequence = 0, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); if (afterSequence < 0) throw ScheduleError(ScheduleLedgerCodes.PageLimitInvalid); using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, """
            SELECT a.sequence,a.grant_id,a.from_state,a.to_state,a.reason,a.actor,a.at_ticks FROM schedule_grant_transitions a
            JOIN schedule_definitions d ON d.id=a.schedule_id WHERE d.owner=@owner AND d.id=@id AND a.sequence>@after ORDER BY a.sequence LIMIT @limit
            """, ("@owner", owner), ("@id", scheduleId), ("@after", afterSequence), ("@limit", limit));
        using var rows = read.ExecuteReader(); var result = new List<ScheduleGrantTransition>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(new(rows.GetInt64(0), rows.GetString(1), rows.IsDBNull(2) ? null : Enum.Parse<ScheduleGrantState>(rows.GetString(2)),
            Enum.Parse<ScheduleGrantState>(rows.GetString(3)), Enum.Parse<ScheduleGrantReason>(rows.GetString(4)), rows.GetString(5), ScheduleTime(rows.GetInt64(6)))); } return result;
    }
    public IReadOnlyList<StoredSchedule> ListScheduleRevisions(string owner, string scheduleId, long afterRevision = 0, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); if (afterRevision < 0) throw ScheduleError(ScheduleLedgerCodes.PageLimitInvalid); using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, ScheduleSelect + " WHERE d.owner=@owner AND d.id=@id AND r.revision>@after ORDER BY r.revision LIMIT @limit",
            ("@owner", owner), ("@id", scheduleId), ("@after", afterRevision), ("@limit", limit));
        using var rows = read.ExecuteReader(); var result = new List<StoredSchedule>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(ReadScheduleRow(rows)); } return result;
    }
    public IReadOnlyList<ScheduleOccurrence> ListScheduleOccurrences(string owner, string scheduleId, string? afterId = null, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); ValidatePage(limit); using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, OccurrenceSelect + " WHERE owner=@owner AND schedule_id=@id AND id>@after ORDER BY id LIMIT @limit",
            ("@owner", owner), ("@id", scheduleId), ("@after", afterId ?? ""), ("@limit", limit));
        using var rows = read.ExecuteReader(); var result = new List<ScheduleOccurrence>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(ReadOccurrenceRow(rows)); } return result;
    }
    public string? GetOccurrenceGrantId(string owner, string scheduleId, string occurrenceId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, """
            SELECT a.grant_id FROM schedule_execution_authorizations a JOIN schedule_occurrences o ON o.execution_id=a.execution_id
            WHERE o.owner=@owner AND o.schedule_id=@schedule AND o.id=@id
            """, ("@owner", owner), ("@schedule", scheduleId), ("@id", occurrenceId));
        return read.ExecuteScalar() as string;
    }
}
