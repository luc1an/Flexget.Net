using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution
{
    /// <summary>
    /// Who asked for one series import and how it ended. The import run in the native store
    /// says what was read and written; this says who requested it.
    /// </summary>
    /// <param name="Operator">The stable principal identifier of the requester.</param>
    /// <param name="RunId">The native import run, or null when none was started or linked.</param>
    /// <param name="Outcome">Null until the request finished. A restart never fills it in.</param>
    /// <param name="Summary">Bounded counts and codes as JSON.</param>
    internal sealed record SeriesImportAudit(string RequestId, string Owner, string Operator, string SourceKind,
        DateTimeOffset Requested, string? RunId, string? SourceFingerprint, string? GenerationId,
        DateTimeOffset? Finished, string? Outcome, string? Summary);

    /// <summary>The durable operator audit of series imports, kept in the application ledger.</summary>
    internal interface ISeriesImportAudit
    {
        /// <summary>Records a request before anything is imported.</summary>
        void BeginSeriesImport(string requestId, string owner, string operatorId, string sourceKind, DateTimeOffset requested);
        /// <summary>Links the request to its run. Throws when the request cannot be linked.</summary>
        void AttributeSeriesImport(string requestId, string owner, string runId, string? sourceFingerprint);
        /// <summary>Records the end of a request. A finished record is never rewritten.</summary>
        void FinishSeriesImport(string requestId, string owner, string outcome, string? generationId, string? summary, DateTimeOffset finished);
        /// <summary>One page of the requests of an owner, newest first, and their total number.</summary>
        (SeriesImportAudit[] Items, int Total) SeriesImports(string owner, int page, int perPage);
    }

    public sealed partial class ExecutionHistoryStore : ISeriesImportAudit
    {
        private const int ImportAuditSchemaVersion = 1;
        private const int MaximumImportSummary = 8192;

        /// <summary>
        /// Adds the audit table to a ledger that lacks it, in one transaction. Existing rows are
        /// not touched. A version this build does not know is refused.
        /// </summary>
        private static void InitializeImportAuditSchema(SqliteConnection db)
        {
            using var tx = db.BeginTransaction(deferred: false);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "CREATE TABLE IF NOT EXISTS series_import_audit_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT version FROM series_import_audit_schema WHERE id=1";
            var version = command.ExecuteScalar();
            if (version is not null && Convert.ToInt64(version, CultureInfo.InvariantCulture) != ImportAuditSchemaVersion)
                throw new InvalidDataException("Unsupported series import audit schema version.");
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS series_import_audit(
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                    request_id TEXT NOT NULL UNIQUE, owner TEXT NOT NULL, operator TEXT NOT NULL,
                    operation TEXT NOT NULL CHECK(operation='series-import'),
                    source_kind TEXT NOT NULL CHECK(source_kind IN ('mounted','uploaded')),
                    requested TEXT NOT NULL, run_id TEXT, source_fingerprint TEXT, generation_id TEXT,
                    finished TEXT, outcome TEXT, summary TEXT,
                    CHECK((finished IS NULL) = (outcome IS NULL)));
                CREATE INDEX IF NOT EXISTS series_import_audit_owner ON series_import_audit(owner, sequence);
                CREATE TRIGGER IF NOT EXISTS series_import_audit_finished BEFORE UPDATE ON series_import_audit
                WHEN OLD.finished IS NOT NULL
                BEGIN SELECT RAISE(ABORT,'series-import-audit-is-final'); END;
                INSERT OR IGNORE INTO series_import_audit_schema VALUES(1,1);
                """;
            command.ExecuteNonQuery();
            tx.Commit();
        }

        void ISeriesImportAudit.BeginSeriesImport(string requestId, string owner, string operatorId, string sourceKind,
            DateTimeOffset requested) => WriteImportAudit("""
                INSERT INTO series_import_audit(request_id,owner,operator,operation,source_kind,requested)
                VALUES(@request,@owner,@operator,'series-import',@kind,@requested)
                """, ("@request", requestId), ("@owner", owner), ("@operator", operatorId), ("@kind", sourceKind),
                ("@requested", ImportStamp(requested)));

        void ISeriesImportAudit.AttributeSeriesImport(string requestId, string owner, string runId, string? sourceFingerprint) =>
            WriteImportAudit("""
                UPDATE series_import_audit SET run_id=@run, source_fingerprint=@fingerprint
                WHERE request_id=@request AND owner=@owner AND run_id IS NULL AND finished IS NULL
                """, ("@request", requestId), ("@owner", owner), ("@run", runId), ("@fingerprint", sourceFingerprint));

        void ISeriesImportAudit.FinishSeriesImport(string requestId, string owner, string outcome, string? generationId,
            string? summary, DateTimeOffset finished)
        {
            if (summary is { Length: > MaximumImportSummary }) summary = null;
            WriteImportAudit("""
                UPDATE series_import_audit SET finished=@finished, outcome=@outcome, generation_id=@generation, summary=@summary
                WHERE request_id=@request AND owner=@owner AND finished IS NULL
                """, ("@request", requestId), ("@owner", owner), ("@outcome", outcome), ("@generation", generationId),
                ("@summary", summary), ("@finished", ImportStamp(finished)));
        }

        (SeriesImportAudit[] Items, int Total) ISeriesImportAudit.SeriesImports(string owner, int page, int perPage)
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            using var count = db.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM series_import_audit WHERE owner=@owner";
            count.Parameters.AddWithValue("@owner", owner);
            var total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT request_id,owner,operator,source_kind,requested,run_id,source_fingerprint,generation_id,finished,outcome,summary
                FROM series_import_audit WHERE owner=@owner ORDER BY sequence DESC LIMIT @limit OFFSET @offset
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@limit", perPage);
            command.Parameters.AddWithValue("@offset", (long)(page - 1) * perPage);
            using var row = command.ExecuteReader();
            var items = new List<SeriesImportAudit>();
            string? Text(int index) => row.IsDBNull(index) ? null : row.GetString(index);
            DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            while (row.Read())
                items.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), Time(row.GetString(4)),
                    Text(5), Text(6), Text(7), Text(8) is { } finished ? Time(finished) : null, Text(9), Text(10)));
            return ([.. items], total);
        }

        private static string ImportStamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        /// <summary>One audit write. A write that changes no row is a refusal, never silent.</summary>
        private void WriteImportAudit(string sql, params (string Name, string? Value)[] parameters)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The series import audit was not written.");
        }
    }
}
