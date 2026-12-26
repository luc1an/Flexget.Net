using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

/// <summary>One operator decision about one conflict, as it was recorded. Never changed afterwards.</summary>
/// <param name="Key">Which conflict.</param>
/// <param name="Revision">The digest of the evidence the operator reviewed.</param>
/// <param name="Evidence">That evidence, so the record stands without it.</param>
/// <param name="Applied">False while an effect outside the ledger is still to be made.</param>
internal sealed record RecoveryDisposition(string Id, string Owner, string Operator, string Type, string Key,
    string Subject, string Evidence, string Revision, string Disposition, string Reason, string RequestId,
    string RequestDigest, string? Supersedes, DateTimeOffset Created, bool Applied)
{
    public long Sequence { get; init; }
    public override string ToString() => nameof(RecoveryDisposition);
}

/// <summary>A reservation or claim one submission held, as released by a recovery.</summary>
internal sealed record HeldIdentity(string Identity, bool Claim, string Hash, string Endpoint);

/// <summary>A later submission of what an earlier conclusion had released.</summary>
/// <param name="State">Its state now, or <c>unidentified</c> when it has no intent.</param>
internal sealed record InterveningSubmission(string ExecutionId, string EntryId, string State, string? Quality,
    int? ProperCount, bool SameTitle, bool SameTorrent);

/// <summary>
/// What taking back a release would meet. A submission made after the one being corrected,
/// and not established as unsent, makes a contradiction: in which order Transmission got
/// them was never recorded, and the later one was admitted on a wrong premise.
/// </summary>
internal sealed record Restoration(InterveningSubmission[] Intervening, int HeldByOtherOwners)
{
    public bool Contradicts => Intervening.Length > 0 || HeldByOtherOwners > 0;
}

/// <summary>A recorded contradiction that still stands.</summary>
internal sealed record RecoveryContradiction(string ExecutionId, string EntryId, string DispositionId,
    string? ConfiguredSeries, string? CanonicalSeries, string? Episode, string? Quality, int? ProperCount,
    InterveningSubmission[] Intervening, int HeldByOtherOwners);

/// <summary>The ledger as the record of recovery.</summary>
internal interface IRecoveryLedger : IReleaseLedger
{
    IReadOnlyList<RecoveryDisposition> Dispositions(string owner);
    IReadOnlyList<HeldIdentity> Held(string executionId, string entryId);
    /// <summary>Submissions with a reservation and no intent, made before intents existed.</summary>
    IReadOnlyList<(string ExecutionId, string EntryId, string Hash, string Endpoint, int Identities)> UnintendedSubmissions(string owner);
    /// <summary>Task executions that sent entries and recorded no discovery batch.</summary>
    IReadOnlyList<ExecutionRecord> UnobservedExecutions(string owner);
    /// <summary>Records a decision whose effects are all outside this ledger, or none.</summary>
    void RecordDisposition(RecoveryDisposition disposition);
    void MarkApplied(string owner, string id);
    /// <summary>
    /// Records what an operator concluded about an uncertain submission and every effect of it
    /// on the ledger, in one transaction. The intent keeps its recorded state.
    /// </summary>
    void RecoverSubmission(RecoveryDisposition disposition, string executionId, string entryId, bool happened,
        ExecutionRecord receipt);
    /// <summary>What taking back the release that <paramref name="dispositionId"/> made would meet. Writes nothing.</summary>
    Restoration AssessRestoration(string owner, string executionId, string entryId, string dispositionId);
    IReadOnlyList<RecoveryContradiction> Contradictions(string owner);
    /// <summary>The submissions that hold a proper claim.</summary>
    IReadOnlySet<(string ExecutionId, string EntryId)> ClaimedSubmissions();
    /// <summary>Schedule occurrences that are running or need reconciliation.</summary>
    IReadOnlyList<(string Task, string State)> UnsettledOccurrences(string owner);
}

public sealed partial class ExecutionHistoryStore : IRecoveryLedger
{
    private const long RecoverySchemaVersion = 1;
    private const string DispositionColumns = "sequence,id,owner,operator,type,conflict_key,subject,evidence,revision," +
        "disposition,reason,request_id,request_digest,supersedes,created,applied";

    /// <summary>Adds the recovery tables. Nothing existing is read or changed.</summary>
    private static void InitializeRecoverySchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS recovery_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT version FROM recovery_schema WHERE id=1";
        var version = command.ExecuteScalar();
        if (version is not null && Convert.ToInt64(version, CultureInfo.InvariantCulture) != RecoverySchemaVersion)
            throw new InvalidDataException("Unsupported recovery schema version.");
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS recovery_dispositions(
                sequence INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, owner TEXT NOT NULL,
                operator TEXT NOT NULL, type TEXT NOT NULL, conflict_key TEXT NOT NULL, subject TEXT NOT NULL,
                evidence TEXT NOT NULL, revision TEXT NOT NULL, disposition TEXT NOT NULL, reason TEXT NOT NULL,
                request_id TEXT NOT NULL, request_digest TEXT NOT NULL, supersedes TEXT, created TEXT NOT NULL,
                applied INTEGER NOT NULL CHECK(applied IN (0,1)),
                UNIQUE(owner, request_id));
            CREATE TRIGGER IF NOT EXISTS recovery_disposition_final BEFORE UPDATE ON recovery_dispositions
            WHEN NOT (OLD.applied=0 AND NEW.applied=1 AND OLD.id=NEW.id AND OLD.owner=NEW.owner AND OLD.disposition=NEW.disposition
                AND OLD.conflict_key=NEW.conflict_key AND OLD.revision=NEW.revision AND OLD.reason=NEW.reason
                AND OLD.evidence=NEW.evidence AND OLD.operator=NEW.operator)
            BEGIN SELECT RAISE(ABORT,'recovery-disposition-is-final'); END;
            CREATE TRIGGER IF NOT EXISTS recovery_disposition_kept BEFORE DELETE ON recovery_dispositions
            BEGIN SELECT RAISE(ABORT,'recovery-disposition-is-final'); END;
            CREATE TABLE IF NOT EXISTS recovered_intents(
                execution_id TEXT NOT NULL, entry_id TEXT NOT NULL,
                outcome TEXT NOT NULL CHECK(outcome IN ('happened','not-happened')), disposition_id TEXT NOT NULL,
                PRIMARY KEY(execution_id, entry_id));
            CREATE TRIGGER IF NOT EXISTS recovered_intent_transitions BEFORE UPDATE ON recovered_intents
            WHEN NOT (OLD.outcome='not-happened' AND NEW.outcome='happened')
            BEGIN SELECT RAISE(ABORT,'recovered-intent-transition-not-allowed'); END;
            CREATE TRIGGER IF NOT EXISTS recovered_intent_kept BEFORE DELETE ON recovered_intents
            BEGIN SELECT RAISE(ABORT,'recovered-intent-is-final'); END;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM pragma_table_info('recovery_dispositions') ORDER BY cid)";
        if (command.ExecuteScalar() as string != DispositionColumns)
            throw new InvalidDataException("Unsupported recovery disposition table.");
        command.CommandText = "INSERT OR IGNORE INTO recovery_schema VALUES(1,1)";
        command.ExecuteNonQuery();
        // Conclusions recorded before the fence existed are fenced now.
        command.CommandText = "UPDATE submission_intent_schema SET version=2 WHERE id=1 AND version<2 AND EXISTS(SELECT 1 FROM recovered_intents)";
        command.ExecuteNonQuery();
        tx.Commit();
    }

    IReadOnlyList<RecoveryDisposition> IRecoveryLedger.Dispositions(string owner)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT " + DispositionColumns + " FROM recovery_dispositions WHERE owner=@owner ORDER BY sequence";
        command.Parameters.AddWithValue("@owner", owner);
        using var row = command.ExecuteReader();
        var result = new List<RecoveryDisposition>();
        while (row.Read())
            result.Add(new(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5),
                row.GetString(6), row.GetString(7), row.GetString(8), row.GetString(9), row.GetString(10), row.GetString(11),
                row.GetString(12), row.IsDBNull(13) ? null : row.GetString(13),
                DateTimeOffset.Parse(row.GetString(14), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                row.GetInt64(15) == 1)
            { Sequence = row.GetInt64(0) });
        return result;
    }

    IReadOnlyList<HeldIdentity> IRecoveryLedger.Held(string executionId, string entryId)
    {
        using var db = Open();
        return ReadHeld(db, null, executionId, entryId);
    }

    private static IReadOnlyList<HeldIdentity> ReadHeld(SqliteConnection db, SqliteTransaction? tx, string executionId, string entryId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT identity,0,hash,endpoint FROM submission_reservations WHERE execution_id=@execution AND entry_id=@entry
            UNION ALL
            SELECT c.identity,1,COALESCE(i.hash,''),COALESCE(i.endpoint,'') FROM episode_proper_claims c
                LEFT JOIN submission_intents i ON i.execution_id=c.execution_id AND i.entry_id=c.entry_id
                WHERE c.execution_id=@execution AND c.entry_id=@entry
            ORDER BY 1
            """;
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        using var row = command.ExecuteReader();
        var result = new List<HeldIdentity>();
        while (row.Read()) result.Add(new(row.GetString(0), row.GetInt64(1) == 1, row.GetString(2), row.GetString(3)));
        return result;
    }

    IReadOnlyList<(string ExecutionId, string EntryId, string Hash, string Endpoint, int Identities)> IRecoveryLedger.UnintendedSubmissions(string owner)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT r.execution_id,r.entry_id,MIN(r.hash),MIN(r.endpoint),COUNT(*) FROM submission_reservations r
            JOIN (SELECT id,owner FROM executions UNION SELECT id,owner FROM execution_safety_receipts) e ON e.id=r.execution_id
            LEFT JOIN submission_intents i ON i.execution_id=r.execution_id AND i.entry_id=r.entry_id
            WHERE e.owner=@owner AND i.execution_id IS NULL
            GROUP BY r.execution_id,r.entry_id ORDER BY r.execution_id,r.entry_id
            """;
        command.Parameters.AddWithValue("@owner", owner);
        using var row = command.ExecuteReader();
        var result = new List<(string, string, string, string, int)>();
        while (row.Read()) result.Add((row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt32(4)));
        return result;
    }

    IReadOnlyList<ExecutionRecord> IRecoveryLedger.UnobservedExecutions(string owner)
    {
        var receipts = ReplayReceipts(owner);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT execution_id FROM release_observation_batches WHERE owner=@owner " +
            "UNION SELECT execution_id FROM release_observation_predating";
        command.Parameters.AddWithValue("@owner", owner);
        var accounted = new HashSet<string>(StringComparer.Ordinal);
        using (var row = command.ExecuteReader())
            while (row.Read()) accounted.Add(row.GetString(0));
        return receipts.Where(receipt => receipt.Mode == "execute" && receipt.Origin != "manual" &&
            receipt.Entries.Length > 0 && !accounted.Contains(receipt.Id)).OrderBy(receipt => receipt.Id, StringComparer.Ordinal).ToArray();
    }

    void IRecoveryLedger.RecordDisposition(RecoveryDisposition disposition)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        InsertDisposition(db, tx, disposition);
        tx.Commit();
    }

    private static void InsertDisposition(SqliteConnection db, SqliteTransaction tx, RecoveryDisposition d)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        // One effective decision per conflict: the one being superseded must still be it.
        command.CommandText = "SELECT id FROM recovery_dispositions WHERE owner=@owner AND conflict_key=@key ORDER BY sequence DESC LIMIT 1";
        command.Parameters.AddWithValue("@owner", d.Owner);
        command.Parameters.AddWithValue("@key", d.Key);
        var latest = command.ExecuteScalar() as string;
        if (d.Supersedes is not null && d.Supersedes != latest) throw new InvalidOperationException("disposition-superseded-is-not-current");
        command.CommandText = """
            INSERT INTO recovery_dispositions(id,owner,operator,type,conflict_key,subject,evidence,revision,disposition,reason,
                request_id,request_digest,supersedes,created,applied)
            VALUES(@id,@owner,@operator,@type,@key,@subject,@evidence,@revision,@disposition,@reason,@request,@digest,@supersedes,@created,@applied)
            """;
        command.Parameters.Clear();
        foreach (var (name, value) in new (string, object?)[]
        {
            ("@id", d.Id), ("@owner", d.Owner), ("@operator", d.Operator), ("@type", d.Type), ("@key", d.Key),
            ("@subject", d.Subject), ("@evidence", d.Evidence), ("@revision", d.Revision), ("@disposition", d.Disposition),
            ("@reason", d.Reason), ("@request", d.RequestId), ("@digest", d.RequestDigest), ("@supersedes", d.Supersedes),
            ("@created", d.Created.ToString("O", CultureInfo.InvariantCulture)), ("@applied", d.Applied ? 1 : 0)
        })
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    void IRecoveryLedger.MarkApplied(string owner, string id)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE recovery_dispositions SET applied=1 WHERE owner=@owner AND id=@id AND applied=0";
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@id", id);
        command.ExecuteNonQuery();
    }

    void IRecoveryLedger.RecoverSubmission(RecoveryDisposition disposition, string executionId, string entryId, bool happened,
        ExecutionRecord receipt)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        command.Parameters.AddWithValue("@owner", disposition.Owner);
        command.CommandText = "SELECT i.state,r.outcome,r.disposition_id FROM submission_intents i LEFT JOIN recovered_intents r " +
            "ON r.execution_id=i.execution_id AND r.entry_id=i.entry_id WHERE i.execution_id=@execution AND i.entry_id=@entry AND i.owner=@owner";
        string state; string? recovered, previous;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw new InvalidOperationException("recovery-intent-unknown");
            (state, recovered, previous) = (row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2));
        }
        if (state != IntentOutcome.UncertainState) throw new InvalidOperationException("recovery-intent-not-uncertain");
        // A conclusion that it was not sent may later be corrected towards more protection;
        // never the other way, since what that released may be in use.
        if (recovered is not null && !(recovered == "not-happened" && happened && disposition.Supersedes == previous))
            throw new InvalidOperationException("recovery-already-decided");

        if (happened && recovered is not null)
        {
            // Assessed and made in this transaction. A contradiction does not stop the fact
            // from being recorded: it is recorded beside it, in the same append only record.
            var held = HeldBefore(db, tx, previous!);
            var restoration = Assess(db, tx, disposition.Owner, executionId, entryId, held);
            if (restoration.Contradicts) disposition = disposition with { Subject = WithContradiction(disposition.Subject, restoration) };
            Restore(db, tx, held, executionId, entryId);
        }
        InsertDisposition(db, tx, disposition);
        command.Parameters.AddWithValue("@disposition", disposition.Id);
        command.Parameters.AddWithValue("@outcome", happened ? "happened" : "not-happened");
        command.CommandText = recovered is null
            ? "INSERT INTO recovered_intents VALUES(@execution,@entry,@outcome,@disposition)"
            : "UPDATE recovered_intents SET outcome=@outcome,disposition_id=@disposition WHERE execution_id=@execution AND entry_id=@entry";
        command.ExecuteNonQuery();

        if (!happened)
            // Exactly what this submission holds. Another holder of the same episode keeps its own.
            DeleteReservations(db, tx, [.. ReadHeld(db, tx, executionId, entryId).Select(h => h.Identity).Distinct()], executionId, entryId);
        // From here the ledger says what a build without recovery would not read. Such a build
        // does read this version, and refuses the ledger instead of misreading it.
        using (var fence = db.CreateCommand())
        {
            fence.Transaction = tx;
            fence.CommandText = "UPDATE submission_intent_schema SET version=MAX(version,@version) WHERE id=1";
            fence.Parameters.AddWithValue("@version", RecoveredIntentSchemaVersion);
            fence.ExecuteNonQuery();
        }
        WriteReceipt(db, tx, disposition.Owner, receipt);
        tx.Commit();
    }

    /// <summary>What the earlier conclusion released, as its record holds it.</summary>
    private static HeldIdentity[] HeldBefore(SqliteConnection db, SqliteTransaction tx, string dispositionId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT evidence FROM recovery_dispositions WHERE id=@id";
        command.Parameters.AddWithValue("@id", dispositionId);
        using var document = JsonDocument.Parse((string)command.ExecuteScalar()!);
        return document.RootElement.GetProperty("held").Deserialize<HeldIdentity[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    /// <summary>
    /// Takes back the protection a submission had. Nothing of another submission is replaced
    /// or removed: where another holds a reservation now, this one stands beside it as a claim,
    /// which protects the identity just as well, also after the other is released.
    /// </summary>
    private static void Restore(SqliteConnection db, SqliteTransaction tx, HeldIdentity[] held, string executionId, string entryId)
    {
        foreach (var item in held)
        {
            var claim = item.Claim || IsHeld(db, tx, item.Identity);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = claim
                ? "INSERT OR IGNORE INTO episode_proper_claims VALUES(@identity,@execution,@entry)"
                : "INSERT INTO submission_reservations VALUES(@identity,@execution,@entry,@hash,@endpoint)";
            command.Parameters.AddWithValue("@identity", item.Identity);
            command.Parameters.AddWithValue("@execution", executionId);
            command.Parameters.AddWithValue("@entry", entryId);
            command.Parameters.AddWithValue("@hash", item.Hash);
            command.Parameters.AddWithValue("@endpoint", item.Endpoint);
            command.ExecuteNonQuery();
        }
    }

    private sealed record IntentRow(long Sequence, string Owner, string State, string? Configured, string? Canonical,
        string? Episode, string? Quality, int? ProperCount, string? TitleDigest, string Hash);

    private static IntentRow? ReadIntent(SqliteConnection db, SqliteTransaction tx, string executionId, string entryId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT i.sequence,i.owner,
                CASE r.outcome WHEN 'happened' THEN 'handed-off' WHEN 'not-happened' THEN 'not-submitted' ELSE i.state END,
                i.configured_series,i.canonical_series,i.episode,i.quality,i.proper_count,i.title_digest,i.hash
            FROM submission_intents i LEFT JOIN recovered_intents r ON r.execution_id=i.execution_id AND r.entry_id=i.entry_id
            WHERE i.execution_id=@execution AND i.entry_id=@entry
            """;
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        using var row = command.ExecuteReader();
        string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
        return row.Read()
            ? new(row.GetInt64(0), row.GetString(1), row.GetString(2), Text(3), Text(4), Text(5), Text(6),
                row.IsDBNull(7) ? null : row.GetInt32(7), Text(8), row.GetString(9))
            : null;
    }

    private static string? SeriesKey(IntentRow row) => (row.Canonical ?? row.Configured) is { } name
        ? Series.SeriesReader.NormalizeName(name) : null;

    /// <summary>
    /// The later submissions of what was released: whoever holds one of those identities now,
    /// and every later submission of the same episode of the same series, whatever the
    /// endpoint. Earlier holders are not intervening, and neither is a submission established
    /// as unsent.
    /// </summary>
    private static Restoration Assess(SqliteConnection db, SqliteTransaction tx, string owner, string executionId,
        string entryId, HeldIdentity[] held)
    {
        var self = ReadIntent(db, tx, executionId, entryId) ?? throw new InvalidOperationException("recovery-intent-unknown");
        var candidates = new SortedSet<(string Execution, string Entry)>();
        void Add(SqliteCommand command)
        {
            using var row = command.ExecuteReader();
            while (row.Read()) candidates.Add((row.GetString(0), row.GetString(1)));
        }
        foreach (var identity in held.Select(h => h.Identity).Distinct())
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT execution_id,entry_id FROM submission_reservations WHERE identity=@identity " +
                "UNION SELECT execution_id,entry_id FROM episode_proper_claims WHERE identity=@identity";
            command.Parameters.AddWithValue("@identity", identity);
            Add(command);
        }
        if (self.Episode is not null && SeriesKey(self) is not null)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT execution_id,entry_id FROM submission_intents WHERE owner=@owner AND sequence>@sequence AND episode=@episode";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@sequence", self.Sequence);
            command.Parameters.AddWithValue("@episode", self.Episode);
            using var row = command.ExecuteReader();
            var later = new List<(string, string)>();
            while (row.Read()) later.Add((row.GetString(0), row.GetString(1)));
            row.Close();
            foreach (var (execution, entry) in later)
                if (ReadIntent(db, tx, execution, entry) is { } other && SeriesKey(other) == SeriesKey(self))
                    candidates.Add((execution, entry));
        }
        candidates.Remove((executionId, entryId));
        var intervening = new List<InterveningSubmission>();
        var others = 0;
        foreach (var (execution, entry) in candidates)
        {
            var other = ReadIntent(db, tx, execution, entry);
            if (other is null) intervening.Add(new(execution, entry, "unidentified", null, null, false, false));
            else if (other.Sequence < self.Sequence || other.State == IntentOutcome.NotSubmittedState) continue;
            // Nothing of another owner is told beyond that there is one.
            else if (other.Owner != owner) others++;
            else intervening.Add(new(execution, entry, other.State, other.Quality, other.ProperCount,
                other.TitleDigest is not null && other.TitleDigest == self.TitleDigest, other.Hash == self.Hash));
        }
        return new([.. intervening], others);
    }

    private static string WithContradiction(string subject, Restoration restoration)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(subject)!.AsObject();
        node["contradiction"] = JsonSerializer.SerializeToNode(new
        {
            intervening = restoration.Intervening.Select(i => new { executionId = i.ExecutionId, entryId = i.EntryId }),
            heldByOtherOwners = restoration.HeldByOtherOwners
        });
        return node.ToJsonString();
    }

    Restoration IRecoveryLedger.AssessRestoration(string owner, string executionId, string entryId, string dispositionId)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        return Assess(db, tx, owner, executionId, entryId, HeldBefore(db, tx, dispositionId));
    }

    IReadOnlyList<RecoveryContradiction> IRecoveryLedger.Contradictions(string owner)
    {
        var dispositions = ((IRecoveryLedger)this).Dispositions(owner);
        var result = new List<RecoveryContradiction>();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        foreach (var disposition in dispositions.Where(d => d.Type == "uncertain-submission"))
        {
            using var subject = JsonDocument.Parse(disposition.Subject);
            if (!subject.RootElement.TryGetProperty("contradiction", out var recorded)) continue;
            var key = disposition.Key.Split(':');
            if (ReadIntent(db, tx, key[1], key[2]) is not { } self) continue;
            var others = recorded.GetProperty("heldByOtherOwners").GetInt32();
            var intervening = new List<InterveningSubmission>();
            foreach (var item in recorded.GetProperty("intervening").EnumerateArray())
            {
                var (execution, entry) = (item.GetProperty("executionId").GetString()!, item.GetProperty("entryId").GetString()!);
                var now = ReadIntent(db, tx, execution, entry);
                intervening.Add(new(execution, entry, now?.State ?? "unidentified", now?.Quality, now?.ProperCount,
                    now?.TitleDigest is not null && now.TitleDigest == self.TitleDigest, now?.Hash == self.Hash));
            }
            // Gone only when every later submission turns out never to have been sent.
            if (others > 0 || intervening.Any(i => i.State != IntentOutcome.NotSubmittedState))
                result.Add(new(key[1], key[2], disposition.Id, self.Configured, self.Canonical, self.Episode, self.Quality,
                    self.ProperCount, [.. intervening], others));
        }
        return result;
    }

    IReadOnlySet<(string ExecutionId, string EntryId)> IRecoveryLedger.ClaimedSubmissions()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT DISTINCT execution_id,entry_id FROM episode_proper_claims";
        using var row = command.ExecuteReader();
        var result = new HashSet<(string, string)>();
        while (row.Read()) result.Add((row.GetString(0), row.GetString(1)));
        return result;
    }

    IReadOnlyList<(string Task, string State)> IRecoveryLedger.UnsettledOccurrences(string owner)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT task,state FROM schedule_occurrences WHERE owner=@owner AND state IN ('Claimed','Running','ReconciliationRequired')";
        command.Parameters.AddWithValue("@owner", owner);
        using var row = command.ExecuteReader();
        var result = new List<(string, string)>();
        while (row.Read()) result.Add((row.GetString(0), row.GetString(1)));
        return result;
    }

}
