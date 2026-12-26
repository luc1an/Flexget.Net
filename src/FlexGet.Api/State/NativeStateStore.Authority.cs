using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

/// <summary>The identity of this state store within an installation (architecture §43).</summary>
/// <param name="Checkpoint">The shared counter the ledger advances before anything is sent.</param>
internal sealed record StoreIdentity(string Installation, string StateId, string LedgerId, long Checkpoint);

/// <summary>An event of the state store and where in a ledger it came from.</summary>
internal sealed record PairingEvent(string LedgerId, string Kind, string ExecutionId, string EntryId, long Sequence);

/// <summary>What a state store holds that pairing has to explain.</summary>
/// <param name="Used">Anything a ledger would have to know of: series, imports, memory, events or markers.</param>
/// <param name="Receipts">The executions releases and failures are remembered from.</param>
/// <param name="Retirements">The recovery decisions generations were retired by.</param>
internal sealed record StatePairingFacts(bool Used, int Series, IReadOnlyList<PairingEvent> Events,
    IReadOnlyList<(string LedgerId, long Sequence)> Checkpoints, IReadOnlySet<string> Receipts, IReadOnlySet<string> ImportRuns,
    IReadOnlySet<string> Retirements, IReadOnlyList<(string Owner, string SeriesId)> Markers);

/// <summary>A series whose imported baseline is frozen under an authority transition.</summary>
internal sealed record FrozenSeries(string Owner, string SeriesId, long Epoch, string Reason, string Recorded);

public sealed partial class NativeStateStore
{
    internal StoreIdentity? Identity()
    {
        using var db = Open();
        return Identity(db);
    }

    internal static StoreIdentity? Identity(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT installation,state_id,ledger_id,checkpoint FROM native_store_identity WHERE id=1";
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3)) : null;
    }

    /// <summary>Records the identity once. An established one is never replaced.</summary>
    internal void EstablishIdentity(StoreIdentity identity)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO native_store_identity(id,installation,state_id,ledger_id,checkpoint,established) " +
            "VALUES(1,@installation,@state,@ledger,@checkpoint,@established)";
        command.Parameters.AddWithValue("@installation", identity.Installation);
        command.Parameters.AddWithValue("@state", identity.StateId);
        command.Parameters.AddWithValue("@ledger", identity.LedgerId);
        command.Parameters.AddWithValue("@checkpoint", identity.Checkpoint);
        command.Parameters.AddWithValue("@established", Stamp(timeProvider.GetUtcNow()));
        command.ExecuteNonQuery();
    }

    internal void SetCheckpoint(long checkpoint)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE native_store_identity SET checkpoint=@checkpoint WHERE id=1 AND checkpoint<@checkpoint";
        command.Parameters.AddWithValue("@checkpoint", checkpoint);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("state-checkpoint-not-advanced");
    }

    internal StatePairingFacts PairingFacts()
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        List<T> Read<T>(string sql, Func<SqliteDataReader, T> map)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            using var row = command.ExecuteReader();
            var values = new List<T>();
            while (row.Read()) values.Add(map(row));
            return values;
        }
        HashSet<string> Set(string sql) => Read(sql, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
        var used = Set("SELECT '1' FROM native_series UNION SELECT '1' FROM native_import_runs UNION SELECT '1' FROM native_seen " +
            "UNION SELECT '1' FROM native_failures UNION SELECT '1' FROM native_release_event UNION SELECT '1' FROM native_event_checkpoint " +
            "UNION SELECT '1' FROM native_generation_retirement UNION SELECT '1' FROM native_series_freeze").Count > 0;
        return new(used,
            (int)Read("SELECT COUNT(*) FROM native_series", r => r.GetInt64(0))[0],
            Read("SELECT ledger_id,kind,execution_id,entry_id,ledger_sequence FROM native_release_event",
                r => new PairingEvent(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4))),
            Read("SELECT ledger_id,observation_sequence FROM native_event_checkpoint", r => (r.GetString(0), r.GetInt64(1))),
            Set("SELECT receipt_id FROM native_seen UNION SELECT receipt_id FROM native_failures"),
            Set("SELECT id FROM native_import_runs"),
            Set("SELECT disposition_id FROM native_generation_retirement"),
            Read("SELECT owner,series_id FROM native_series_freeze", r => (r.GetString(0), r.GetString(1))));
    }

    private static bool IsFrozen(SqliteConnection db, SqliteTransaction? transaction, string owner, string seriesId)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM native_series_freeze WHERE owner=@owner AND series_id=@series";
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@series", seriesId);
        return command.ExecuteScalar() is not null;
    }

    internal bool IsFrozen(string owner, string seriesId)
    {
        RequireOwner(owner);
        using var db = Open();
        return IsFrozen(db, null, owner, seriesId);
    }

    internal IReadOnlyList<FrozenSeries> FrozenSeries(string? owner = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT owner,series_id,epoch,reason,recorded FROM native_series_freeze" +
            (owner is null ? "" : " WHERE owner=@owner") + " ORDER BY owner,series_id";
        if (owner is not null) command.Parameters.AddWithValue("@owner", owner);
        using var row = command.ExecuteReader();
        var result = new List<FrozenSeries>();
        while (row.Read()) result.Add(new(row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetString(3), row.GetString(4)));
        return result;
    }
}
