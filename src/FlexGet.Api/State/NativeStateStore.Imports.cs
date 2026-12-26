using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    public sealed partial class NativeStateStore
    {
        internal const string ImportStatusRunning = "running";
        internal const string ImportStatusCompleted = "completed";
        internal const string ImportStatusFailed = "failed";
        internal const string ImportStatusConflicted = "conflicted";

        private const int MaximumImportRuns = 1024;
        private const int MaximumImportConflicts = 4096;
        /// <summary>The number of series one import run may cover.</summary>
        internal const int MaximumImportSeries = 4096;
        private const int MaximumReportLength = 65536;
        private const int MaximumFingerprintLength = 256;
        private const int MaximumCursorLength = 1024;
        private const int MaximumConflictDetailLength = 4096;

        /// <summary>
        /// Opens an import run. The run is the audit trail of the history it produces: a
        /// series may only become complete when the run that produced its history finished
        /// successfully.
        /// </summary>
        internal NativeImportRunRecord StartImportRun(string owner, string? sourceFingerprint = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (sourceFingerprint is { Length: > MaximumFingerprintLength }) throw new ArgumentException("Unsupported source fingerprint.", nameof(sourceFingerprint));
            var now = timeProvider.GetUtcNow();
            var id = OpaqueId("R", owner + "\0" + Guid.NewGuid().ToString("N"));
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO native_import_runs(id,owner,started,finished,source_fingerprint,status,series_read,series_written,episodes_read,episodes_written,conflicts,cursor,report)
                    VALUES(@id,@owner,@started,NULL,@fingerprint,'running',0,0,0,0,0,NULL,NULL)
                    """;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@owner", owner);
                insert.Parameters.AddWithValue("@started", Stamp(now));
                insert.Parameters.AddWithValue("@fingerprint", (object?)sourceFingerprint ?? DBNull.Value);
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
            return new(id, owner, now, null, sourceFingerprint, ImportStatusRunning, 0, 0, 0, 0, 0, null, null);
        }

        /// <summary>
        /// Records the progress of an import run. The counts and the cursor make a run
        /// resumable; they are bookkeeping and do not change the decision relevant state.
        /// <para>
        /// Only a running import accepts progress. A finished import is a record of what
        /// happened and is never rewritten.
        /// </para>
        /// </summary>
        internal NativeImportRunRecord UpdateImportRun(string owner, string runId, int seriesRead, int seriesWritten,
            int episodesRead, int episodesWritten, int conflicts, string? cursor = null, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (cursor is { Length: > MaximumCursorLength }) throw new ArgumentException("Unsupported import cursor.", nameof(cursor));
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var run = RequireImportRun(db, transaction, owner, runId);
            if (run.Status != ImportStatusRunning)
                throw new NativeSeriesConflictException("The import run has finished and no longer accepts progress.");
            using (var update = db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE native_import_runs SET series_read=@series_read, series_written=@series_written,
                        episodes_read=@episodes_read, episodes_written=@episodes_written, conflicts=@conflicts, cursor=@cursor
                    WHERE owner=@owner AND id=@id
                    """;
                update.Parameters.AddWithValue("@series_read", seriesRead);
                update.Parameters.AddWithValue("@series_written", seriesWritten);
                update.Parameters.AddWithValue("@episodes_read", episodesRead);
                update.Parameters.AddWithValue("@episodes_written", episodesWritten);
                update.Parameters.AddWithValue("@conflicts", conflicts);
                update.Parameters.AddWithValue("@cursor", (object?)cursor ?? DBNull.Value);
                update.Parameters.AddWithValue("@owner", owner);
                update.Parameters.AddWithValue("@id", runId);
                update.ExecuteNonQuery();
            }
            transaction.Commit();
            return GetImportRun(owner, runId, cancellation) ?? throw new NativeSeriesConflictException("The import run could not be read back.");
        }

        /// <summary>
        /// Finishes an import run.
        /// <para>
        /// A run leaves the running state exactly once, with a terminal status. A finished run
        /// is a record of what happened: it is never finished again and never rewound, so a
        /// completed run cannot be reopened and a new attempt is a new run.
        /// </para>
        /// <para>
        /// A failed run invalidates the completeness of every series it is the verification
        /// authority of, even when no conflict was recorded for it. A series a later run has
        /// acquired is decided by that run alone. A conflicted run found contradicting
        /// evidence: every series it covered becomes conflicted and loses its authority,
        /// except a series another run has already completed, which stays as verified. Both
        /// happen in the same transaction as the termination. Unrelated series and the series
        /// of other owners are untouched.
        /// </para>
        /// </summary>
        internal NativeImportRunRecord FinishImportRun(string owner, string runId, string status, string? report = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            // The running state is not a terminal status. A run that is still running stays
            // running and stays resumable.
            if (status is not (ImportStatusCompleted or ImportStatusFailed or ImportStatusConflicted))
                throw new ArgumentException("Unsupported import status.", nameof(status));
            if (report is { Length: > MaximumReportLength }) throw new ArgumentException("Unsupported import report.", nameof(report));
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var run = RequireImportRun(db, transaction, owner, runId);
            if (run.Status != ImportStatusRunning)
                throw new NativeSeriesConflictException("The import run has already finished.");
            using (var update = db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE native_import_runs SET status=@status, finished=@finished, report=@report WHERE owner=@owner AND id=@id";
                update.Parameters.AddWithValue("@status", status);
                update.Parameters.AddWithValue("@finished", Stamp(now));
                update.Parameters.AddWithValue("@report", (object?)report ?? DBNull.Value);
                update.Parameters.AddWithValue("@owner", owner);
                update.Parameters.AddWithValue("@id", runId);
                update.ExecuteNonQuery();
            }
            if (status is ImportStatusFailed or ImportStatusConflicted)
                InvalidateImportSeries(db, transaction, owner, runId,
                    status == ImportStatusConflicted ? NativeHistoryState.Conflicted : NativeHistoryState.Incomplete, now);
            transaction.Commit();
            return GetImportRun(owner, runId, cancellation) ?? throw new NativeSeriesConflictException("The import run could not be read back.");
        }

        /// <summary>
        /// Records that a running import covers a series. This is the durable association
        /// that lets a failed run invalidate exactly those series. Acquiring a series also
        /// makes the run its verification authority, so the history is no longer complete
        /// until this run establishes it again.
        /// <para>
        /// Recording the same association again changes nothing; in particular it does not
        /// take the authority back from a later run. A finished run acquires nothing.
        /// </para>
        /// </summary>
        internal bool VerifyImportSeries(string owner, string runId, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            var changed = AcquireSeries(db, transaction, owner, runId, series, timeProvider.GetUtcNow());
            transaction.Commit();
            return changed;
        }

        /// <summary>The series an import run covered.</summary>
        internal IReadOnlyList<string> ImportSeries(string owner, string runId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            return ImportSeriesIds(db, null, owner, runId);
        }

        /// <summary>
        /// Associates a series with a run the first time and hands the run the authority over
        /// it. The caller owns the transaction and has checked that the run is running.
        /// </summary>
        /// <returns>False when the run already covered the series; nothing is changed.</returns>
        private bool AcquireSeries(SqliteConnection db, SqliteTransaction transaction, string owner, string runId,
            NativeSeriesRecord series, DateTimeOffset now)
        {
            // Checked in the transaction that takes the authority: a check made before it would race.
            if (IsFrozen(db, transaction, owner, series.Id)) throw new NativeSeriesFrozenException();
            if (HasImportSeries(db, transaction, owner, runId, series.Id)) return false;
            // The bound is enforced where associations are created, so the invalidation of a
            // run can always reach every series the run covered.
            if (CountImportSeries(db, transaction, owner, runId) >= MaximumImportSeries)
                throw new NativeHistoryOverflowException($"An import run may not cover more than {MaximumImportSeries} series.");
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO native_import_series(owner,run_id,series_id,recorded) VALUES(@owner,@run,@series,@recorded);
                    INSERT INTO native_series_authority(owner,series_id,run_id,recorded) VALUES(@owner,@series,@run,@recorded)
                    ON CONFLICT(owner,series_id) DO UPDATE SET run_id=excluded.run_id, recorded=excluded.recorded
                    """;
                insert.Parameters.AddWithValue("@owner", owner);
                insert.Parameters.AddWithValue("@run", runId);
                insert.Parameters.AddWithValue("@series", series.Id);
                insert.Parameters.AddWithValue("@recorded", Stamp(now));
                insert.ExecuteNonQuery();
            }
            AwaitVerification(db, transaction, owner, runId, series, now);
            return true;
        }

        /// <summary>
        /// Puts a series into the state of one that waits for its authority: pending, or
        /// conflicted when that run already holds an unresolved conflict for it.
        /// </summary>
        private void AwaitVerification(SqliteConnection db, SqliteTransaction transaction, string owner, string runId,
            NativeSeriesRecord series, DateTimeOffset now)
        {
            var state = UnresolvedConflicts(db, transaction, owner, runId, series.Id) > 0
                ? NativeHistoryState.Conflicted
                : NativeHistoryState.Pending;
            if (series.HistoryState != state) WriteHistoryState(db, transaction, owner, series.Id, state, now);
        }

        /// <summary>
        /// A history write on behalf of an import: the run must be running, must have covered
        /// the series and must still be its verification authority. The caller owns the
        /// transaction of the write. A refusal is an error, never a silent no-op.
        /// </summary>
        private static void RequireImportWrite(SqliteConnection db, SqliteTransaction transaction, string owner, string runId, string seriesId)
        {
            RequireRunningImportRun(db, transaction, owner, runId);
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            if (!HasImportSeries(db, transaction, owner, runId, seriesId))
                throw new NativeSeriesConflictException("The import run did not cover the series.");
            if (!IsAuthority(db, transaction, owner, runId, seriesId))
                throw new NativeSeriesConflictException("The import run is no longer the verification authority of the series.");
        }

        /// <summary>
        /// Applies contradicting evidence a run found for a series it covered. From the
        /// authority it marks the series conflicted. From a superseded run it leaves a history
        /// another run has already completed as it is; an unfinished verification cannot be
        /// trusted over the contradiction, so the series is marked conflicted and left without
        /// an authority until a new run acquires it.
        /// </summary>
        private void ApplyContradiction(SqliteConnection db, SqliteTransaction transaction, string owner, string runId,
            NativeSeriesRecord series, DateTimeOffset now)
        {
            if (!IsAuthority(db, transaction, owner, runId, series.Id))
            {
                if (series.HistoryState == NativeHistoryState.Complete) return;
                RevokeAuthority(db, transaction, owner, series.Id);
            }
            if (series.HistoryState != NativeHistoryState.Conflicted)
                WriteHistoryState(db, transaction, owner, series.Id, NativeHistoryState.Conflicted, now);
        }

        /// <summary>Whether a run is the current verification authority of a series.</summary>
        private static bool IsAuthority(SqliteConnection db, SqliteTransaction transaction, string owner, string runId, string seriesId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM native_series_authority WHERE owner=@owner AND series_id=@series AND run_id=@run";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@run", runId);
            return command.ExecuteScalar() is not null;
        }

        /// <summary>
        /// Leaves a series without a verification authority, so that only a run which acquires
        /// it afterwards can complete it.
        /// </summary>
        private static void RevokeAuthority(SqliteConnection db, SqliteTransaction transaction, string owner, string seriesId)
        {
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM native_series_authority WHERE owner=@owner AND series_id=@series";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.ExecuteNonQuery();
        }

        /// <summary>Whether a run covered a series.</summary>
        private static bool HasImportSeries(SqliteConnection db, SqliteTransaction? transaction, string owner, string runId, string seriesId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM native_import_series WHERE owner=@owner AND run_id=@run AND series_id=@series LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@series", seriesId);
            return command.ExecuteScalar() is not null;
        }

        private static long CountImportSeries(SqliteConnection db, SqliteTransaction transaction, string owner, string runId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM native_import_series WHERE owner=@owner AND run_id=@run";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@run", runId);
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
        }

        /// <summary>
        /// Applies a failed or conflicted termination to the series of the run, in the same
        /// transaction as the termination itself.
        /// </summary>
        private void InvalidateImportSeries(SqliteConnection db, SqliteTransaction transaction, string owner, string runId,
            NativeHistoryState state, DateTimeOffset now)
        {
            foreach (var seriesId in ImportSeriesIds(db, transaction, owner, runId))
            {
                var current = FindSeriesById(db, transaction, owner, seriesId);
                if (current is null) continue;
                if (state == NativeHistoryState.Conflicted)
                    ApplyContradiction(db, transaction, owner, runId, current, now);
                // A superseded run that merely failed says nothing about the series.
                else if (IsAuthority(db, transaction, owner, runId, seriesId) && current.HistoryState != state)
                    WriteHistoryState(db, transaction, owner, seriesId, state, now);
            }
        }

        /// <summary>
        /// Every series a run covered. A list that does not fit the bound fails instead of
        /// being shortened.
        /// </summary>
        private static List<string> ImportSeriesIds(SqliteConnection db, SqliteTransaction? transaction, string owner, string runId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT series_id FROM native_import_series WHERE owner=@owner AND run_id=@run ORDER BY series_id LIMIT @limit";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@limit", MaximumImportSeries + 1);
            using var row = command.ExecuteReader();
            var result = new List<string>();
            while (row.Read())
            {
                if (result.Count >= MaximumImportSeries)
                    throw new NativeHistoryOverflowException($"The import run covers more than {MaximumImportSeries} series.");
                result.Add(row.GetString(0));
            }
            return result;
        }

        /// <summary>One import run of one owner.</summary>
        internal NativeImportRunRecord? GetImportRun(string owner, string runId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = ImportRunColumns + " WHERE owner=@owner AND id=@id LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", runId);
            using var row = command.ExecuteReader();
            return row.Read() ? ReadImportRun(row) : null;
        }

        /// <summary>The import runs of one owner, newest first.</summary>
        internal IReadOnlyList<NativeImportRunRecord> ImportRuns(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = ImportRunColumns + " WHERE owner=@owner ORDER BY started DESC LIMIT @limit";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@limit", MaximumImportRuns);
            using var row = command.ExecuteReader();
            var result = new List<NativeImportRunRecord>();
            while (row.Read()) result.Add(ReadImportRun(row));
            return result;
        }

        /// <summary>
        /// Records a conflict of a running import. A conflict about a series requires that
        /// the run covered it, and is applied in the same transaction: see
        /// <c>ApplyContradiction</c> for the difference between the authority and a superseded
        /// run. The record is kept either way. A finished run records no further conflicts.
        /// </summary>
        internal NativeImportConflictRecord RecordConflict(string owner, string runId, string kind, string detail,
            string? seriesId = null, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var conflictKind = RequireText(kind, "conflict kind");
            if (string.IsNullOrWhiteSpace(detail) || detail.Length > MaximumConflictDetailLength)
                throw new ArgumentException("Unsupported conflict detail.", nameof(detail));
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            var series = seriesId is null ? null
                : FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (series is not null && !HasImportSeries(db, transaction, owner, runId, series.Id))
                throw new NativeSeriesConflictException("The import run did not cover the series.");
            var id = OpaqueId("C", owner + "\0" + runId + "\0" + kind + "\0" + seriesId + "\0" + detail);
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO native_import_conflicts(id,owner,run_id,series_id,kind,detail,resolved,recorded)
                    VALUES(@id,@owner,@run,@series,@kind,@detail,0,@recorded)
                    ON CONFLICT(id) DO NOTHING
                    """;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@owner", owner);
                insert.Parameters.AddWithValue("@run", runId);
                insert.Parameters.AddWithValue("@series", (object?)seriesId ?? DBNull.Value);
                insert.Parameters.AddWithValue("@kind", conflictKind);
                insert.Parameters.AddWithValue("@detail", detail);
                insert.Parameters.AddWithValue("@recorded", Stamp(now));
                insert.ExecuteNonQuery();
            }
            if (series is not null) ApplyContradiction(db, transaction, owner, runId, series, now);
            transaction.Commit();
            return new(id, owner, runId, seriesId, conflictKind, detail, false, now);
        }

        /// <summary>The conflicts of one import run.</summary>
        internal IReadOnlyList<NativeImportConflictRecord> ImportConflicts(string owner, string runId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT id,owner,run_id,series_id,kind,detail,resolved,recorded FROM native_import_conflicts
                WHERE owner=@owner AND run_id=@run ORDER BY recorded, id LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@limit", MaximumImportConflicts + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeImportConflictRecord>();
            while (row.Read())
            {
                // A conflict list that does not fit fails instead of hiding the conflicts that
                // would have been past the bound.
                if (result.Count >= MaximumImportConflicts)
                    throw new NativeHistoryOverflowException(
                        $"The import run holds more than {MaximumImportConflicts} conflicts.");
                result.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
                    row.GetString(4), row.GetString(5), row.GetInt64(6) == 1, Stamp(row.GetString(7))));
            }
            return result;
        }

        /// <summary>
        /// The import run of one owner. A run of another owner is not found: the owner scope is
        /// part of every lookup.
        /// </summary>
        private static NativeImportRunRecord RequireImportRun(SqliteConnection db, SqliteTransaction? transaction, string owner, string runId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = ImportRunColumns + " WHERE owner=@owner AND id=@id LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", runId);
            using var row = command.ExecuteReader();
            if (!row.Read()) throw new NativeSeriesConflictException("The import run does not exist.");
            return ReadImportRun(row);
        }

        /// <summary>The import run of one owner, which must still be running.</summary>
        private static NativeImportRunRecord RequireRunningImportRun(SqliteConnection db, SqliteTransaction transaction, string owner, string runId)
        {
            var run = RequireImportRun(db, transaction, owner, runId);
            if (run.Status != ImportStatusRunning)
                throw new NativeSeriesConflictException("The import run has finished and may not be changed.");
            return run;
        }

        /// <summary>The number of unresolved conflicts of a run that affect one series.</summary>
        private static int UnresolvedConflicts(SqliteConnection db, SqliteTransaction? transaction, string owner, string runId, string seriesId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT COUNT(*) FROM native_import_conflicts
                WHERE owner=@owner AND run_id=@run AND series_id=@series AND resolved=0
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@series", seriesId);
            return Convert.ToInt32(command.ExecuteScalar() ?? 0L);
        }

        private const string ImportRunColumns =
            "SELECT id,owner,started,finished,source_fingerprint,status,series_read,series_written,episodes_read,episodes_written,conflicts,cursor,report FROM native_import_runs";

        private static NativeImportRunRecord ReadImportRun(SqliteDataReader row) => new(row.GetString(0), row.GetString(1),
            Stamp(row.GetString(2)), row.IsDBNull(3) ? null : Stamp(row.GetString(3)),
            row.IsDBNull(4) ? null : row.GetString(4), row.GetString(5), row.GetInt32(6), row.GetInt32(7), row.GetInt32(8),
            row.GetInt32(9), row.GetInt32(10), row.IsDBNull(11) ? null : row.GetString(11), row.IsDBNull(12) ? null : row.GetString(12));
    }
}
