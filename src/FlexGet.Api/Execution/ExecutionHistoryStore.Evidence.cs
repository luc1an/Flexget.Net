using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

/// <summary>One release this application knows Transmission has, as its intent recorded it.</summary>
internal sealed record ConfirmedHandoff(long Sequence, string? ConfiguredSeries, string? CanonicalSeries, string Episode,
    string? Quality, int? ProperCount, string? TitleDigest, string? Execution = null)
{
    public override string ToString() => nameof(ConfirmedHandoff);
}

/// <summary>What the ledger knows that acceptance has to take into account.</summary>
internal sealed record EvidenceWatermark(long Intent, long Observation);

internal interface IExecutionEvidence
{
    string Identity(string value);

    /// <summary>
    /// The confirmed task handoffs of one owner to one Transmission endpoint. Reserved,
    /// uncertain and not-submitted intents, manual adds, reservations without an intent and
    /// everything of another owner or endpoint are not among them.
    /// </summary>
    IReadOnlyList<ConfirmedHandoff> ConfirmedHandoffs(string owner, string endpoint, int limit);

    /// <summary>
    /// The latest intent and observation of the ledger, so that evidence can later be read as
    /// it was at this moment. Reading it writes nothing.
    /// </summary>
    EvidenceWatermark Watermark();

    /// <summary>The releases of a task its content filter rejected under this configuration.</summary>
    IReadOnlySet<string> ContentRejections(string owner, string task, string configuration);

    void RememberContentRejection(string owner, string task, string configuration, string release);

    /// <summary>What a task rejected under another configuration is forgotten, as pinned FlexGet does.</summary>
    void ForgetContentRejections(string owner, string task, string configuration);
}

public sealed partial class ExecutionHistoryStore : IExecutionEvidence
{
    private const long RejectionSchemaVersion = 1;
    private const string RejectionColumns = "owner,task,configuration,release,recorded";

    private static void InitializeRejectionSchema(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS content_rejection_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT version FROM content_rejection_schema WHERE id=1";
        var version = command.ExecuteScalar();
        if (version is not null && Convert.ToInt64(version, CultureInfo.InvariantCulture) != RejectionSchemaVersion)
            throw new InvalidDataException("Unsupported content rejection schema version.");
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS content_rejections(
                owner TEXT NOT NULL, task TEXT NOT NULL, configuration TEXT NOT NULL, release TEXT NOT NULL,
                recorded TEXT NOT NULL, PRIMARY KEY(owner, task, release));
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM pragma_table_info('content_rejections') ORDER BY cid)";
        if (command.ExecuteScalar() as string != RejectionColumns)
            throw new InvalidDataException("Unsupported content rejection table.");
        command.CommandText = "INSERT OR IGNORE INTO content_rejection_schema VALUES(1,1)";
        command.ExecuteNonQuery();
        tx.Commit();
    }

    IReadOnlyList<ConfirmedHandoff> IExecutionEvidence.ConfirmedHandoffs(string owner, string endpoint, int limit)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT i.sequence,i.configured_series,i.canonical_series,i.episode,i.quality,i.proper_count,i.title_digest,i.execution_id
            FROM submission_intents i LEFT JOIN recovered_intents r ON r.execution_id=i.execution_id AND r.entry_id=i.entry_id
            WHERE i.owner=@owner AND i.endpoint=@endpoint AND (i.state='handed-off' OR r.outcome='happened') AND i.kind='task' AND i.episode IS NOT NULL
            ORDER BY i.sequence LIMIT @limit
            """;
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@endpoint", endpoint);
        command.Parameters.AddWithValue("@limit", limit);
        using var row = command.ExecuteReader();
        string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
        var result = new List<ConfirmedHandoff>();
        while (row.Read())
            result.Add(new(row.GetInt64(0), Text(1), Text(2), row.GetString(3), Text(4), row.IsDBNull(5) ? null : row.GetInt32(5), Text(6), Text(7)));
        return result;
    }

    IReadOnlySet<string> IExecutionEvidence.ContentRejections(string owner, string task, string configuration)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT release FROM content_rejections WHERE owner=@owner AND task=@task AND configuration=@configuration";
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@task", task);
        command.Parameters.AddWithValue("@configuration", configuration);
        using var row = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (row.Read()) result.Add(row.GetString(0));
        return result;
    }

    void IExecutionEvidence.RememberContentRejection(string owner, string task, string configuration, string release)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO content_rejections VALUES(@owner,@task,@configuration,@release,@recorded)";
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@task", task);
        command.Parameters.AddWithValue("@configuration", configuration);
        command.Parameters.AddWithValue("@release", release);
        command.Parameters.AddWithValue("@recorded", scheduleClock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    void IExecutionEvidence.ForgetContentRejections(string owner, string task, string configuration)
    {
        using var mutation = Mutation();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM content_rejections WHERE owner=@owner AND task=@task AND configuration<>@configuration";
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@task", task);
        command.Parameters.AddWithValue("@configuration", configuration);
        command.ExecuteNonQuery();
    }

    EvidenceWatermark IExecutionEvidence.Watermark()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT (SELECT COALESCE(MAX(sequence),0) FROM submission_intents)," +
            "(SELECT COALESCE(MAX(sequence),0) FROM release_observations)";
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt64(0), row.GetInt64(1));
    }
}
