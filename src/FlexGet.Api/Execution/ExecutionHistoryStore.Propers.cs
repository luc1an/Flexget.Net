using System.Globalization;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

/// <summary>Why a reservation of these identities would be refused, without making one.</summary>
internal interface IProperReservations
{
    /// <summary>Null when <see cref="IExecutionHistoryStore.Reserve"/> would admit the submission.</summary>
    string? ReservationRefusal(string[] identities, SubmissionIntent intent);
}

/// <summary>
/// A higher proper of an episode this ledger already handed to Transmission. The earlier
/// reservation stays as it is; the later submission holds a claim beside it.
/// </summary>
public sealed partial class ExecutionHistoryStore : IProperReservations
{
    private const long ClaimSchemaVersion = 1;
    private const string ClaimColumns = "identity,execution_id,entry_id";
    private const string HeldRefusal = "durable-submission-reservation-present";

    /// <summary>Adds the claim table to a ledger that lacks it. No existing row is read or changed.</summary>
    private static void InitializeClaimSchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS episode_claim_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT version FROM episode_claim_schema WHERE id=1";
        var version = command.ExecuteScalar();
        if (version is not null && Convert.ToInt64(version, CultureInfo.InvariantCulture) != ClaimSchemaVersion)
            throw new InvalidDataException("Unsupported episode claim schema version.");
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS episode_proper_claims(
                identity TEXT NOT NULL, execution_id TEXT NOT NULL, entry_id TEXT NOT NULL,
                PRIMARY KEY(identity, execution_id, entry_id));
            CREATE INDEX IF NOT EXISTS episode_proper_claims_entry ON episode_proper_claims(execution_id,entry_id);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM pragma_table_info('episode_proper_claims') ORDER BY cid)";
        if (command.ExecuteScalar() as string != ClaimColumns)
            throw new InvalidDataException("Unsupported episode claim table.");
        command.CommandText = "INSERT OR IGNORE INTO episode_claim_schema VALUES(1,1)";
        command.ExecuteNonQuery();
        tx.Commit();
    }

    string? IProperReservations.ReservationRefusal(string[] identities, SubmissionIntent intent)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var held = identities.Distinct().Where(identity => IsHeld(db, tx, identity)).ToArray();
        return held.Length == 0 ? null : Refusal(db, tx, held, intent);
    }

    private static bool IsHeld(SqliteConnection db, SqliteTransaction tx, string identity)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM submission_reservations WHERE identity=@identity " +
            "UNION ALL SELECT 1 FROM episode_proper_claims WHERE identity=@identity LIMIT 1";
        command.Parameters.AddWithValue("@identity", identity);
        return command.ExecuteScalar() is not null;
    }

    private sealed record Holder(string? Owner, string? Kind, string? State, string? Endpoint, string? Episode, string? Quality, long? ProperCount);

    /// <summary>
    /// Null only when every held identity is an episode of this submission and every holder of
    /// it is a confirmed earlier handoff this submission is a higher proper of. Anything not
    /// established refuses.
    /// </summary>
    private static string? Refusal(SqliteConnection db, SqliteTransaction tx, string[] held, SubmissionIntent? intent)
    {
        if (intent is not { Kind: "task", Proper: { } proper } || held.Any(identity => !proper.EpisodeIdentities.Contains(identity)))
            return HeldRefusal;
        var release = intent.Release;
        if (release is not { Episode: not null, Quality: not null, ProperCount: > 0 }) return HeldRefusal;

        var holders = new Dictionary<(string, string), Holder>();
        foreach (var identity in held)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT r.execution_id,r.entry_id,i.owner,i.kind,
                    CASE o.outcome WHEN 'happened' THEN 'handed-off' WHEN 'not-happened' THEN 'not-submitted' ELSE i.state END,
                    i.endpoint,i.episode,i.quality,i.proper_count
                FROM (SELECT execution_id,entry_id FROM submission_reservations WHERE identity=@identity
                    UNION SELECT execution_id,entry_id FROM episode_proper_claims WHERE identity=@identity) r
                LEFT JOIN submission_intents i ON i.execution_id=r.execution_id AND i.entry_id=r.entry_id
                LEFT JOIN recovered_intents o ON o.execution_id=r.execution_id AND o.entry_id=r.entry_id
                """;
            command.Parameters.AddWithValue("@identity", identity);
            using var row = command.ExecuteReader();
            string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
            while (row.Read())
                holders[(row.GetString(0), row.GetString(1))] = new(Text(2), Text(3), Text(4), Text(5), Text(6), Text(7),
                    row.IsDBNull(8) ? null : row.GetInt64(8));
        }

        var confirmed = new List<(string Quality, long ProperCount)>();
        foreach (var holder in holders.Values)
        {
            // Made before intents existed: what it holds is not known and is not guessed.
            if (holder.State is null) return "proper-blocked-unidentified-reservation";
            // Established not to have been sent: it is no earlier download of anything.
            if (holder.State == IntentOutcome.NotSubmittedState) continue;
            if (holder.Owner != intent.Owner) return "proper-blocked-other-owner";
            if (holder.State != IntentOutcome.HandedOffState) return "proper-awaits-confirmed-submission";
            if (holder.Kind != "task" || holder.Episode != release.Episode || holder.Quality is null || holder.ProperCount is null)
                return "proper-blocked-unidentified-reservation";
            confirmed.Add((holder.Quality, holder.ProperCount.Value));
        }

        if (confirmed.Count == 0) return HeldRefusal;
        // A quality the imported history holds as downloaded counts beside the holders: its
        // proper is no upgrade, and has to exceed that count too.
        var same = confirmed.Concat(proper.Downloaded.Select(item => (item.Quality, ProperCount: (long)item.ProperCount)))
            .Where(item => NativeStateStore.SameQuality(item.Quality, release.Quality)).ToArray();
        // Another quality is never an upgrade here.
        if (same.Length == 0) return "proper-of-another-quality";
        if (release.ProperCount <= same.Max(item => item.ProperCount)) return HeldRefusal;
        return proper.PropersAllowed ? null : "propers-disabled";
    }

    private static void InsertClaim(SqliteConnection db, SqliteTransaction tx, string identity, string executionId, string entryId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO episode_proper_claims VALUES(@identity,@execution,@entry)";
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId);
        command.ExecuteNonQuery();
    }
}
