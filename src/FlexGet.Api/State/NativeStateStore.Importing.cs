using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>
    /// The operations an importer needs beyond the single history writes. Each of them is one
    /// transaction and checks the verification authority inside it.
    /// </summary>
    public sealed partial class NativeStateStore
    {
        /// <summary>Whether a run is currently the verification authority of a series.</summary>
        internal bool HoldsAuthority(string owner, string runId, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            return IsAuthority(db, transaction, owner, runId, seriesId);
        }

        /// <summary>
        /// Applies the identity a running import read for a series it holds: the
        /// identification mode, the begin, and the aliases and tasks that are missing. Nothing
        /// is removed. Either all of it is applied or none of it.
        /// </summary>
        /// <returns>True when the stored identity changed.</returns>
        internal bool ApplyImportIdentity(string owner, string runId, string seriesId, string identification,
            string? beginIdentifier, IReadOnlyList<string> aliases, IReadOnlyList<string> tasks,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (!NativeIdentification.IsKnown(identification)) throw new ArgumentException("Unsupported series identification.", nameof(identification));
            if (beginIdentifier is not null && !NativeIdentification.IsCanonical(identification, beginIdentifier, begin: true))
                throw new ArgumentException("Unsupported begin identifier.", nameof(beginIdentifier));
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireImportWrite(db, transaction, owner, runId, seriesId);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            RequireCompatibleMode(db, transaction, series, identification);
            var changed = false;

            int Execute(string sql, params (string Name, object? Value)[] parameters)
            {
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                return command.ExecuteNonQuery();
            }

            if (series.Identification != identification || series.BeginIdentifier != beginIdentifier)
            {
                Execute("UPDATE native_series SET identification=@identification, begin_identifier=@begin, updated=@updated WHERE owner=@owner AND id=@series",
                    ("@identification", identification), ("@begin", beginIdentifier), ("@updated", Stamp(now)));
                changed = true;
            }
            foreach (var alias in aliases)
            {
                var text = RequireName(alias, "alias");
                var normalized = Series.SeriesReader.NormalizeName(text);
                if (normalized.Length == 0) throw new NativeSeriesConflictException("An alias must normalize to a non-empty value.");
                if (normalized == series.NormalizedName) continue;
                if (FindSeries(db, transaction, owner, normalized) is { } canonical && canonical.Id != seriesId)
                    throw new NativeSeriesConflictException("The alias is the canonical name of another series.");
                if (AliasOwner(db, transaction, owner, normalized) is { } holder)
                {
                    if (holder != seriesId) throw new NativeSeriesConflictException("The alias belongs to another series.");
                    continue;
                }
                Execute("INSERT INTO native_series_alias(id,owner,series_id,alias,normalized) VALUES(@id,@owner,@series,@alias,@normalized)",
                    ("@id", OpaqueId("A", owner + "\0" + normalized)), ("@alias", text), ("@normalized", normalized));
                changed = true;
            }
            foreach (var task in tasks)
            {
                if (string.IsNullOrWhiteSpace(task) || task.Length > MaximumTaskLength) throw new ArgumentException("Unsupported task name.", nameof(tasks));
                changed |= Execute("INSERT INTO native_series_task(owner,series_id,task) VALUES(@owner,@series,@task) ON CONFLICT(owner,series_id,task) DO NOTHING",
                    ("@task", task)) > 0;
            }
            if (changed) AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
            return changed;
        }

        /// <summary>
        /// Gives up on completing a series in a running import. When the run holds it, the
        /// history becomes incomplete, or stays conflicted when the run recorded a conflict,
        /// and the run loses the authority, so it can never complete the series. A series
        /// another run holds is left alone.
        /// </summary>
        internal void WithholdImportSeries(string owner, string runId, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            if (!HasImportSeries(db, transaction, owner, runId, seriesId))
                throw new NativeSeriesConflictException("The import run did not cover the series.");
            if (IsAuthority(db, transaction, owner, runId, seriesId))
            {
                var series = FindSeriesById(db, transaction, owner, seriesId)!;
                var state = UnresolvedConflicts(db, transaction, owner, runId, seriesId) > 0
                    ? NativeHistoryState.Conflicted
                    : NativeHistoryState.Incomplete;
                RevokeAuthority(db, transaction, owner, seriesId);
                if (series.HistoryState != state) WriteHistoryState(db, transaction, owner, seriesId, state, now);
            }
            transaction.Commit();
        }

        /// <summary>
        /// The provenance condition of <see cref="SeriesFromOrigin"/>, over
        /// <c>native_series AS s</c> with @owner, @origin and @cursor.
        /// </summary>
        private const string FromOriginFilter = """
             WHERE s.owner=@owner AND (s.origin=@origin
                OR EXISTS(SELECT 1 FROM native_episode_history e WHERE e.owner=s.owner AND e.series_id=s.id AND e.origin=@origin)
                OR EXISTS(SELECT 1 FROM native_season_history h WHERE h.owner=s.owner AND h.series_id=s.id AND h.origin=@origin)
                OR EXISTS(SELECT 1 FROM native_series_authority a
                    JOIN native_import_runs r ON r.owner=a.owner AND r.id=a.run_id
                    WHERE a.owner=s.owner AND a.series_id=s.id AND instr(r.cursor,@cursor)=1
                      AND NOT EXISTS(SELECT 1 FROM native_import_conflicts c
                          WHERE c.owner=a.owner AND c.run_id=a.run_id AND c.series_id=a.series_id)))
            """;

        /// <summary>
        /// The series with a demonstrable association with imports of one kind. A later
        /// source that no longer knows one of them contradicts it. A series qualifies when:
        /// <list type="bullet">
        /// <item>an import registered it (<paramref name="origin"/> of the series);</item>
        /// <item>an import wrote episode or season history into it (origin of the row);</item>
        /// <item>an import run still holds it without a conflict, which covers a series that
        /// was verified without any row being written. Such a run is recognized by its
        /// cursor.</item>
        /// </list>
        /// Completeness alone says nothing about where a series came from.
        /// </summary>
        internal IReadOnlyList<NativeSeriesRecord> SeriesFromOrigin(string owner, string origin, string cursorPrefix,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = SeriesColumns + " AS s" + FromOriginFilter + " ORDER BY s.normalized_name LIMIT @limit";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@origin", origin);
            command.Parameters.AddWithValue("@cursor", cursorPrefix);
            command.Parameters.AddWithValue("@limit", MaximumSeries + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeSeriesRecord>();
            while (row.Read())
            {
                if (result.Count >= MaximumSeries)
                    throw new NativeHistoryOverflowException($"More than {MaximumSeries} series were established by imports.");
                result.Add(ReadSeries(row));
            }
            return result;
        }
    }
}
