using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

/// <summary>
/// Durable submission intents: one per (execution, entry), written in the transaction of its
/// reservation and settled in the transaction of its receipt.
/// </summary>
public sealed partial class ExecutionHistoryStore
{
    private const long IntentSchemaVersion = 1;
    /// <summary>
    /// The tables are the same. It says that intents have recovered outcomes, which a build
    /// that accepts only the first version cannot read: see <c>RecoverSubmission</c>.
    /// </summary>
    private const long RecoveredIntentSchemaVersion = 2;
    /// <summary>
    /// The ledger holds authority records or attestations. A build that does not enforce them
    /// refuses the ledger instead of submitting past them.
    /// </summary>
    private const long AuthorityIntentSchemaVersion = 3;
    private const string IntentColumns = "sequence,execution_id,entry_id,owner,kind,configured_series,canonical_series," +
        "episode,quality,proper_count,title_digest,endpoint,hash,state,provenance,created,resolved";

    /// <summary>
    /// Adds the intent tables to a ledger that lacks them, in one transaction. Existing rows
    /// are not touched, and a reservation made before this has no intent: nothing is derived
    /// for it. A version this build does not know, or a table of another shape, is refused.
    /// </summary>
    private static void InitializeIntentSchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS submission_intent_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT version FROM submission_intent_schema WHERE id=1";
        var version = command.ExecuteScalar();
        if (version is not null && Convert.ToInt64(version, CultureInfo.InvariantCulture) is not (IntentSchemaVersion or RecoveredIntentSchemaVersion or AuthorityIntentSchemaVersion))
            throw new InvalidDataException("Unsupported submission intent schema version.");
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS submission_intents(
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                execution_id TEXT NOT NULL, entry_id TEXT NOT NULL, owner TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('task','manual')),
                configured_series TEXT, canonical_series TEXT, episode TEXT, quality TEXT,
                proper_count INTEGER CHECK(proper_count IS NULL OR proper_count BETWEEN 0 AND 100),
                title_digest TEXT CHECK(title_digest IS NULL OR (length(title_digest)=64 AND title_digest NOT GLOB '*[^0-9a-f]*')),
                endpoint TEXT NOT NULL, hash TEXT NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('reserved','handed-off','not-submitted','uncertain')),
                provenance TEXT CHECK(provenance IN ('added','duplicate','present-before-add','reconciled')),
                created TEXT NOT NULL, resolved TEXT,
                CHECK((state='handed-off') = (provenance IS NOT NULL)),
                CHECK((state IN ('handed-off','not-submitted')) = (resolved IS NOT NULL)),
                UNIQUE(execution_id, entry_id));
            CREATE TRIGGER IF NOT EXISTS submission_intent_transitions BEFORE UPDATE ON submission_intents
            WHEN NOT ((OLD.state='reserved' AND NEW.state IN ('handed-off','not-submitted','uncertain'))
                OR (OLD.state='uncertain' AND NEW.state='handed-off'))
            BEGIN SELECT RAISE(ABORT,'submission-intent-transition-not-allowed'); END;
            """;
        command.ExecuteNonQuery();
        // S1C: the established classification of a manual submission, final once written.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS submission_intent_classification(
                execution_id TEXT NOT NULL, entry_id TEXT NOT NULL,
                classification TEXT NOT NULL CHECK(classification='movie'), PRIMARY KEY(execution_id, entry_id));
            CREATE TRIGGER IF NOT EXISTS submission_intent_classification_no_update BEFORE UPDATE ON submission_intent_classification
            BEGIN SELECT RAISE(ABORT,'submission-intent-classification-is-final'); END;
            CREATE TRIGGER IF NOT EXISTS submission_intent_classification_no_delete BEFORE DELETE ON submission_intent_classification
            BEGIN SELECT RAISE(ABORT,'submission-intent-classification-is-final'); END;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM pragma_table_info('submission_intents') ORDER BY cid)";
        if (command.ExecuteScalar() as string != IntentColumns)
            throw new InvalidDataException("Unsupported submission intent table.");
        command.CommandText = "INSERT OR IGNORE INTO submission_intent_schema VALUES(1,1)";
        command.ExecuteNonQuery();
        tx.Commit();
    }

    private static bool HasIntent(SqliteConnection db, SqliteTransaction tx, string executionId, string entryId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM submission_intents WHERE execution_id=@execution AND entry_id=@entry";
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        return command.ExecuteScalar() is not null;
    }

    private void InsertIntent(SqliteConnection db, SqliteTransaction tx, SubmissionIntent intent, string executionId,
        string entryId, string endpoint, string hash)
    {
        // A number with another spelling would be another identity of the same release.
        if (FlexGet.SeriesParsing.SequenceIdentifier.Number(intent.Release.Episode) is not null && !AcquisitionIdentity.IsSequence(intent.Release.Episode))
            throw new ExecutionProblem(AcquisitionIdentity.SequenceUnverified, 409, definitelyNotSubmitted: true);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO submission_intents(execution_id,entry_id,owner,kind,configured_series,canonical_series,episode,quality,
                proper_count,title_digest,endpoint,hash,state,provenance,created,resolved)
            VALUES(@execution,@entry,@owner,@kind,@configured,@canonical,@episode,@quality,@proper,@digest,@endpoint,@hash,
                'reserved',NULL,@created,NULL)
            """;
        var release = intent.Release;
        foreach (var (name, value) in new (string, object?)[]
        {
            ("@execution", executionId), ("@entry", entryId), ("@owner", intent.Owner), ("@kind", intent.Kind),
            ("@configured", release.ConfiguredSeries), ("@canonical", release.CanonicalSeries), ("@episode", release.Episode),
            ("@quality", release.Quality), ("@proper", release.ProperCount), ("@digest", release.TitleDigest),
            ("@endpoint", endpoint), ("@hash", hash), ("@created", scheduleClock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture))
        })
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
        if (release.Classification is not { } classification) return;
        command.Parameters.Clear();
        command.CommandText = "INSERT INTO submission_intent_classification VALUES(@execution,@entry,@classification)";
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        command.Parameters.AddWithValue("@classification", classification);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Moves an intent. Repeating the state it has changes nothing; any other move that is not
    /// allowed throws, so the caller's transaction is rolled back as a whole. A submission
    /// without an intent, made before intents existed, has nothing to move.
    /// </summary>
    private void Transition(SqliteConnection db, SqliteTransaction tx, string executionId, string entryId, IntentOutcome outcome)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        command.CommandText = "SELECT state,provenance FROM submission_intents WHERE execution_id=@execution AND entry_id=@entry";
        string state; string? provenance;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return;
            state = row.GetString(0);
            provenance = row.IsDBNull(1) ? null : row.GetString(1);
        }
        if (state == outcome.State && provenance == outcome.Provenance) return;
        var allowed = state == IntentOutcome.ReservedState ||
            state == IntentOutcome.UncertainState && outcome.State == IntentOutcome.HandedOffState;
        if (!allowed) throw new InvalidOperationException("submission-intent-contradiction");
        command.CommandText = "UPDATE submission_intents SET state=@state,provenance=@provenance,resolved=@resolved " +
            "WHERE execution_id=@execution AND entry_id=@entry";
        command.Parameters.AddWithValue("@state", outcome.State);
        command.Parameters.AddWithValue("@provenance", (object?)outcome.Provenance ?? DBNull.Value);
        command.Parameters.AddWithValue("@resolved", outcome.State == IntentOutcome.UncertainState ? DBNull.Value
            : scheduleClock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    /// <summary>The receipt write inside a transaction. It must reach exactly the owner's row.</summary>
    private static void WriteReceipt(SqliteConnection db, SqliteTransaction tx, string owner, ExecutionRecord record)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO executions(id,owner,body,started) VALUES(@id,@owner,@body,@started) ON CONFLICT(id) DO UPDATE SET body=excluded.body WHERE executions.owner=excluded.owner";
        command.Parameters.AddWithValue("@id", record.Id);
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@body", JsonSerializer.Serialize(record));
        command.Parameters.AddWithValue("@started", record.StartedAt.ToString("O"));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("execution-receipt-not-written");
    }

    public bool BeginRemoteSubmission(string owner, ExecutionRecord record, string entryId, string[] identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        // The last boundary before a remote add: the pair is checked again and the shared
        // checkpoint moves first, so an older restored store is told apart from this one.
        if (Safety?.Refusal() is { } unsafely) throw new ExecutionProblem(unsafely, 409, definitelyNotSubmitted: true);
        using var mutation = Mutation();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        string hash, endpoint;
        using (var command = db.CreateCommand())
        {
            // Only a submission whose intent is still open may be sent.
            command.Transaction = tx;
            command.CommandText = "SELECT hash,endpoint FROM submission_intents WHERE execution_id=@execution AND entry_id=@entry AND owner=@owner AND state='reserved'";
            command.Parameters.AddWithValue("@execution", record.Id);
            command.Parameters.AddWithValue("@entry", entryId);
            command.Parameters.AddWithValue("@owner", owner);
            using var row = command.ExecuteReader();
            if (!row.Read()) throw new InvalidOperationException("submission-intent-not-reserved");
            (hash, endpoint) = (row.GetString(0), row.GetString(1));
        }
        // Every identity, still this submission's: one missing or held by another and the
        // duplicate protection the add relies on is not there.
        if (identities.Length == 0) return false;
        foreach (var identity in identities.Distinct())
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            // A claim carries no hash or endpoint of its own: the intent read above has both,
            // and the identity of an episode is already bound to the endpoint.
            command.CommandText = "SELECT 1 FROM submission_reservations WHERE identity=@identity AND execution_id=@execution AND entry_id=@entry AND hash=@hash AND endpoint=@endpoint " +
                "UNION ALL SELECT 1 FROM episode_proper_claims WHERE identity=@identity AND execution_id=@execution AND entry_id=@entry";
            command.Parameters.AddWithValue("@identity", identity);
            command.Parameters.AddWithValue("@execution", record.Id);
            command.Parameters.AddWithValue("@entry", entryId);
            command.Parameters.AddWithValue("@hash", hash);
            command.Parameters.AddWithValue("@endpoint", endpoint);
            if (command.ExecuteScalar() is null) return false;
        }
        // S1D.1, S2A: a suspended installation, native authority of another account, or per-series
        // authority an earlier build left, admits no acquisition. Read in this transaction.
        if (AuthorityAdmission(db, tx, owner) is { } suspended)
            throw new ExecutionProblem(suspended, 409, definitelyNotSubmitted: true);
        WriteReceipt(db, tx, owner, record);
        tx.Commit();
        // Only now, with "submitting" durable, is the shared checkpoint advanced. A ledger
        // restored from any earlier moment is then behind the state store, and one restored
        // from the middle of the advance still says the add may have happened (§45.2).
        try { Safety?.BeforeSend(); }
        catch (Exception e) when (e is InvalidOperationException or SqliteException)
        { throw new ExecutionProblem("database-pairing-checkpoint-failed", 409, definitelyNotSubmitted: true); }
        return true;
    }

    public void SaveOutcome(string owner, ExecutionRecord record, string entryId, IntentOutcome outcome, string[]? release = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (release is not null && outcome.State != IntentOutcome.NotSubmittedState)
            throw new ArgumentException("Only a definite non-submission releases a reservation.", nameof(release));
        using var mutation = Mutation();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        WriteReceipt(db, tx, owner, record);
        Transition(db, tx, record.Id, entryId, outcome);
        if (release is not null) DeleteReservations(db, tx, release, record.Id, entryId);
        tx.Commit();
    }

    /// <summary>The stored intents of one owner in ledger order.</summary>
    internal IReadOnlyList<StoredSubmissionIntent> SubmissionIntents(string owner)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT " + string.Join(',', IntentColumns.Split(',').Select(column => "i." + column)) + ",r.outcome,c.classification " +
            "FROM submission_intents i LEFT JOIN recovered_intents r ON r.execution_id=i.execution_id AND r.entry_id=i.entry_id " +
            "LEFT JOIN submission_intent_classification c ON c.execution_id=i.execution_id AND c.entry_id=i.entry_id " +
            "WHERE i.owner=@owner ORDER BY i.sequence";
        command.Parameters.AddWithValue("@owner", owner);
        using var row = command.ExecuteReader();
        string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
        DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var result = new List<StoredSubmissionIntent>();
        while (row.Read())
        {
            var recovered = Text(17);
            result.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
                Text(5), Text(6), Text(7), Text(8), row.IsDBNull(9) ? null : row.GetInt32(9), Text(10),
                row.GetString(11), row.GetString(12),
                recovered switch { "happened" => IntentOutcome.HandedOffState, "not-happened" => IntentOutcome.NotSubmittedState, _ => row.GetString(13) },
                recovered == "happened" ? StoredSubmissionIntent.OperatorProvenance : Text(14), Time(row.GetString(15)),
                Text(16) is { } resolved ? Time(resolved) : null)
            { Recovered = recovered, Classification = Text(18) });
        }
        return result;
    }
}
