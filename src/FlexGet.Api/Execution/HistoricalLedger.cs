using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

internal sealed record HistoricalRows(IReadOnlyDictionary<string, JsonElement[]> Tables)
{
    internal JsonElement[] this[string table] => Tables.GetValueOrDefault(table) ?? [];
}

public sealed partial class ExecutionHistoryStore
{
    /// <summary>Bounded private evidence; never returned as raw HTTP diagnostic data.</summary>
    internal HistoricalRows HistoricalEvidence(string owner, CancellationToken cancellation)
    {
        using var lease = AcquireExecutionLease();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder(connectionString) { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using (var queryOnly = db.CreateCommand()) { queryOnly.CommandText = "PRAGMA query_only=ON"; queryOnly.ExecuteNonQuery(); }
        using var tx = db.BeginTransaction(deferred: true);
        using (var check = db.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA integrity_check";
            if (check.ExecuteScalar() as string != "ok") throw new InvalidDataException("historical-ledger-integrity");
            Recovery.HistoricalWork.Add(Recovery.HistoricalWorkKind.LedgerIntegrityCheck);
        }
        var tables = new Dictionary<string, JsonElement[]>();
        foreach (var table in new[] { "executions", "execution_safety_receipts", "submission_intents", "release_observations",
                     "release_observation_batches", "recovery_dispositions" })
        {
            using var read = db.CreateCommand(); read.Transaction = tx; Recovery.HistoricalWork.Add(Recovery.HistoricalWorkKind.LedgerRead);
            read.CommandText = $"SELECT * FROM {table} WHERE owner=@owner ORDER BY rowid LIMIT 4097";
            read.Parameters.AddWithValue("@owner", owner);
            using var rows = read.ExecuteReader();
            var result = new List<JsonElement>();
            while (rows.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (result.Count == 4096) throw new InvalidDataException("historical-ledger-overflow");
                var values = Enumerable.Range(0, rows.FieldCount).ToDictionary(rows.GetName,
                    i => rows.IsDBNull(i) ? null : rows.GetValue(i));
                result.Add(JsonSerializer.SerializeToElement(values));
            }
            tables[table] = [.. result];
        }
        foreach (var table in new[] { "submission_reservations", "episode_proper_claims", "release_observation_predating", "recovered_intents" })
        {
            using var read = db.CreateCommand(); read.Transaction = tx; Recovery.HistoricalWork.Add(Recovery.HistoricalWorkKind.LedgerRead);
            read.CommandText = $"SELECT * FROM {table} WHERE execution_id IN (SELECT id FROM executions WHERE owner=@owner UNION SELECT id FROM execution_safety_receipts WHERE owner=@owner UNION SELECT execution_id FROM submission_intents WHERE owner=@owner) OR execution_id NOT IN (SELECT id FROM executions UNION SELECT id FROM execution_safety_receipts UNION SELECT execution_id FROM submission_intents) ORDER BY rowid LIMIT 4097";
            read.Parameters.AddWithValue("@owner", owner);
            using var rows = read.ExecuteReader(); var result = new List<JsonElement>();
            while (rows.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (result.Count == 4096) throw new InvalidDataException("historical-ledger-overflow");
                result.Add(JsonSerializer.SerializeToElement(Enumerable.Range(0, rows.FieldCount).ToDictionary(rows.GetName,
                    i => rows.IsDBNull(i) ? null : rows.GetValue(i))));
            }
            tables[table] = [.. result];
        }
        tx.Commit(); return new(tables);
    }
}
