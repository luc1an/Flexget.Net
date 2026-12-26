using System.Globalization;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

public sealed partial class ExecutionHistoryStore
{
    private const long ScheduleSchemaVersion = 4;
    private readonly TimeProvider scheduleClock;
    private static readonly IScheduleEvaluator ScheduleValidation = new ScheduleEvaluator();

    // These tables share both the OS ownership handle and the SQLite transaction domain of receipts.
    // Do not move them to another file: Stage 3 requires a single receipt/occurrence transaction.
    private static void InitializeScheduleSchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = db.CreateCommand();
        schema.Transaction = tx;
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS schedule_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL);
            INSERT OR IGNORE INTO schedule_schema VALUES(1,4);
            """;
        schema.ExecuteNonQuery();
        schema.CommandText = "SELECT version FROM schedule_schema WHERE id=1";
        long version = Convert.ToInt64(schema.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version is not (1 or 2 or 3 or ScheduleSchemaVersion))
            throw new InvalidDataException("Unsupported native schedule schema version.");
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS schedule_definitions(
                id TEXT PRIMARY KEY NOT NULL, owner TEXT NOT NULL, task TEXT NOT NULL,
                revision INTEGER NOT NULL CHECK(revision>=1), created_ticks INTEGER NOT NULL,
                modified_ticks INTEGER NOT NULL, deleted_ticks INTEGER);
            CREATE UNIQUE INDEX IF NOT EXISTS schedule_active_task ON schedule_definitions(owner,task) WHERE deleted_ticks IS NULL;
            CREATE INDEX IF NOT EXISTS schedule_owner ON schedule_definitions(owner,id);
            CREATE TABLE IF NOT EXISTS schedule_revisions(
                schedule_id TEXT NOT NULL REFERENCES schedule_definitions(id), revision INTEGER NOT NULL CHECK(revision>=1),
                enabled INTEGER NOT NULL CHECK(enabled IN (0,1)), trigger_kind TEXT NOT NULL CHECK(trigger_kind IN ('interval','cron')),
                interval_seconds INTEGER, anchor_ticks INTEGER, cron_expression TEXT, timezone_id TEXT,
                fingerprint TEXT NOT NULL CHECK(length(fingerprint)=64), modified_ticks INTEGER NOT NULL, deleted_ticks INTEGER,
                PRIMARY KEY(schedule_id,revision),
                CHECK((trigger_kind='interval' AND interval_seconds IS NOT NULL AND interval_seconds>=60 AND interval_seconds<=315537897599 AND anchor_ticks IS NOT NULL
                    AND cron_expression IS NULL AND timezone_id IS NULL)
                    OR (trigger_kind='cron' AND interval_seconds IS NULL AND anchor_ticks IS NULL AND cron_expression IS NOT NULL AND timezone_id IS NOT NULL)));
            CREATE TABLE IF NOT EXISTS schedule_occurrences(
                id TEXT PRIMARY KEY NOT NULL, schedule_id TEXT NOT NULL, revision INTEGER NOT NULL,
                scheduled_ticks INTEGER NOT NULL CHECK(scheduled_ticks>=0 AND scheduled_ticks<=3155378975999999999),
                owner TEXT NOT NULL, task TEXT NOT NULL, fingerprint TEXT NOT NULL CHECK(length(fingerprint)=64),
                state TEXT NOT NULL CHECK(state IN ('Claimed','Running','Finished','Skipped','Blocked','Interrupted','ReconciliationRequired')),
                claimed_ticks INTEGER NOT NULL, updated_ticks INTEGER NOT NULL, execution_id TEXT UNIQUE REFERENCES executions(id), reason TEXT,
                CHECK(state NOT IN ('Running','Finished','ReconciliationRequired') OR execution_id IS NOT NULL),
                FOREIGN KEY(schedule_id,revision) REFERENCES schedule_revisions(schedule_id,revision));
            CREATE INDEX IF NOT EXISTS schedule_recovery ON schedule_occurrences(owner,state,id);
            CREATE TABLE IF NOT EXISTS schedule_transitions(
                occurrence_id TEXT NOT NULL REFERENCES schedule_occurrences(id), sequence INTEGER NOT NULL,
                from_state TEXT, to_state TEXT NOT NULL, at_ticks INTEGER NOT NULL, reason TEXT, execution_id TEXT,
                PRIMARY KEY(occurrence_id,sequence));
            """;
        schema.ExecuteNonQuery();
        // Never delete/coalesce conflicting historical outcomes: their execution evidence may differ.
        schema.CommandText = "SELECT 1 FROM schedule_occurrences GROUP BY schedule_id,scheduled_ticks HAVING count(*)>1 LIMIT 1";
        if (schema.ExecuteScalar() is not null) throw ScheduleError(ScheduleLedgerCodes.OccurrenceIdentityConflict);
        schema.CommandText = """
            CREATE UNIQUE INDEX IF NOT EXISTS schedule_occurrence_instant ON schedule_occurrences(schedule_id,scheduled_ticks);
            """;
        schema.ExecuteNonQuery();
        InitializeGrantSchema(db, tx);
        InitializeRecoverySchema(db, tx);
        schema.CommandText = "UPDATE schedule_schema SET version=4 WHERE id=1";
        schema.ExecuteNonQuery();
        tx.Commit();
    }

    private SqliteConnection OpenSchedule()
    {
        var db = Open();
        try
        {
            db.DefaultTimeout = 5;
            RequireScheduleSchema(db);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    // Preserve read-only M4/M6 receipt access to pre-Stage-2 ledgers. Only scheduling operations
    // require this schema, and readers must never try to upgrade it.
    private static void RequireScheduleSchema(SqliteConnection db)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='schedule_schema'";
        if ((long)check.ExecuteScalar()! == 0) throw ScheduleError(ScheduleLedgerCodes.SchemaUpgradeRequired);
        check.CommandText = "SELECT version FROM schedule_schema WHERE id=1";
        object? value = check.ExecuteScalar();
        if (value is null || Convert.ToInt64(value, CultureInfo.InvariantCulture) < ScheduleSchemaVersion)
            throw ScheduleError(ScheduleLedgerCodes.SchemaUpgradeRequired);
        if (Convert.ToInt64(value, CultureInfo.InvariantCulture) != ScheduleSchemaVersion)
            throw ScheduleError(ScheduleLedgerCodes.SchemaUnsupported);
    }

    private static SqliteCommand ScheduleCommand(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static ScheduleLedgerException ScheduleError(string code) => new(code);
    private static DateTimeOffset ScheduleTime(long ticks) => new(ticks, TimeSpan.Zero);
    private long ScheduleNow(long minimum = 0) => Math.Max(scheduleClock.GetUtcNow().UtcTicks, minimum);
    private static void ValidateFingerprint(string fingerprint)
    {
        if (fingerprint is not { Length: 64 } || fingerprint.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw ScheduleError(ScheduleLedgerCodes.FingerprintInvalid);
    }
    private static void ValidateSchedule(ScheduleDefinition definition, string fingerprint)
    {
        if (!ScheduleValidation.Validate(definition).IsValid || definition.Revision < 1)
            throw ScheduleError(ScheduleLedgerCodes.DefinitionInvalid);
        ValidateFingerprint(fingerprint);
    }
    private static void ValidatePage(int limit)
    {
        if (limit is < 1 or > 100) throw ScheduleError(ScheduleLedgerCodes.PageLimitInvalid);
    }

    public StoredSchedule CreateSchedule(ScheduleDefinition definition, string configurationFingerprint, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateSchedule(definition, configurationFingerprint);
        if (definition.Revision != 1) throw ScheduleError(ScheduleLedgerCodes.RevisionInvalid);
        using var mutation = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        using (var check = ScheduleCommand(db, tx,
            "SELECT COUNT(*) FROM schedule_definitions WHERE id=@id OR (owner=@owner AND task=@task AND deleted_ticks IS NULL)",
            ("@id", definition.Id), ("@owner", definition.Owner), ("@task", definition.Task)))
            if ((long)check.ExecuteScalar()! != 0) throw ScheduleError(ScheduleLedgerCodes.AlreadyExists);
        long now = ScheduleNow();
        using (var insert = ScheduleCommand(db, tx,
            "INSERT INTO schedule_definitions VALUES(@id,@owner,@task,1,@now,@now,NULL)",
            ("@id", definition.Id), ("@owner", definition.Owner), ("@task", definition.Task), ("@now", now))) insert.ExecuteNonQuery();
        InsertScheduleRevision(db, tx, definition, configurationFingerprint, now, null);
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return new(definition, configurationFingerprint, ScheduleTime(now), ScheduleTime(now), null);
    }

    public StoredSchedule UpdateSchedule(ScheduleDefinition definition, string configurationFingerprint, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateSchedule(definition, configurationFingerprint);
        using var mutation = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        var previous = ReadSchedule(db, tx, definition.Owner, definition.Id) ?? throw ScheduleError(ScheduleLedgerCodes.NotFound);
        CheckScheduleRevision(previous, definition.Revision);
        if (previous.Definition.Task != definition.Task) throw ScheduleError(ScheduleLedgerCodes.IdentityImmutable);
        // Python keeps an unchanged configured job; preserve anchor/phase and revision on a no-op.
        if (previous.Definition == definition && previous.ConfigurationFingerprint == configurationFingerprint)
        {
            cancellation.ThrowIfCancellationRequested();
            tx.Commit();
            return previous;
        }
        if (definition.Revision == long.MaxValue) throw ScheduleError(ScheduleLedgerCodes.RevisionOverflow);
        var next = definition with { Revision = definition.Revision + 1 };
        long now = ScheduleNow(previous.ModifiedAt.UtcTicks);
        WriteScheduleUpdate(db, tx, next, configurationFingerprint, now, null);
        InvalidateStandingGrant(db, tx, definition.Owner, definition.Id, false);
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return new(next, configurationFingerprint, previous.CreatedAt, ScheduleTime(now), null);
    }

    public StoredSchedule DeleteSchedule(string owner, string id, long expectedRevision, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var mutation = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        var previous = ReadSchedule(db, tx, owner, id) ?? throw ScheduleError(ScheduleLedgerCodes.NotFound);
        CheckScheduleRevision(previous, expectedRevision);
        if (expectedRevision == long.MaxValue) throw ScheduleError(ScheduleLedgerCodes.RevisionOverflow);
        var next = previous.Definition with { Revision = expectedRevision + 1, Enabled = false };
        long now = ScheduleNow(previous.ModifiedAt.UtcTicks);
        WriteScheduleUpdate(db, tx, next, previous.ConfigurationFingerprint, now, now);
        InvalidateStandingGrant(db, tx, owner, id, true);
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return new(next, previous.ConfigurationFingerprint, previous.CreatedAt, ScheduleTime(now), ScheduleTime(now));
    }

    private static void CheckScheduleRevision(StoredSchedule previous, long expected)
    {
        if (previous.Definition.Revision != expected) throw ScheduleError(ScheduleLedgerCodes.RevisionConflict);
        if (previous.DeletedAt is not null) throw ScheduleError(ScheduleLedgerCodes.Deleted);
    }
    private static void WriteScheduleUpdate(SqliteConnection db, SqliteTransaction tx, ScheduleDefinition next,
        string fingerprint, long now, long? deleted)
    {
        InsertScheduleRevision(db, tx, next, fingerprint, now, deleted);
        using var update = ScheduleCommand(db, tx,
            "UPDATE schedule_definitions SET revision=@revision,modified_ticks=@now,deleted_ticks=@deleted WHERE id=@id",
            ("@revision", next.Revision), ("@now", now), ("@deleted", deleted), ("@id", next.Id));
        if (update.ExecuteNonQuery() != 1) throw ScheduleError(ScheduleLedgerCodes.NotFound);
    }
    private static void InsertScheduleRevision(SqliteConnection db, SqliteTransaction tx, ScheduleDefinition definition,
        string fingerprint, long now, long? deleted)
    {
        var interval = definition.Trigger as IntervalTrigger;
        var cron = definition.Trigger as CronTrigger;
        using var insert = ScheduleCommand(db, tx,
            "INSERT INTO schedule_revisions VALUES(@id,@revision,@enabled,@kind,@seconds,@anchor,@expression,@zone,@fingerprint,@now,@deleted)",
            ("@id", definition.Id), ("@revision", definition.Revision), ("@enabled", definition.Enabled ? 1 : 0),
            ("@kind", interval is null ? "cron" : "interval"), ("@seconds", interval?.IntervalSeconds), ("@anchor", interval?.AnchorUtc.UtcTicks),
            ("@expression", cron?.Expression), ("@zone", cron?.TimeZoneId), ("@fingerprint", fingerprint), ("@now", now), ("@deleted", deleted));
        insert.ExecuteNonQuery();
    }

    private const string ScheduleSelect = """
        SELECT d.id,d.owner,d.task,r.revision,r.enabled,r.trigger_kind,r.interval_seconds,r.anchor_ticks,
            r.cron_expression,r.timezone_id,r.fingerprint,d.created_ticks,r.modified_ticks,r.deleted_ticks
        FROM schedule_definitions d JOIN schedule_revisions r ON d.id=r.schedule_id
        """;
    private static StoredSchedule? ReadSchedule(SqliteConnection db, SqliteTransaction? tx, string owner, string id, long? revision = null)
    {
        using var read = ScheduleCommand(db, tx, ScheduleSelect +
            " WHERE d.owner=@owner AND d.id=@id AND r.revision=" + (revision.HasValue ? "@revision" : "d.revision"),
            ("@owner", owner), ("@id", id), ("@revision", revision));
        using var row = read.ExecuteReader();
        return row.Read() ? ReadScheduleRow(row) : null;
    }
    private static StoredSchedule ReadScheduleRow(SqliteDataReader row)
    {
        ScheduleTrigger trigger = row.GetString(5) switch
        {
            "interval" => new IntervalTrigger(row.GetInt64(6), ScheduleTime(row.GetInt64(7))),
            "cron" => new CronTrigger(row.GetString(8), row.GetString(9)),
            _ => throw new InvalidDataException("Invalid native schedule trigger.")
        };
        return new(new(row.GetString(0), row.GetString(2), row.GetString(1), row.GetBoolean(4), row.GetInt64(3), trigger),
            row.GetString(10), ScheduleTime(row.GetInt64(11)), ScheduleTime(row.GetInt64(12)), row.IsDBNull(13) ? null : ScheduleTime(row.GetInt64(13)));
    }

    public StoredSchedule? GetSchedule(string owner, string id, bool includeDeleted = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = OpenSchedule();
        var result = ReadSchedule(db, null, owner, id);
        return !includeDeleted && result?.DeletedAt is not null ? null : result;
    }
    public StoredSchedule? GetScheduleRevision(string owner, string id, long revision, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = OpenSchedule();
        return ReadSchedule(db, null, owner, id, revision);
    }
    public IReadOnlyList<StoredSchedule> ListSchedules(string owner, string? afterId = null, int limit = 100, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidatePage(limit);
        using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, ScheduleSelect +
            " WHERE d.owner=@owner AND d.deleted_ticks IS NULL AND r.revision=d.revision AND d.id>@after ORDER BY d.id LIMIT @limit",
            ("@owner", owner), ("@after", afterId ?? ""), ("@limit", limit));
        using var rows = read.ExecuteReader();
        var result = new List<StoredSchedule>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(ReadScheduleRow(rows)); }
        return result;
    }

    public ScheduleClaimResult ClaimOccurrence(string owner, string scheduleId, long revision, DateTimeOffset scheduledUtc,
        string configurationFingerprint, CancellationToken cancellation = default)
        => ClaimOccurrenceCore(owner, scheduleId, revision, scheduledUtc, configurationFingerprint, false, cancellation);

    public ScheduleClaimResult ClaimDueOccurrence(string owner, string scheduleId, long revision, DateTimeOffset scheduledUtc,
        string configurationFingerprint, CancellationToken cancellation = default)
        => ClaimOccurrenceCore(owner, scheduleId, revision, scheduledUtc, configurationFingerprint, true, cancellation);

    private ScheduleClaimResult ClaimOccurrenceCore(string owner, string scheduleId, long revision, DateTimeOffset scheduledUtc,
        string configurationFingerprint, bool dueOnly, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateFingerprint(configurationFingerprint);
        if (scheduledUtc.Offset != TimeSpan.Zero || revision < 1) throw ScheduleError(ScheduleLedgerCodes.ClaimInvalid);
        using var mutation = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        // Look up the durable identity first, including terminal and historical revisions.
        // Existing is observation only and never authorizes execution, even after disable/delete.
        using (var existing = ScheduleCommand(db, tx, OccurrenceSelect +
            " WHERE owner=@owner AND schedule_id=@schedule AND scheduled_ticks=@scheduled",
            ("@owner", owner), ("@schedule", scheduleId), ("@scheduled", scheduledUtc.UtcTicks)))
        {
            using var row = existing.ExecuteReader();
            if (row.Read())
            {
                var occurrence = ReadOccurrenceRow(row);
                cancellation.ThrowIfCancellationRequested();
                return new(ScheduleClaimStatus.Existing, occurrence);
            }
        }
        var schedule = ReadSchedule(db, tx, owner, scheduleId);
        if (schedule is null) return new(ScheduleClaimStatus.NotFound);
        if (schedule.DeletedAt is not null) return new(ScheduleClaimStatus.Deleted);
        if (schedule.Definition.Revision != revision) return new(ScheduleClaimStatus.RevisionConflict);
        if (!schedule.Definition.Enabled) return new(ScheduleClaimStatus.Disabled);
        if (schedule.ConfigurationFingerprint != configurationFingerprint) return new(ScheduleClaimStatus.FingerprintConflict);
        void RequireFreshDueInstant()
        {
            var current = scheduleClock.GetUtcNow();
            if (scheduledUtc > current || current - scheduledUtc >= DispatchWindow || scheduledUtc < schedule.CreatedAt)
                throw ScheduleError(ScheduleLedgerCodes.DispatchExpired);
        }
        if (dueOnly) RequireFreshDueInstant();
        // A distinct prefix prevents collisions with preserved v1 IDs when schedule IDs contain ':'.
        string id = string.Create(CultureInfo.InvariantCulture, $"occ2-{scheduleId}:{scheduledUtc.UtcTicks}");
        long now = ScheduleNow(schedule.ModifiedAt.UtcTicks);
        using (var insert = ScheduleCommand(db, tx,
            "INSERT INTO schedule_occurrences VALUES(@id,@schedule,@revision,@scheduled,@owner,@task,@fingerprint,'Claimed',@now,@now,NULL,NULL)",
            ("@id", id), ("@schedule", scheduleId), ("@revision", revision), ("@scheduled", scheduledUtc.UtcTicks), ("@owner", owner),
            ("@task", schedule.Definition.Task), ("@fingerprint", configurationFingerprint), ("@now", now))) insert.ExecuteNonQuery();
        InsertScheduleTransition(db, tx, id, null, ScheduleOccurrenceState.Claimed, now, null);
        cancellation.ThrowIfCancellationRequested();
        if (dueOnly) RequireFreshDueInstant();
        tx.Commit();
        return new(ScheduleClaimStatus.Claimed, new(id, scheduleId, revision, scheduledUtc, owner, schedule.Definition.Task,
            configurationFingerprint, ScheduleOccurrenceState.Claimed, ScheduleTime(now), ScheduleTime(now), null, null));
    }

    private const string OccurrenceSelect = """
        SELECT id,schedule_id,revision,scheduled_ticks,owner,task,fingerprint,state,claimed_ticks,updated_ticks,execution_id,reason
        FROM schedule_occurrences
        """;
    private static ScheduleOccurrence ReadOccurrenceRow(SqliteDataReader row) => new(row.GetString(0), row.GetString(1),
        row.GetInt64(2), ScheduleTime(row.GetInt64(3)), row.GetString(4), row.GetString(5), row.GetString(6),
        Enum.Parse<ScheduleOccurrenceState>(row.GetString(7)), ScheduleTime(row.GetInt64(8)), ScheduleTime(row.GetInt64(9)),
        row.IsDBNull(10) ? null : row.GetString(10), row.IsDBNull(11) ? null : Enum.Parse<ScheduleOccurrenceReason>(row.GetString(11)));
    private static ScheduleOccurrence? ReadOccurrence(SqliteConnection db, SqliteTransaction? tx, string owner, string id)
    {
        using var read = ScheduleCommand(db, tx, OccurrenceSelect + " WHERE owner=@owner AND id=@id", ("@owner", owner), ("@id", id));
        using var row = read.ExecuteReader();
        return row.Read() ? ReadOccurrenceRow(row) : null;
    }
    public ScheduleOccurrence? GetOccurrence(string owner, string id, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = OpenSchedule();
        return ReadOccurrence(db, null, owner, id);
    }

    public ScheduleOccurrence TransitionOccurrence(string owner, string id, ScheduleOccurrenceState expected,
        ScheduleOccurrenceState target, ScheduleOccurrenceReason reason, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(reason) || !Enum.IsDefined(target) || !Enum.IsDefined(expected)) throw ScheduleError(ScheduleLedgerCodes.TransitionInvalid);
        using var mutation = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        var previous = ReadOccurrence(db, tx, owner, id) ?? throw ScheduleError(ScheduleLedgerCodes.OccurrenceNotFound);
        if (previous.State != expected) throw ScheduleError(ScheduleLedgerCodes.StateConflict);
        if (expected != ScheduleOccurrenceState.Claimed || previous.ExecutionId is not null ||
            target is not (ScheduleOccurrenceState.Skipped or ScheduleOccurrenceState.Blocked or ScheduleOccurrenceState.Interrupted))
            throw ScheduleError(ScheduleLedgerCodes.TransitionNotAllowed);
        long now = ScheduleNow(previous.UpdatedAt.UtcTicks);
        using (var update = ScheduleCommand(db, tx,
            "UPDATE schedule_occurrences SET state=@state,updated_ticks=@now,reason=@reason WHERE owner=@owner AND id=@id AND state=@expected",
            ("@state", target.ToString()), ("@now", now), ("@reason", reason.ToString()), ("@owner", owner), ("@id", id), ("@expected", expected.ToString())))
            if (update.ExecuteNonQuery() != 1) throw ScheduleError(ScheduleLedgerCodes.StateConflict);
        InsertScheduleTransition(db, tx, id, expected, target, now, reason);
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return previous with { State = target, UpdatedAt = ScheduleTime(now), Reason = reason };
    }
    internal static void InsertScheduleTransition(SqliteConnection db, SqliteTransaction tx, string id,
        ScheduleOccurrenceState? from, ScheduleOccurrenceState to, long now, ScheduleOccurrenceReason? reason,
        string? executionId = null)
    {
        if (executionId is not null)
        {
            using var evidence = ScheduleCommand(db, tx, """
                SELECT 1 FROM executions e JOIN schedule_occurrences o ON e.owner=o.owner
                WHERE e.id=@execution AND o.id=@occurrence
                """, ("@execution", executionId), ("@occurrence", id));
            if (evidence.ExecuteScalar() is null) throw ScheduleError(ScheduleLedgerCodes.ExecutionReceiptNotFound);
        }
        using var insert = ScheduleCommand(db, tx, """
            INSERT INTO schedule_transitions(occurrence_id,sequence,from_state,to_state,at_ticks,reason,execution_id)
            SELECT @id,COALESCE(MAX(sequence),0)+1,@from,@to,@now,@reason,@execution FROM schedule_transitions WHERE occurrence_id=@id
            """, ("@id", id), ("@from", from?.ToString()), ("@to", to.ToString()), ("@now", now), ("@reason", reason?.ToString()), ("@execution", executionId));
        insert.ExecuteNonQuery();
    }
    public IReadOnlyList<ScheduleOccurrenceTransition> GetOccurrenceTransitions(string owner, string id, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, """
            SELECT t.sequence,t.from_state,t.to_state,t.at_ticks,t.reason,t.execution_id
            FROM schedule_transitions t JOIN schedule_occurrences o ON o.id=t.occurrence_id
            WHERE o.owner=@owner AND o.id=@id ORDER BY t.sequence
            """, ("@owner", owner), ("@id", id));
        using var rows = read.ExecuteReader();
        var result = new List<ScheduleOccurrenceTransition>();
        while (rows.Read())
        {
            cancellation.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0), rows.IsDBNull(1) ? null : Enum.Parse<ScheduleOccurrenceState>(rows.GetString(1)),
                Enum.Parse<ScheduleOccurrenceState>(rows.GetString(2)), ScheduleTime(rows.GetInt64(3)),
                rows.IsDBNull(4) ? null : Enum.Parse<ScheduleOccurrenceReason>(rows.GetString(4)), rows.IsDBNull(5) ? null : rows.GetString(5)));
        }
        return result;
    }
    public IReadOnlyList<ScheduleOccurrence> InspectScheduleRecovery(string owner, string? afterId = null, int limit = 100,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidatePage(limit);
        using var db = OpenSchedule();
        using var read = ScheduleCommand(db, null, OccurrenceSelect +
            " WHERE owner=@owner AND id>@after AND state IN ('Claimed','Running','Interrupted','ReconciliationRequired') AND NOT EXISTS(SELECT 1 FROM schedule_recovery_acknowledgements a WHERE a.occurrence_id=schedule_occurrences.id) ORDER BY id LIMIT @limit",
            ("@owner", owner), ("@after", afterId ?? ""), ("@limit", limit));
        using var rows = read.ExecuteReader();
        var result = new List<ScheduleOccurrence>();
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(ReadOccurrenceRow(rows)); }
        return result;
    }
}
