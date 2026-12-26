using FlexGet.Persistence;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>What the stored import records of one owner say about a source.</summary>
    /// <param name="TotalRuns">The runs of the owner that recorded a source fingerprint.</param>
    /// <param name="LatestCompletedFingerprint">The fingerprint of the latest completed run, if any.</param>
    /// <param name="ImportedSeries">The native series with a provenance of the origin.</param>
    /// <param name="ImportedSeriesAbsent">Those none of whose names is in the source, or null when the names were not given.</param>
    internal sealed record NativeImportEvidence(int TotalRuns, int RunsWithFingerprint, int CompletedRunsWithFingerprint,
        string? LatestCompletedFingerprint, int ImportedSeries, int? ImportedSeriesAbsent);

    public sealed partial class NativeStateStore
    {
        /// <summary>
        /// Reads the import records of a native state database <b>without opening a store</b>.
        /// Opening a store creates and migrates the database; this only ever reads, over a
        /// read-only connection in one transaction.
        /// </summary>
        /// <param name="sourceNames">The normalized names a source resolves, when they are known.</param>
        /// <exception cref="InvalidDataException">Not a readable state database of the current version.</exception>
        internal static NativeImportEvidence ReadImportEvidence(string statePath, string owner, string? fingerprint,
            IReadOnlySet<string>? sourceNames, string origin, string cursorPrefix, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            try
            {
                // A write-ahead database would need its sidecar files, which a reader may create.
                using (var file = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var header = new byte[20];
                    file.ReadExactly(header);
                    if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1)
                        throw new InvalidDataException("The state database cannot be read without writing.");
                }
                using var db = ReadOnlyDatabase.Open(statePath);
                using var interrupt = cancellation.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
                using (var pragma = db.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF";
                    pragma.ExecuteNonQuery();
                }
                using var transaction = db.BeginTransaction(deferred: true);

                SqliteCommand Command(string sql)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var command = db.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = sql;
                    command.Parameters.AddWithValue("@owner", owner);
                    command.Parameters.AddWithValue("@origin", origin);
                    command.Parameters.AddWithValue("@cursor", cursorPrefix);
                    command.Parameters.AddWithValue("@fingerprint", (object?)fingerprint ?? DBNull.Value);
                    return command;
                }

                using (var version = Command("SELECT version FROM native_schema_meta WHERE id=1"))
                    if (version.ExecuteScalar() is not long found || found != NativeStateSchema.CurrentVersion)
                        throw new InvalidDataException("The state database is not of the current schema version.");

                int total, matching, completed;
                using (var runs = Command("""
                    SELECT COUNT(*), COALESCE(SUM(source_fingerprint=@fingerprint),0),
                        COALESCE(SUM(source_fingerprint=@fingerprint AND status='completed'),0)
                    FROM native_import_runs WHERE owner=@owner AND source_fingerprint IS NOT NULL
                    """))
                using (var row = runs.ExecuteReader())
                {
                    row.Read();
                    (total, matching, completed) = (row.GetInt32(0), row.GetInt32(1), row.GetInt32(2));
                }
                string? latest;
                using (var command = Command("""
                    SELECT source_fingerprint FROM native_import_runs
                    WHERE owner=@owner AND status='completed' AND source_fingerprint IS NOT NULL ORDER BY rowid DESC LIMIT 1
                    """))
                    latest = command.ExecuteScalar() as string;

                // The series a name of the source reaches through an alias. The canonical name
                // is compared below.
                var reached = new HashSet<string>(StringComparer.Ordinal);
                if (sourceNames is not null)
                    using (var command = Command("SELECT series_id,normalized FROM native_series_alias WHERE owner=@owner"))
                    using (var row = command.ExecuteReader())
                        while (row.Read())
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (sourceNames.Contains(row.GetString(1))) reached.Add(row.GetString(0));
                        }

                var imported = 0;
                var absent = 0;
                using (var command = Command("SELECT s.id,s.normalized_name FROM native_series AS s" + FromOriginFilter))
                using (var row = command.ExecuteReader())
                    while (row.Read())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        imported++;
                        if (sourceNames is not null && !sourceNames.Contains(row.GetString(1)) && !reached.Contains(row.GetString(0)))
                            absent++;
                    }
                return new(total, matching, completed, latest, imported, sourceNames is null ? null : absent);
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new InvalidDataException("The state database could not be read.", e);
            }
        }
    }
}
