using FlexGet.Api.Simulation;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Import
{
    /// <summary>
    /// Aggregate observations of a captured legacy database that the extraction does not
    /// make: the missing schema, raw row counts, orphans and unusable qualities. It only
    /// reads, over the connection of the extraction, and keeps nothing but numbers.
    /// </summary>
    internal sealed class LegacySourceInspection
    {
        internal IReadOnlyList<string> MissingSchema { get; private set; } = [];
        internal LegacyAssessmentLibrary? Library { get; private set; }
        internal List<LegacyAssessmentOrphans> Orphans { get; } = [];
        internal long UnsupportedQualityReleases { get; private set; }
        internal int UnsupportedQualitySeries { get; private set; }
        /// <summary>The database was reached.</summary>
        internal bool Ran { get; private set; }
        /// <summary>A query failed, so some observations are missing.</summary>
        internal bool Failed { get; private set; }

        internal void Run(SqliteConnection db, CancellationToken cancellation)
        {
            Ran = true;
            try { Inspect(db, cancellation); }
            catch (Exception e) when (e is SqliteException or InvalidCastException or OverflowException)
            {
                cancellation.ThrowIfCancellationRequested();
                Failed = true;
            }
        }

        private void Inspect(SqliteConnection db, CancellationToken cancellation)
        {
            using var transaction = db.BeginTransaction(deferred: true);

            SqliteCommand Command(string sql)
            {
                cancellation.ThrowIfCancellationRequested();
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                return command;
            }
            long? Count(string sql)
            {
                using var command = Command(sql);
                return command.ExecuteScalar() as long?;
            }

            var columns = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var table in LegacySeriesExtractor.RequiredColumns.Keys)
            {
                using var command = Command("SELECT name FROM pragma_table_info(@table)");
                command.Parameters.AddWithValue("@table", table);
                using var row = command.ExecuteReader();
                var found = columns[table] = new(StringComparer.Ordinal);
                while (row.Read()) found.Add(row.GetString(0));
            }
            bool Has(params string[] tables) => tables.All(table =>
                LegacySeriesExtractor.RequiredColumns[table].All(columns[table].Contains));

            // Like the extraction, the season releases are required only when there is a season.
            var anySeason = columns["series_seasons"].Count > 0 && Count("SELECT EXISTS(SELECT 1 FROM series_seasons)") == 1;
            MissingSchema = LegacySeriesExtractor.RequiredColumns
                .Where(required => required.Key != "season_releases" || anySeason)
                .SelectMany(required => columns[required.Key].Count == 0
                    ? [required.Key]
                    : required.Value.Where(column => !columns[required.Key].Contains(column)).Select(column => required.Key + "." + column))
                .ToArray();

            long? Rows(string table) => columns[table].Count == 0 ? null : Count("SELECT COUNT(*) FROM " + table);
            Library = new(Rows("series"), Rows("series_alternate_names"), Rows("series_tasks"), Rows("series_episodes"),
                Rows("episode_releases"),
                Has("episode_releases") ? Count("SELECT COUNT(*) FROM episode_releases WHERE downloaded=1") : null,
                Rows("series_seasons"),
                Has("series_seasons", "season_releases")
                    ? Count("SELECT COUNT(*) FROM (SELECT DISTINCT s.series_id,s.season FROM series_seasons s JOIN season_releases r ON r.season_id=s.id WHERE r.downloaded=1)")
                    : null);

            // The rows of a child table that reach no parent.
            void Orphaned(string category, string child, string link, string missing, string viaParent = "0")
            {
                long rows, none, via, parents;
                long? first;
                using (var command = Command($"""
                    SELECT COUNT(*), COALESCE(SUM(c.{link} IS NULL),0), COALESCE(SUM({viaParent}),0), COUNT(DISTINCT c.{link}), MIN(c.rowid)
                    FROM {child} c WHERE {missing}
                    """))
                using (var row = command.ExecuteReader())
                {
                    row.Read();
                    (rows, none, via, parents) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
                    first = row.IsDBNull(4) ? null : row.GetInt64(4);
                }
                if (rows == 0) return;
                // For releases behind an orphaned episode the episode itself exists, so it is
                // not a missing parent.
                var absent = $"{missing} AND NOT ({viaParent})";
                if (via > 0) parents = Count($"SELECT COUNT(DISTINCT c.{link}) FROM {child} c WHERE {absent}") ?? 0;
                var sample = new List<long>();
                using (var command = Command($"""
                    SELECT DISTINCT c.{link} FROM {child} c WHERE {absent} AND typeof(c.{link})='integer'
                    ORDER BY c.{link} LIMIT {LegacyImportAssessment.MaximumParentSample}
                    """))
                using (var row = command.ExecuteReader())
                    while (row.Read()) sample.Add(row.GetInt64(0));
                Orphans.Add(new(category, rows, none, via, parents, sample, first));
            }

            const string NoSeries = "NOT EXISTS(SELECT 1 FROM series s WHERE s.id=c.series_id)";
            if (Has("series", "series_episodes"))
                Orphaned("episodes-without-series", "series_episodes", "series_id", NoSeries);
            if (Has("series", "series_episodes", "episode_releases"))
                Orphaned("episode-releases-without-episode", "episode_releases", "episode_id",
                    "NOT EXISTS(SELECT 1 FROM series_episodes e JOIN series s ON s.id=e.series_id WHERE e.id=c.episode_id)",
                    "EXISTS(SELECT 1 FROM series_episodes p WHERE p.id=c.episode_id)");
            if (Has("series", "series_seasons"))
                Orphaned("seasons-without-series", "series_seasons", "series_id", NoSeries);
            if (Has("series_seasons", "season_releases"))
                Orphaned("season-releases-without-season", "season_releases", "season_id",
                    "NOT EXISTS(SELECT 1 FROM series_seasons s WHERE s.id=c.season_id)");
            if (Has("series", "series_alternate_names"))
                Orphaned("aliases-without-series", "series_alternate_names", "series_id", NoSeries);
            if (Has("series", "series_tasks"))
                Orphaned("task-associations-without-series", "series_tasks", "series_id", NoSeries);

            if (!Has("series", "series_episodes", "episode_releases")) return;
            var understood = new Dictionary<string, bool>(StringComparer.Ordinal);
            var affected = new HashSet<long>();
            using (var command = Command("""
                SELECT s.id, r.quality, COUNT(*) FROM episode_releases r
                JOIN series_episodes e ON e.id=r.episode_id JOIN series s ON s.id=e.series_id
                GROUP BY s.id, r.quality
                """))
            using (var row = command.ExecuteReader())
                while (row.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    var usable = false;
                    if (row.GetValue(1) is string { Length: <= 128 } quality && !understood.TryGetValue(quality, out usable))
                    {
                        usable = LegacyHistory.StoredQuality(quality) is not null;
                        if (understood.Count < 1024) understood[quality] = usable;
                    }
                    if (usable) continue;
                    UnsupportedQualityReleases += row.GetInt64(2);
                    if (row.GetValue(0) is long id) affected.Add(id);
                }
            UnsupportedQualitySeries = affected.Count;
        }
    }
}
