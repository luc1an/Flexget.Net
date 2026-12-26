using System.Globalization;
using FlexGet.Api.Import;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>Which run imported the shared history of an owner, and whether it completed (S1C).</summary>
    /// <param name="RunCompleted">Whether the import run that published it completed (S1C.1).</param>
    /// <param name="Applicable">
    /// Whether it is evidence of the current source (S1C.1): the run read the bytes it records and
    /// belongs to the owner's current source generation.
    /// </param>
    internal sealed record NativeSharedHistory(string RunId, bool Complete, string? SeenState, string? FailureState,
        int SeenRows, int FailureRows, int RefusedRows, string? SourceFingerprint, bool RunCompleted = false, bool Applicable = false)
    {
        /// <summary>Published, by an import that completed, of the current source. Nothing else is read.</summary>
        internal bool Usable => Complete && RunCompleted && Applicable;
    }

    public sealed partial class NativeStateStore
    {
        internal const int MaximumSharedMatches = 4096;

        /// <summary>
        /// Marks the shared history of an owner as being imported by this run, before the run
        /// writes anything. Until <see cref="PublishSharedHistory"/> completes it, nothing reads it
        /// as complete: an interrupted or abandoned run leaves it importing. No decision evidence
        /// changes here: an evaluation reads the state itself and is withheld while it is importing.
        /// </summary>
        internal void BeginSharedHistory(string owner, string runId)
        {
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO native_shared_history(owner,run_id,state,recorded) VALUES(@owner,@run,'importing',@now)
                    ON CONFLICT(owner) DO UPDATE SET run_id=excluded.run_id, state='importing', recorded=excluded.recorded
                    """;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@run", runId);
                command.Parameters.AddWithValue("@now", Stamp(timeProvider.GetUtcNow()));
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        internal const string SharedHistorySuperseded = "shared-history-superseded";

        /// <summary>
        /// Whether any account of the installation ever imported from a Python library (S1D.1): an
        /// import run, a source generation or a shared history. Only without any is it fresh.
        /// </summary>
        internal bool AnyImportEvidence()
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM native_import_runs) OR EXISTS(SELECT 1 FROM native_source_generation) " +
                "OR EXISTS(SELECT 1 FROM native_shared_history)";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        }

        /// <summary>
        /// Publishes what this run read as the imported shared history of an owner and completes it,
        /// in one transaction. Only the run that began it can; a later run has taken over otherwise.
        /// A source that is not a later state of the imported one is refused (S1C.1,
        /// <see cref="SourceContinuity.SharedContradiction"/>) and nothing is written. When the rows
        /// are exactly the stored rows, including retry times converted with the zone of this run
        /// (S1C.1), they are kept and no decision evidence changes. The native rows are never touched.
        /// A completed shared history is still only used once its run completes (<see cref="NativeSharedHistory.Usable"/>).
        /// </summary>
        /// <param name="acknowledged">An operator's acknowledgement of imported seen records that left the source (S1D).</param>
        /// <returns>Null when published; otherwise why not, with what would acknowledge it.</returns>
        internal (string Code, string? Acknowledgement, int Missing)? PublishSharedHistory(string owner, string runId, SharedHistoryExtract extract,
            string? acknowledged = null)
        {
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            SqliteCommand Command(string sql)
            {
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                return command;
            }
            string? storedSeenState, storedFailureState;
            using (var current = Command("SELECT seen_state,failure_state FROM native_shared_history WHERE owner=@owner AND run_id=@run AND state='importing'"))
            {
                current.Parameters.AddWithValue("@run", runId);
                using var row = current.ExecuteReader();
                if (!row.Read()) return (SharedHistorySuperseded, null, 0);
                (storedSeenState, storedFailureState) = (row.IsDBNull(0) ? null : row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1));
            }
            var seen = new List<SharedSeenRow>();
            using (var read = Command("SELECT field_id,record,feed,local,added,field,value_hash,refusal FROM native_shared_seen WHERE owner=@owner ORDER BY field_id"))
            using (var row = read.ExecuteReader())
                while (row.Read()) seen.Add(SeenRow(row));
            var failures = new List<SharedFailureRow>();
            using (var read = Command("SELECT failure_id,title,url_hash,count,retry_at,refusal FROM native_shared_failure WHERE owner=@owner ORDER BY failure_id"))
            using (var row = read.ExecuteReader())
                while (row.Read()) failures.Add(FailureRow(row));
            if (SourceContinuity.SharedContradiction(seen, failures, extract, acknowledged) is { } contradiction) return contradiction;

            // S1D.1: a part the source does not hold as imported (missing or unsupported) keeps the rows
            // established before as its continuity baseline; its state still makes it unusable.
            IReadOnlyList<SharedSeenRow> nextSeen = extract.SeenState == LegacySharedHistory.Imported ? extract.Seen : seen;
            IReadOnlyList<SharedFailureRow> nextFailures = extract.FailureState == LegacySharedHistory.Imported ? extract.Failures : failures;
            var unchanged = storedSeenState == extract.SeenState && storedFailureState == extract.FailureState &&
                seen.SequenceEqual(nextSeen) && failures.SequenceEqual(nextFailures);
            if (!unchanged)
            {
                using (var clear = Command("DELETE FROM native_shared_seen WHERE owner=@owner; DELETE FROM native_shared_failure WHERE owner=@owner"))
                    clear.ExecuteNonQuery();
                using (var insert = Command("INSERT INTO native_shared_seen VALUES(@owner,@id,@record,@feed,@local,@added,@field,@hash,@refusal)"))
                {
                    var p = new[] { "@id", "@record", "@feed", "@local", "@added", "@field", "@hash", "@refusal" }
                        .ToDictionary(name => name, name => insert.Parameters.Add(name, SqliteType.Text));
                    foreach (var row in nextSeen)
                    {
                        p["@id"].Value = row.FieldId; p["@record"].Value = (object?)row.Record ?? DBNull.Value;
                        p["@feed"].Value = (object?)row.Feed ?? DBNull.Value; p["@local"].Value = row.Local is { } local ? (local ? 1 : 0) : DBNull.Value;
                        p["@added"].Value = (object?)row.Added ?? DBNull.Value; p["@field"].Value = (object?)row.Field ?? DBNull.Value;
                        p["@hash"].Value = row.ValueHash; p["@refusal"].Value = (object?)row.Refusal ?? DBNull.Value;
                        insert.ExecuteNonQuery();
                    }
                }
                using (var insert = Command("INSERT INTO native_shared_failure VALUES(@owner,@id,@title,@hash,@count,@retry,@refusal)"))
                {
                    var p = new[] { "@id", "@title", "@hash", "@count", "@retry", "@refusal" }
                        .ToDictionary(name => name, name => insert.Parameters.Add(name, SqliteType.Text));
                    foreach (var row in nextFailures)
                    {
                        p["@id"].Value = row.FailureId; p["@title"].Value = row.Title; p["@hash"].Value = row.UrlHash;
                        p["@count"].Value = (object?)row.Count ?? DBNull.Value; p["@retry"].Value = (object?)row.RetryAt ?? DBNull.Value;
                        p["@refusal"].Value = (object?)row.Refusal ?? DBNull.Value;
                        insert.ExecuteNonQuery();
                    }
                }
            }
            using (var complete = Command("""
                UPDATE native_shared_history SET state='complete', seen_state=@seen, failure_state=@failure, seen_rows=@seenRows,
                    failure_rows=@failureRows, refused_rows=@refused, source_fingerprint=@fingerprint, recorded=@now WHERE owner=@owner
                """))
            {
                complete.Parameters.AddWithValue("@seen", extract.SeenState);
                complete.Parameters.AddWithValue("@failure", extract.FailureState);
                complete.Parameters.AddWithValue("@seenRows", nextSeen.Count);
                complete.Parameters.AddWithValue("@failureRows", nextFailures.Count);
                complete.Parameters.AddWithValue("@refused", nextSeen.Count(row => row.Refusal is not null) + nextFailures.Count(row => row.Refusal is not null));
                complete.Parameters.AddWithValue("@fingerprint", extract.Fingerprint);
                complete.Parameters.AddWithValue("@now", Stamp(timeProvider.GetUtcNow()));
                complete.ExecuteNonQuery();
            }
            // Decision evidence changed only when rows did; the state itself is read by every evaluation.
            if (!unchanged && seen.Count + failures.Count + nextSeen.Count + nextFailures.Count > 0)
                AdvanceRevision(db, transaction, owner, timeProvider.GetUtcNow());
            transaction.Commit();
            return null;
        }

        private static SharedSeenRow SeenRow(SqliteDataReader row) =>
            new(row.GetInt64(0), row.IsDBNull(1) ? null : row.GetInt64(1), row.IsDBNull(2) ? null : row.GetString(2),
                row.IsDBNull(3) ? null : row.GetInt64(3) == 1, row.IsDBNull(4) ? null : row.GetString(4),
                row.IsDBNull(5) ? null : row.GetString(5), row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7));

        private static SharedFailureRow FailureRow(SqliteDataReader row) =>
            new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetInt32(3),
                row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5));

        /// <summary>
        /// The shared history of an owner, or null when no import ever began one. Whether it may be
        /// used is read with it (S1C.1): the run that published it completed, read the bytes the
        /// history records, and is not older than the first run of the current source generation.
        /// </summary>
        internal NativeSharedHistory? SharedHistory(string owner)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT h.run_id,h.state,h.seen_state,h.failure_state,h.seen_rows,h.failure_rows,h.refused_rows,h.source_fingerprint,
                    r.status,r.source_fingerprint,
                    r.rowid >= (SELECT f.rowid FROM native_source_generation g
                        JOIN native_import_runs f ON f.owner=g.owner AND f.id=g.first_run
                        WHERE g.owner=h.owner AND g.id NOT IN (SELECT generation_id FROM native_generation_retirement WHERE owner=h.owner)
                        ORDER BY g.rowid DESC LIMIT 1)
                FROM native_shared_history h LEFT JOIN native_import_runs r ON r.owner=h.owner AND r.id=h.run_id
                WHERE h.owner=@owner
                """;
            command.Parameters.AddWithValue("@owner", owner);
            using var row = command.ExecuteReader();
            if (!row.Read()) return null;
            int Count(int i) => row.IsDBNull(i) ? 0 : row.GetInt32(i);
            string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
            return new(row.GetString(0), row.GetString(1) == "complete", Text(2), Text(3), Count(4), Count(5), Count(6), Text(7),
                RunCompleted: Text(8) == ImportStatusCompleted,
                Applicable: Text(7) is { } fingerprint && Text(9) == fingerprint && !row.IsDBNull(10) && row.GetInt64(10) == 1);
        }

        /// <summary>The imported seen rows whose value is one of these hashes, in legacy record order.</summary>
        internal IReadOnlyList<SharedSeenRow> SharedSeen(string owner, IReadOnlyCollection<string> hashes)
        {
            RequireOwner(owner);
            var rows = new List<SharedSeenRow>();
            if (hashes.Count == 0) return rows;
            using var db = Open();
            foreach (var batch in hashes.Chunk(500))
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT field_id,record,feed,local,added,field,value_hash,refusal FROM native_shared_seen WHERE owner=@owner AND value_hash IN (" +
                    string.Join(',', batch.Select((_, i) => "@h" + i)) + ") LIMIT @limit";
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@limit", MaximumSharedMatches + 1);
                for (int i = 0; i < batch.Length; i++) command.Parameters.AddWithValue("@h" + i, batch[i]);
                using var row = command.ExecuteReader();
                string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
                while (row.Read())
                    rows.Add(new(row.GetInt64(0), row.IsDBNull(1) ? null : row.GetInt64(1), Text(2), row.IsDBNull(3) ? null : row.GetInt64(3) == 1,
                        Text(4), Text(5), row.GetString(6), Text(7)));
            }
            return [.. rows.OrderBy(row => row.Record ?? long.MaxValue).ThenBy(row => row.FieldId)];
        }

        /// <summary>The imported failures of these titles and address hashes, in legacy order.</summary>
        internal IReadOnlyList<SharedFailureRow> SharedFailures(string owner, IReadOnlyCollection<(string Title, string UrlHash)> keys)
        {
            RequireOwner(owner);
            var rows = new List<SharedFailureRow>();
            if (keys.Count == 0) return rows;
            using var db = Open();
            foreach (var batch in keys.Chunk(200))
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT failure_id,title,url_hash,count,retry_at,refusal FROM native_shared_failure WHERE owner=@owner AND (" +
                    string.Join(" OR ", batch.Select((_, i) => $"(title=@t{i} AND url_hash=@u{i})")) + ") LIMIT @limit";
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@limit", MaximumSharedMatches + 1);
                for (int i = 0; i < batch.Length; i++) { command.Parameters.AddWithValue("@t" + i, batch[i].Title); command.Parameters.AddWithValue("@u" + i, batch[i].UrlHash); }
                using var row = command.ExecuteReader();
                while (row.Read())
                    rows.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetInt32(3),
                        row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5)));
            }
            return [.. rows.OrderBy(row => row.FailureId)];
        }

        internal static DateTimeOffset SharedStamp(string value) =>
            DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }
}
