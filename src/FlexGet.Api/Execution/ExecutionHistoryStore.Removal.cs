using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

public sealed partial class ExecutionHistoryStore
{
    // Receipts are execution evidence, independent of removable history. No backfill or
    // destructive migration: existing history remains unchanged until explicitly removed.
    private static void InitializeRemovalSchema(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS execution_safety_receipts(
                id TEXT PRIMARY KEY, owner TEXT NOT NULL, body TEXT NOT NULL, started TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS safety_receipts_owner ON execution_safety_receipts(owner,started);
            CREATE TRIGGER IF NOT EXISTS prevent_removed_history_recreation BEFORE INSERT ON executions
            WHEN EXISTS(SELECT 1 FROM execution_safety_receipts WHERE id=NEW.id)
            BEGIN SELECT RAISE(ABORT,'execution-history-removed'); END;
            """;
        cmd.ExecuteNonQuery();
    }

    public ExecutionRecord? Receipt(string owner, string id)
    {
        using var db = Open();
        using var cmd = ScheduleCommand(db, null, """
            SELECT body FROM executions WHERE owner=@owner AND id=@id
            UNION ALL SELECT body FROM execution_safety_receipts WHERE owner=@owner AND id=@id LIMIT 1
            """, ("@owner", owner), ("@id", id));
        return cmd.ExecuteScalar() is string body ? Overlay(owner, JsonSerializer.Deserialize<ExecutionRecord>(body)!) : null;
    }

    public ExecutionRecord[] ReplayReceipts(string owner)
    {
        using var db = Open();
        using var cmd = ScheduleCommand(db, null, """
            SELECT body FROM executions WHERE owner=@owner
            UNION ALL SELECT body FROM execution_safety_receipts WHERE owner=@owner
            """, ("@owner", owner));
        using var rows = cmd.ExecuteReader();
        var result = new List<ExecutionRecord>();
        while (rows.Read()) result.Add(JsonSerializer.Deserialize<ExecutionRecord>(rows.GetString(0))!);
        return [.. result];
    }

    public ExecutionRecord DescribeRemoval(string owner, ExecutionRecord record)
    {
        using var db = Open();
        var protection = RemovalProtection(db, null, record);
        return record with { CanRemove = protection is null, RemovalProtection = protection };
    }

    private static string? RemovalProtection(SqliteConnection db, SqliteTransaction? tx, ExecutionRecord record)
    {
        if (record.FinishedAt is null || record.Status is not ("completed" or "partial" or "failed") ||
            record.Entries.Any(e => e.Status is not ("submitted" or "already-present" or "failed" or "skipped" or "filtered-out" or "blocked" or "native-receipt-present")))
            return "Submission is active or its outcome is uncertain.";
        using var check = ScheduleCommand(db, tx, """
            SELECT 1 FROM schedule_occurrences WHERE execution_id=@id
            UNION ALL SELECT 1 FROM schedule_execution_authorizations WHERE execution_id=@id
            UNION ALL SELECT 1 FROM notification_registrations WHERE execution_id=@id AND state<>'registered'
            UNION ALL SELECT 1 FROM notification_attempts WHERE execution_id=@id AND status NOT IN ('delivered','failed','timed-out','skipped','unsupported')
            LIMIT 1
            """, ("@id", record.Id));
        return check.ExecuteScalar() is null ? null : "Durable scheduling or recovery evidence is protected.";
    }

    public void Remove(string owner, string id)
    {
        using var lease = AcquireExecutionLease();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var read = ScheduleCommand(db, tx, "SELECT body FROM executions WHERE owner=@owner AND id=@id", ("@owner", owner), ("@id", id));
        var body = read.ExecuteScalar() as string ?? throw new ExecutionProblem("history-record-not-found", 404);
        var record = JsonSerializer.Deserialize<ExecutionRecord>(body)!;
        if (RemovalProtection(db, tx, record) is not null) throw new ExecutionProblem("history-record-protected", 409);
        using (var receipt = ScheduleCommand(db, tx, "INSERT INTO execution_safety_receipts SELECT * FROM executions WHERE owner=@owner AND id=@id", ("@owner", owner), ("@id", id)))
            receipt.ExecuteNonQuery();
        using (var delete = ScheduleCommand(db, tx, "DELETE FROM executions WHERE owner=@owner AND id=@id", ("@owner", owner), ("@id", id)))
            delete.ExecuteNonQuery();
        tx.Commit();
    }
}
