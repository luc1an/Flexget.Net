using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

/// <summary>One recorded decision of which history executes for the installation (S1D).</summary>
/// <param name="Authority"><c>legacy</c>, <c>activating</c> or <c>native</c>.</param>
/// <param name="Body">The transition result, as JSON: what was checked and stated.</param>
/// <param name="Owner">The one account whose history was imported and which alone executes natively (S1D.1).</param>
/// <param name="Boundary">
/// The last submission intent sequence before native authority (S1D.1): a later one was acquired
/// under it. The sequence is the ledger's own and never runs backwards, unlike a clock.
/// </param>
internal sealed record InstallationAuthorityRecord(long Sequence, string Authority, string Operator, string Body, DateTimeOffset Recorded,
    string? Owner, long? Boundary);

/// <summary>
/// The installation's execution authority (S1D), in the ledger that holds every submission, so a
/// restored copy of either store is told apart by the pairing checkpoint that activation advances.
/// It is append-only: the current authority is the last row, and nothing but an operator's
/// transition writes one. Without a row the installation executes from the Python library.
/// </summary>
public sealed partial class ExecutionHistoryStore
{
    internal const string LegacyAuthority = "legacy", ActivatingAuthority = "activating", NativeAuthority = "native";

    private static void InitializeInstallationSchema(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS installation_authority(
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                authority TEXT NOT NULL CHECK(authority IN ('legacy','activating','native')),
                operator TEXT NOT NULL, body TEXT NOT NULL, recorded TEXT NOT NULL,
                owner TEXT, boundary INTEGER,
                CHECK(authority<>'native' OR (owner IS NOT NULL AND boundary IS NOT NULL)));
            CREATE TRIGGER IF NOT EXISTS installation_authority_no_update BEFORE UPDATE ON installation_authority
            BEGIN SELECT RAISE(ABORT,'installation-authority-is-final'); END;
            CREATE TRIGGER IF NOT EXISTS installation_authority_no_delete BEFORE DELETE ON installation_authority
            BEGIN SELECT RAISE(ABORT,'installation-authority-is-final'); END;
            """;
        command.ExecuteNonQuery();
    }

    private static InstallationAuthorityRecord? ReadInstallationAuthority(SqliteConnection db, SqliteTransaction? tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT sequence,authority,operator,body,recorded,owner,boundary FROM installation_authority ORDER BY sequence DESC LIMIT 1";
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3),
            DateTimeOffset.Parse(row.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            row.IsDBNull(5) ? null : row.GetString(5), row.IsDBNull(6) ? null : row.GetInt64(6)) : null;
    }

    /// <summary>The installation's current execution authority, or null when none was ever recorded.</summary>
    internal InstallationAuthorityRecord? InstallationAuthority()
    {
        using var db = Open();
        return ReadInstallationAuthority(db, null);
    }

    /// <summary>Records a transition of the installation's execution authority.</summary>
    /// <param name="owner">For native authority: the account that alone executes natively.</param>
    /// <param name="boundary">For native authority: the last intent sequence acquired before it.</param>
    internal void RecordInstallationAuthority(string authority, string operatorId, string body, string? owner = null, long? boundary = null)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO installation_authority(authority,operator,body,recorded,owner,boundary) " +
            "VALUES(@authority,@operator,@body,@recorded,@owner,@boundary)";
        command.Parameters.AddWithValue("@authority", authority);
        command.Parameters.AddWithValue("@operator", operatorId);
        command.Parameters.AddWithValue("@body", body);
        command.Parameters.AddWithValue("@recorded", scheduleClock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@owner", (object?)owner ?? DBNull.Value);
        command.Parameters.AddWithValue("@boundary", (object?)boundary ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>The ledger's acquisition watermark: the last submission intent sequence, or 0.</summary>
    internal long IntentWatermark()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(sequence),0) FROM submission_intents";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Why the installation's authority admits no new external acquisition for this owner now, or
    /// null (S1D.1). Read inside the transaction of the last boundary before a remote add, so a
    /// plan, a schedule or a manual addition prepared earlier is refused as well.
    /// </summary>
    private static string? AuthorityAdmission(SqliteConnection db, SqliteTransaction? tx, string owner) =>
        ReadInstallationAuthority(db, tx) switch
        {
            { Authority: ActivatingAuthority } => "execution-authority-suspended",
            { Authority: NativeAuthority, Owner: { } migrated } when migrated != owner => "native-execution-owner-restricted",
            _ => OutstandingSeriesAuthority(db, tx)
        };

    /// <summary>
    /// Why the installation admits no new acquisition for this owner, or null (S1D.1, S2A): read
    /// before anything is reserved, so a refused one leaves no reservation. The send boundary reads
    /// it again in its own transaction.
    /// </summary>
    internal string? InstallationAdmission(string owner)
    {
        using var db = Open();
        return AuthorityAdmission(db, null, owner);
    }

    /// <summary>Submissions of any owner still reserved or uncertain, and not concluded by an operator.</summary>
    internal int UnsettledSubmissions()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM submission_intents i LEFT JOIN recovered_intents r ON r.execution_id=i.execution_id AND r.entry_id=i.entry_id " +
            "WHERE i.state IN ('reserved','uncertain') AND r.outcome IS NULL";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>The schedule occurrences that are claimed, running or awaiting reconciliation.</summary>
    internal int UnsettledOccurrences()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM schedule_occurrences WHERE state IN ('Claimed','Running','ReconciliationRequired')";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
