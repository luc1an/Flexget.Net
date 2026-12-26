using System.Globalization;
using System.Text.Json;
using FlexGet.Api.Series;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

/// <summary>What a store pair must satisfy before anything is sent. Set by the application.</summary>
internal interface ISubmissionSafety
{
    /// <summary>Why nothing may be reserved or sent, or null.</summary>
    string? Refusal();
    /// <summary>Advances the shared checkpoint, before a remote add.</summary>
    void BeforeSend();
}

internal sealed record PairingRow(string Installation, string LedgerId, string StateId, string Phase, long Checkpoint, long Pending);

/// <param name="Projectable">Its outcome is one the state store records an event for.</param>
internal sealed record PairingIntent(string ExecutionId, string EntryId, string State, string? Recovered, bool Projectable);

/// <summary>What a ledger holds that pairing has to explain.</summary>
/// <param name="Used">
/// Anything a state store would have to agree with. Receipts of runs that submitted nothing
/// are not: a submission always leaves a reservation or an intent.
/// </param>
/// <param name="Protective">What would be lost with the other store: reservations, claims, intents or authority.</param>
/// <param name="Held">The entries holding a reservation or a proper claim.</param>
/// <param name="Authorities">The series with an authority record or a pending transition.</param>
internal sealed record LedgerPairingFacts(bool Used, bool Protective, IReadOnlySet<string> Executions,
    IReadOnlyList<PairingIntent> Intents, IReadOnlyList<(string ExecutionId, string EntryId)> Observations, long LastIntent,
    long LastObservation, IReadOnlySet<(string ExecutionId, string EntryId)> Held, IReadOnlySet<string> AuditedImports,
    IReadOnlySet<string> CompletedImports, IReadOnlySet<string> Dispositions, IReadOnlySet<string> AppliedRetirements,
    IReadOnlySet<(string Owner, string SeriesId)> Authorities);

/// <summary>How a pairing was established: by the application, or by an operator who reconciled.</summary>
internal sealed record PairingAudit(string RequestId, string RequestDigest, string Operator, string Revision, string Report,
    string Statement, string Reconciliation, DateTimeOffset At);

/// <summary>The execution ledger's side of store pairing (architecture §43.1).</summary>
internal interface IPairingLedger
{
    PairingRow? Pairing();
    LedgerPairingFacts PairingFacts();
    /// <summary>The identity and how it was established, in one transaction.</summary>
    void BeginPairing(PairingRow row, PairingAudit audit);
    IReadOnlyList<PairingAudit> PairingAudits();
    void CompletePairing();
    void SetCheckpoint(long checkpoint, long pending);
    /// <summary>
    /// Why per-series authority state an earlier build left in this ledger stops every
    /// acquisition (S2A), or null. This build has no series authority; it never discards it.
    /// </summary>
    string? OutstandingSeriesAuthority();
}

public sealed partial class ExecutionHistoryStore : IPairingLedger
{
    internal ISubmissionSafety? Safety { get; set; }

    /// <summary>
    /// The pairing tables (S2A: the per-series authority tables are no longer created; an
    /// upgraded ledger keeps them, and <see cref="OutstandingSeriesAuthority"/> reads them).
    /// </summary>
    private static void InitializePairingSchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS installation_pairing(
                id INTEGER PRIMARY KEY CHECK(id=1), installation TEXT NOT NULL, ledger_id TEXT NOT NULL, state_id TEXT NOT NULL,
                phase TEXT NOT NULL CHECK(phase IN ('initializing','paired')), checkpoint INTEGER NOT NULL, pending INTEGER NOT NULL);
            CREATE TRIGGER IF NOT EXISTS installation_pairing_final BEFORE UPDATE ON installation_pairing
                WHEN NEW.installation<>OLD.installation OR NEW.ledger_id<>OLD.ledger_id OR NEW.state_id<>OLD.state_id
                BEGIN SELECT RAISE(ABORT,'pairing-identity-is-final'); END;
            CREATE TRIGGER IF NOT EXISTS installation_pairing_kept BEFORE DELETE ON installation_pairing
                BEGIN SELECT RAISE(ABORT,'pairing-identity-is-final'); END;
            CREATE TABLE IF NOT EXISTS pairing_adoptions(
                request_id TEXT PRIMARY KEY, request_digest TEXT NOT NULL, operator TEXT NOT NULL, revision TEXT NOT NULL,
                report TEXT NOT NULL, statement TEXT NOT NULL, reconciliation TEXT NOT NULL, at TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS pairing_adoption_no_update BEFORE UPDATE ON pairing_adoptions
                BEGIN SELECT RAISE(ABORT,'pairing-audit-is-final'); END;
            CREATE TRIGGER IF NOT EXISTS pairing_adoption_no_delete BEFORE DELETE ON pairing_adoptions
                BEGIN SELECT RAISE(ABORT,'pairing-audit-is-final'); END;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
    }

    private static SqliteCommand Sql(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] values)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] values)
    {
        using var command = Sql(db, tx, sql, values);
        command.ExecuteNonQuery();
    }

    private static List<T> Rows<T>(SqliteConnection db, SqliteTransaction? tx, Func<SqliteDataReader, T> read, string sql,
        params (string, object?)[] values)
    {
        using var command = Sql(db, tx, sql, values);
        using var row = command.ExecuteReader();
        var result = new List<T>();
        while (row.Read()) result.Add(read(row));
        return result;
    }

    private static bool Exists(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] values)
    {
        using var command = Sql(db, tx, sql, values);
        return command.ExecuteScalar() is not null;
    }

    private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset When(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static string[] Names(string json) => JsonSerializer.Deserialize<string[]>(json) ?? [];

    // ---------- pairing ----------

    private PairingRow? PairingRowOrNull()
    {
        using var db = Open();
        return Rows(db, null, r => new PairingRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5)),
            "SELECT installation,ledger_id,state_id,phase,checkpoint,pending FROM installation_pairing WHERE id=1").SingleOrDefault();
    }

    PairingRow? IPairingLedger.Pairing() => PairingRowOrNull();

    LedgerPairingFacts IPairingLedger.PairingFacts()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        HashSet<string> Set(string sql) => Rows(db, tx, r => r.GetString(0), sql).ToHashSet(StringComparer.Ordinal);
        bool Any(string sql) => Exists(db, tx, sql);
        long Last(string table)
        {
            using var command = Sql(db, tx, "SELECT COALESCE(MAX(sequence),0) FROM " + table);
            return (long)command.ExecuteScalar()!;
        }
        // The per-series authority tables exist only in a ledger an earlier build created (S2A).
        bool records = Table(db, tx, "authority_records"), pending = Table(db, tx, "authority_pending");
        var protective = Any("SELECT 1 FROM submission_reservations UNION ALL SELECT 1 FROM episode_proper_claims " +
            "UNION ALL SELECT 1 FROM submission_intents LIMIT 1") || records && Any("SELECT 1 FROM authority_records LIMIT 1");
        var used = protective || Any("SELECT 1 FROM series_import_audit UNION ALL SELECT 1 FROM release_observation_batches " +
            "UNION ALL SELECT 1 FROM recovery_dispositions LIMIT 1") ||
            Table(db, tx, "authority_attestations") && Any("SELECT 1 FROM authority_attestations LIMIT 1");
        return new(used, protective,
            Set("SELECT id FROM executions UNION SELECT id FROM execution_safety_receipts"),
            Rows(db, tx, r => new PairingIntent(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetInt64(4) == 1),
                "SELECT i.execution_id,i.entry_id,i.state,v.outcome," +
                "CASE WHEN i.kind='manual' OR i.configured_series IS NOT NULL OR i.canonical_series IS NOT NULL THEN 1 ELSE 0 END " +
                "FROM submission_intents i LEFT JOIN recovered_intents v ON v.execution_id=i.execution_id AND v.entry_id=i.entry_id"),
            Rows(db, tx, r => (r.GetString(0), r.GetString(1)), "SELECT execution_id,entry_id FROM release_observations"),
            Last("submission_intents"), Last("release_observations"),
            Rows(db, tx, r => (r.GetString(0), r.GetString(1)), "SELECT execution_id,entry_id FROM submission_reservations " +
                "UNION SELECT execution_id,entry_id FROM episode_proper_claims").ToHashSet(),
            Set("SELECT run_id FROM series_import_audit WHERE run_id IS NOT NULL"),
            Set("SELECT run_id FROM series_import_audit WHERE run_id IS NOT NULL AND finished IS NOT NULL"),
            Set("SELECT id FROM recovery_dispositions"),
            Set("SELECT id FROM recovery_dispositions WHERE type='source-generation' AND disposition='accept-new-generation' AND applied=1"),
            (records ? Rows(db, tx, r => (r.GetString(0), r.GetString(1)), "SELECT owner,series_id FROM authority_records") : [])
                .Concat(pending ? Rows(db, tx, r => (r.GetString(0), r.GetString(1)), "SELECT owner,series_id FROM authority_pending") : [])
                .ToHashSet());
    }

    void IPairingLedger.BeginPairing(PairingRow row, PairingAudit audit)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        Run(db, tx, "INSERT INTO installation_pairing VALUES(1,@installation,@ledger,@state,'initializing',@checkpoint,@checkpoint)",
            ("@installation", row.Installation), ("@ledger", row.LedgerId), ("@state", row.StateId), ("@checkpoint", row.Checkpoint));
        Run(db, tx, "INSERT INTO pairing_adoptions VALUES(@request,@digest,@operator,@revision,@report,@statement,@reconciliation,@at)",
            ("@request", audit.RequestId), ("@digest", audit.RequestDigest), ("@operator", audit.Operator), ("@revision", audit.Revision),
            ("@report", audit.Report), ("@statement", audit.Statement), ("@reconciliation", audit.Reconciliation), ("@at", Stamp(audit.At)));
        tx.Commit();
    }

    IReadOnlyList<PairingAudit> IPairingLedger.PairingAudits()
    {
        using var db = Open();
        return Rows(db, null, r => new PairingAudit(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), When(r.GetString(7))),
            "SELECT request_id,request_digest,operator,revision,report,statement,reconciliation,at FROM pairing_adoptions ORDER BY at");
    }

    void IPairingLedger.CompletePairing()
    {
        using var mutation = Mutation();
        using var db = Open();
        Run(db, null, "UPDATE installation_pairing SET phase='paired' WHERE id=1");
    }

    void IPairingLedger.SetCheckpoint(long checkpoint, long pending)
    {
        using var mutation = Mutation();
        using var db = Open();
        Run(db, null, "UPDATE installation_pairing SET checkpoint=@checkpoint,pending=@pending WHERE id=1",
            ("@checkpoint", checkpoint), ("@pending", pending));
    }

    // ---------- per-series authority left by an earlier build ----------

    private static bool Table(SqliteConnection db, SqliteTransaction? tx, string name) =>
        Exists(db, tx, "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name", ("@name", name));

    /// <summary>
    /// Why the per-series authority state an earlier build recorded stops every acquisition, or
    /// null (S2A). A protected or suspended series, a transition that never ended or a claimed name
    /// cannot be honoured by this build, so nothing is acquired until it is settled where it was
    /// made: with the build that recorded it, before upgrading.
    /// </summary>
    private static string? OutstandingSeriesAuthority(SqliteConnection db, SqliteTransaction? tx) =>
        Table(db, tx, "authority_records") && Exists(db, tx, "SELECT 1 FROM authority_records WHERE state<>'legacy' LIMIT 1") ||
        Table(db, tx, "authority_pending") && Exists(db, tx, "SELECT 1 FROM authority_pending LIMIT 1") ||
        Table(db, tx, "authority_claims") && Exists(db, tx, "SELECT 1 FROM authority_claims LIMIT 1")
            ? "series-authority-outstanding" : null;

    string? IPairingLedger.OutstandingSeriesAuthority()
    {
        using var db = Open();
        return OutstandingSeriesAuthority(db, null);
    }
}
