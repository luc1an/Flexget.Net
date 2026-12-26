using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.Persistence;
using FlexGet.Quality;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Import
{
    /// <summary>
    /// Reads the series and episode history of a Python FlexGet database into typed evidence.
    /// <para>
    /// It reads a private captured copy only, never writes to the source, and writes nothing
    /// anywhere else. Nothing consumes the result yet: the legacy database remains the
    /// authority for every runtime decision.
    /// </para>
    /// <para>
    /// The interpretation of the rows is the one of the runtime readers
    /// (<see cref="LegacyHistory"/> and <see cref="LegacySeriesIdentities"/>). Release titles
    /// are never parsed or returned: the bytes of an episode release title are read only to be
    /// digested. A title that cannot be digested leaves the history as complete as it was.
    /// </para>
    /// </summary>
    internal static class LegacySeriesExtractor
    {
        private const int MaximumNativeNameLength = 128;
        private const int MaximumTaskLength = 256;
        /// <summary>A longer title has no digest.</summary>
        private const int MaximumTitleBytes = 65536;

        /// <summary>
        /// The legacy tables and columns the extraction reads. The season releases are needed
        /// only when there is a season.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string[]> RequiredColumns = new SortedDictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["series"] = ["id", "name", "name_lower", "identified_by", "begin_episode_id"],
            ["series_tasks"] = ["series_id", "name"],
            ["series_alternate_names"] = ["series_id", "alt_name"],
            ["series_episodes"] = ["id", "series_id", "identifier", "season", "number", "identified_by"],
            ["episode_releases"] = ["id", "episode_id", "quality", "proper_count", "downloaded"],
            ["series_seasons"] = ["id", "series_id", "season"],
            ["season_releases"] = ["season_id", "downloaded"]
        };

        /// <param name="databasePath">The legacy database. The caller keeps it stable, for example with a source lease.</param>
        /// <param name="beforeVerify">Called after the rows were read and before the source is compared with the captured copy.</param>
        /// <param name="inspect">
        /// Called with the read-only connection to the captured copy, after the extraction read
        /// it, so that further observations describe the same bytes.
        /// </param>
        internal static LegacyExtraction Extract(string databasePath, CancellationToken cancellation = default,
            LegacyExtractionLimits? limits = null, Action? beforeVerify = null, Action<SqliteConnection>? inspect = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
            cancellation.ThrowIfCancellationRequested();
            var blockers = new List<string>();
            using var snapshot = LegacyDatabaseSnapshot.Capture(databasePath, blockers, cancellation);
            if (snapshot is null) return Unusable(null, blockers);

            var reader = new Reader(limits ?? new(), cancellation);
            try
            {
                using var db = ReadOnlyDatabase.Open(snapshot.Path);
                using var interrupt = cancellation.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
                reader.Read(db);
                inspect?.Invoke(db);
            }
            catch (Exception e) when (e is SqliteException or InvalidDataException or InvalidCastException or OverflowException)
            {
                cancellation.ThrowIfCancellationRequested();
                return Unusable(snapshot.Fingerprint, [.. blockers, "legacy-database-unreadable"]);
            }

            beforeVerify?.Invoke();
            snapshot.VerifyCurrent(blockers, cancellation);
            foreach (var blocker in blockers.Distinct())
                reader.Report(null, blocker, LegacyDiagnosticKind.Incomplete);
            cancellation.ThrowIfCancellationRequested();
            return reader.Result(snapshot.Fingerprint);
        }

        private static LegacyExtraction Unusable(string? fingerprint, IReadOnlyList<string> codes) =>
            new(fingerprint, LegacyExtractionStatus.Incomplete, [],
                codes.Distinct().Order(StringComparer.Ordinal)
                    .Select(code => new LegacyDiagnostic(code, LegacyDiagnosticKind.Incomplete, null, null, 1)).ToArray());

        /// <summary>One legacy series while it is being read.</summary>
        private sealed class Series(long id, string name, string normalized, string claimed, string? stored, long? begin)
        {
            internal long Id => id;
            internal string Name => name;
            internal string Normalized => normalized;
            /// <summary>The normalized name the legacy library itself resolves.</summary>
            internal string Claimed => claimed;
            internal string? Stored => stored;
            internal long? Begin => begin;
            internal string? BeginIdentifier { get; set; }
            internal string? Identification { get; set; }
            internal Dictionary<string, LegacyAlias> Aliases { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> Tasks { get; } = new(StringComparer.Ordinal);
            internal List<LegacyEpisode> Episodes { get; } = [];
            internal SortedDictionary<int, Season> Seasons { get; } = [];
            internal Dictionary<long, string> Titles { get; } = [];
            internal int Releases { get; set; }
            internal int SkippedRows { get; set; }
            /// <summary>Set when a bound was exceeded: a partial history is not returned.</summary>
            internal bool HistoryDropped { get; set; }
        }

        private sealed class Episode(long id, Series series, string? type, object identifier, object season, object number)
        {
            internal long Id => id;
            internal Series Series => series;
            internal string? Type => type;
            internal object Identifier => identifier;
            internal object Season => season;
            internal object Number => number;
            internal List<LegacyRelease> Releases { get; } = [];
            internal int ReleaseRows { get; set; }
        }

        /// <summary>The releases of a season row whose series does not exist.</summary>
        private sealed class OrphanSeason
        {
            internal int Releases { get; set; }
            internal bool Downloaded { get; set; }
            internal bool Malformed { get; set; }
        }

        private sealed class Season
        {
            internal List<long> Ids { get; } = [];
            internal int Releases { get; set; }
            internal bool Downloaded { get; set; }
            internal List<long> DownloadedReleaseIds { get; } = [];
        }

        private sealed class Reader(LegacyExtractionLimits limits, CancellationToken cancellation)
        {
            private readonly SortedDictionary<long, Series> series = [];
            /// <summary>Series rows that exist but could not be read.</summary>
            private readonly HashSet<long> unreadableSeries = [];
            private readonly Dictionary<(long? Series, string Code), (LegacyDiagnosticKind Kind, long? Row, int Count)> findings = [];
            private bool historyUnavailable;
            private bool historyRead;

            internal void Report(long? seriesId, string code, LegacyDiagnosticKind kind, long? row = null)
            {
                var key = (seriesId, code);
                findings[key] = findings.TryGetValue(key, out var existing)
                    ? existing with { Count = existing.Count + 1 }
                    : (kind, row, 1);
            }

            private void Incomplete(Series target, string code, long? row = null)
            {
                Report(target.Id, code, LegacyDiagnosticKind.Incomplete, row);
                target.SkippedRows++;
            }

            private void Conflict(Series target, string code, long? row = null) =>
                Report(target.Id, code, LegacyDiagnosticKind.Conflict, row);

            private void Drop(Series target, string code)
            {
                if (!target.HistoryDropped) Report(target.Id, code, LegacyDiagnosticKind.Incomplete);
                target.HistoryDropped = true;
            }

            internal void Read(SqliteConnection db)
            {
                using var transaction = db.BeginTransaction(deferred: true);
                Scalar(db, transaction, "PRAGMA query_only=ON");
                Scalar(db, transaction, "PRAGMA trusted_schema=OFF");
                if (Scalar(db, transaction, "PRAGMA quick_check(1)") as string != "ok")
                {
                    Report(null, "legacy-database-integrity", LegacyDiagnosticKind.Incomplete);
                    return;
                }

                // A missing table is not an empty table.
                HashSet<string> Columns(string table)
                {
                    using var command = Command(db, transaction, "SELECT name FROM pragma_table_info(@table)");
                    command.Parameters.AddWithValue("@table", table);
                    using var row = command.ExecuteReader();
                    var found = new HashSet<string>(StringComparer.Ordinal);
                    while (row.Read()) found.Add(row.GetString(0));
                    return found;
                }
                bool Has(string table)
                {
                    var found = Columns(table);
                    if (RequiredColumns[table].All(found.Contains)) return true;
                    Report(null, "legacy-schema-missing-" + table.Replace('_', '-'), LegacyDiagnosticKind.Incomplete);
                    return false;
                }

                var identities = Has("series") & Has("series_tasks") & Has("series_alternate_names");
                var history = Has("series_episodes") & Has("episode_releases") & Has("series_seasons");
                if (!identities) return;

                if (!ReadSeries(db, transaction)
                    || !ReadAliases(db, transaction, Columns("series_alternate_names").Contains("alt_name_normalized"))
                    || !ReadTasks(db, transaction))
                {
                    // Without every identity an ambiguity cannot be excluded for any of them.
                    series.Clear();
                    return;
                }
                FindAmbiguousNames();

                if (history && Scalar(db, transaction, "SELECT 1 FROM series_seasons LIMIT 1") is not null)
                    history = Has("season_releases");
                if (!history) { historyUnavailable = true; return; }
                // Season releases are read even without any season, to find the orphans.
                var seasonReleases = Columns("season_releases");
                var episodes = ReadEpisodes(db, transaction);
                // The stored bytes are the UTF-8 of the title only in a UTF-8 database.
                var titles = Columns("episode_releases").Contains("title")
                    && Scalar(db, transaction, "PRAGMA encoding") as string == "UTF-8";
                if (episodes is null || !ReadReleases(db, transaction, episodes, titles)
                    || !ReadSeasons(db, transaction, seasonReleases.Contains("season_id") && seasonReleases.Contains("downloaded")))
                {
                    historyUnavailable = true;
                    return;
                }
                historyRead = true;
                Interpret(episodes);
            }

            private bool ReadSeries(SqliteConnection db, SqliteTransaction transaction) => Rows(db, transaction,
                "SELECT id,name,name_lower,identified_by,begin_episode_id FROM series ORDER BY id", limits.Series, "series-limit", row =>
                {
                    if (row[0] is not long id || row[1] is not string { Length: > 0 and <= 1024 } name
                        || row[2] is not (DBNull or string) || row[4] is not (DBNull or long))
                    {
                        Report(null, "malformed-series-identity", LegacyDiagnosticKind.Incomplete, row[0] as long?);
                        if (row[0] is long unreadable) unreadableSeries.Add(unreadable);
                        return;
                    }
                    var normalized = SeriesReader.NormalizeName(name);
                    var claimed = row[2] as string ?? normalized;
                    var stored = row[3] switch
                    {
                        DBNull or "" => null,
                        string { Length: <= 16 } value => value,
                        _ => "unsupported"
                    };
                    var item = new Series(id, name, normalized, claimed, stored, row[4] as long?);
                    if (!series.TryAdd(id, item))
                    {
                        Report(null, "duplicate-series-row", LegacyDiagnosticKind.Conflict, id);
                        return;
                    }
                    if (!NativeName(name) || normalized.Length == 0) Incomplete(item, "unsupported-series-name", id);
                    if (claimed != normalized) Conflict(item, "series-name-normalization-mismatch", id);
                });

            private bool ReadAliases(SqliteConnection db, SqliteTransaction transaction, bool hasNormalized) => Rows(db, transaction,
                $"SELECT rowid,series_id,alt_name,{(hasNormalized ? "alt_name_normalized" : "NULL")} FROM series_alternate_names ORDER BY rowid",
                limits.Aliases, "alias-limit", row =>
                {
                    var id = (long)row[0];
                    // Whose name this was cannot be told, so the identities are not complete.
                    if (row[1] is not long owner || !series.TryGetValue(owner, out var item))
                    {
                        Report(null, "orphan-alias", LegacyDiagnosticKind.Incomplete, id);
                        return;
                    }
                    if (row[2] is not string { Length: > 0 and <= 1024 } name || row[3] is not (DBNull or string))
                    {
                        Incomplete(item, "malformed-alias", id);
                        return;
                    }
                    var normalized = SeriesReader.NormalizeName(name);
                    if (row[3] is string claimed && claimed != normalized)
                    {
                        Conflict(item, "alias-normalization-mismatch", id);
                        normalized = claimed;
                    }
                    if (!NativeName(name) || normalized.Length == 0)
                    {
                        Incomplete(item, "unsupported-alias", id);
                        return;
                    }
                    item.Aliases.TryAdd(normalized, new(id, name, normalized));
                });

            private bool ReadTasks(SqliteConnection db, SqliteTransaction transaction) => Rows(db, transaction,
                "SELECT series_id,name,rowid FROM series_tasks ORDER BY series_id,name,rowid", limits.TaskRows, "task-limit", row =>
                {
                    if (row[0] is not long owner || !series.TryGetValue(owner, out var item))
                    {
                        Report(null, "orphan-task", LegacyDiagnosticKind.Incomplete, row[2] as long?);
                        return;
                    }
                    if (row[1] is not string { Length: <= MaximumTaskLength } task || string.IsNullOrWhiteSpace(task))
                    {
                        Incomplete(item, "malformed-task");
                        return;
                    }
                    if (item.Tasks.Count >= limits.TasksPerSeries && !item.Tasks.Contains(task))
                    {
                        Report(item.Id, "series-task-limit", LegacyDiagnosticKind.Incomplete);
                        return;
                    }
                    item.Tasks.Add(task);
                });

            /// <summary>A name that more than one series claims selects none of them.</summary>
            private void FindAmbiguousNames()
            {
                var claims = series.Values.SelectMany(item => item.Aliases.Keys.Append(item.Claimed).Distinct(StringComparer.Ordinal)
                    .Select(name => (name, item)));
                foreach (var claim in claims.GroupBy(claim => claim.name, StringComparer.Ordinal).Where(group => group.Count() > 1))
                    foreach (var (_, item) in claim)
                        Conflict(item, "ambiguous-series-name");
                // The canonical name already resolves, so it is not also an alias.
                foreach (var item in series.Values) item.Aliases.Remove(item.Normalized);
            }

            /// <returns>Every episode by its legacy id, or null when the table exceeds its bound.</returns>
            private Dictionary<long, Episode>? ReadEpisodes(SqliteConnection db, SqliteTransaction transaction)
            {
                var episodes = new Dictionary<long, Episode>();
                var complete = Rows(db, transaction,
                    "SELECT id,series_id,identifier,season,number,identified_by FROM series_episodes ORDER BY id",
                    limits.EpisodeRows, "episode-row-limit", row =>
                    {
                        // Like the runtime reader: a history row without its parent makes the
                        // history unreliable as a whole, because its series cannot be told.
                        if (row[0] is not long id || row[1] is not long owner || !series.TryGetValue(owner, out var item))
                        {
                            Report(null, "orphan-episode", LegacyDiagnosticKind.Incomplete, row[0] as long?);
                            return;
                        }
                        var type = row[5] is DBNull ? null : row[5] as string ?? "unsupported";
                        if (!episodes.TryAdd(id, new(id, item, type, row[2], row[3], row[4])))
                            Report(null, "duplicate-episode-row", LegacyDiagnosticKind.Conflict, id);
                    });
                return complete ? episodes : null;
            }

            private bool ReadReleases(SqliteConnection db, SqliteTransaction transaction, Dictionary<long, Episode> episodes,
                bool titles)
            {
                var ids = new HashSet<long>();
                var title = titles
                    ? FormattableString.Invariant(
                        $"CASE WHEN typeof(title)='text' AND length(CAST(title AS BLOB))<={MaximumTitleBytes} THEN CAST(title AS BLOB) END")
                    : "NULL";
                return Rows(db, transaction, $"SELECT id,episode_id,quality,proper_count,downloaded,{title} FROM episode_releases ORDER BY id",
                    limits.ReleaseRows, "release-row-limit", row =>
                    {
                        if (row[1] is not long parent || !episodes.TryGetValue(parent, out var episode))
                        {
                            Report(null, "orphan-release", LegacyDiagnosticKind.Incomplete, row[0] as long?);
                            return;
                        }
                        var item = episode.Series;
                        episode.ReleaseRows++;
                        if (++item.Releases > limits.ReleasesPerSeries) { Drop(item, "series-release-limit"); return; }
                        if (episode.ReleaseRows > limits.ReleasesPerEpisode) { Drop(item, "episode-release-limit"); return; }
                        if (row[0] is not long id || row[2] is not string { Length: <= 128 } quality
                            || LegacyHistory.StoredQuality(quality) is null
                            || row[3] is not (long proper and >= 0 and <= 100) || row[4] is not (long flag and (0 or 1)))
                        {
                            Incomplete(item, "malformed-release", row[0] as long?);
                            return;
                        }
                        if (!ids.Add(id)) { Conflict(item, "duplicate-release-row", id); return; }
                        episode.Releases.Add(new(id, quality, (int)proper, flag == 1));
                        if (row[5] is byte[] bytes && ReleaseIdentity.DigestUtf8(bytes) is { } digest) item.Titles[id] = digest;
                        else Report(item.Id, "unknown-release-title", LegacyDiagnosticKind.Information, id);
                    });
            }

            private bool ReadSeasons(SqliteConnection db, SqliteTransaction transaction, bool readReleases)
            {
                var seasons = new Dictionary<long, (Series Series, Season Season)>();
                var rows = new HashSet<long>();
                var orphans = new SortedDictionary<long, OrphanSeason>();
                // An orphan whose releases cannot be told apart, or were not read, stays a
                // blocking finding.
                void Unclassified(long? id) => Report(null, "orphan-season", LegacyDiagnosticKind.Incomplete, id);
                if (!Rows(db, transaction, "SELECT id,series_id,season FROM series_seasons ORDER BY id", limits.SeasonRows, "season-row-limit", row =>
                    {
                        var unique = row[0] is not long rowId || rows.Add(rowId);
                        if (row[1] is not long owner || !series.TryGetValue(owner, out var item))
                        {
                            // Only a link that is empty or names no series row at all is an
                            // orphan that can be judged by its releases.
                            var absent = row[1] is DBNull || row[1] is long missing && !unreadableSeries.Contains(missing);
                            if (absent && unique && row[0] is long orphan) orphans.Add(orphan, new());
                            else Unclassified(row[0] as long?);
                            return;
                        }
                        if (!unique && orphans.Remove((long)row[0])) Unclassified((long)row[0]);
                        if (row[0] is not long id || row[2] is not (long number and >= 0 and <= int.MaxValue))
                        {
                            Incomplete(item, "malformed-season", row[0] as long?);
                            return;
                        }
                        if (!item.Seasons.TryGetValue((int)number, out var season))
                        {
                            if (item.Seasons.Count >= limits.SeasonsPerSeries) { Drop(item, "series-season-limit"); return; }
                            item.Seasons[(int)number] = season = new();
                        }
                        season.Ids.Add(id);
                        seasons[id] = (item, season);
                    })) return false;
                if (!readReleases)
                {
                    foreach (var id in orphans.Keys) Unclassified(id);
                    return true;
                }
                var complete = Rows(db, transaction, "SELECT season_id,downloaded,rowid FROM season_releases ORDER BY rowid",
                    limits.SeasonReleaseRows, "season-release-row-limit", row =>
                    {
                        if (row[0] is not long parent || !rows.Contains(parent))
                        {
                            Report(null, "orphan-season-release", LegacyDiagnosticKind.Incomplete, row[2] as long?);
                            return;
                        }
                        if (orphans.TryGetValue(parent, out var orphaned))
                        {
                            orphaned.Releases++;
                            if (row[1] is long state and (0 or 1)) orphaned.Downloaded |= state == 1;
                            else orphaned.Malformed = true;
                            return;
                        }
                        // The releases of an unusable season are already accounted for by it.
                        if (!seasons.TryGetValue(parent, out var owner)) return;
                        if (row[1] is not (long flag and (0 or 1)))
                        {
                            Incomplete(owner.Series, "malformed-season-release", row[2] as long?);
                            return;
                        }
                        owner.Season.Releases++;
                        owner.Season.Downloaded |= flag == 1;
                        if (flag == 1 && row[2] is long release) owner.Season.DownloadedReleaseIds.Add(release);
                    });
                foreach (var (id, orphan) in orphans)
                    if (complete) Classify(id, orphan);
                    else Unclassified(id);
                return complete;
            }

            /// <summary>
            /// No reader reaches a season except through its series, and only a downloaded
            /// season release ever excludes an episode. An orphan season without one holds
            /// nothing an existing series could lose, so it is excluded and reported. One that
            /// records a download, or whose flags cannot be read, still blocks the source: whose
            /// download it was cannot be told.
            /// </summary>
            private void Classify(long id, OrphanSeason orphan)
            {
                var (code, kind) = orphan switch
                {
                    { Downloaded: true } => ("orphan-season-downloaded", LegacyDiagnosticKind.Incomplete),
                    { Malformed: true } => ("orphan-season-malformed", LegacyDiagnosticKind.Incomplete),
                    { Releases: > 0 } => ("orphan-season-undownloaded", LegacyDiagnosticKind.Information),
                    _ => ("orphan-season-empty", LegacyDiagnosticKind.Information)
                };
                Report(null, code, kind, id);
            }

            /// <summary>Turns the raw episode rows into evidence, series by series.</summary>
            private void Interpret(Dictionary<long, Episode> episodes)
            {
                var bySeries = episodes.Values.GroupBy(episode => episode.Series.Id)
                    .ToDictionary(group => group.Key, group => group.OrderBy(episode => episode.Id).ToArray());
                foreach (var item in series.Values)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var rows = bySeries.GetValueOrDefault(item.Id) ?? [];
                    if (rows.Length > limits.EpisodesPerSeries) Drop(item, "series-episode-limit");
                    var identification = item.Identification = Identify(item, rows);
                    if (!NativeIdentification.SupportsHistory(identification))
                        Report(item.Id, "unsupported-series-identification", LegacyDiagnosticKind.Incomplete);
                    if (identification == NativeIdentification.Sequence && item.Seasons.Count != 0)
                        Conflict(item, "identification-contradicts-history", item.Seasons.First().Value.Ids[0]);
                    ReadBegin(item, episodes);
                    foreach (var season in item.Seasons.Where(season => season.Value.Downloaded))
                        Report(item.Id, "downloaded-season-pack", LegacyDiagnosticKind.Information, season.Value.Ids[0]);
                    if (item.HistoryDropped) continue;

                    var identifiers = new HashSet<string>(StringComparer.Ordinal);
                    var downloaded = new HashSet<(string, QualityValue)>();
                    var downloadedKeys = new HashSet<(string, QualityValue, int)>();
                    foreach (var episode in rows)
                    {
                        if (episode.Type != (identification == NativeIdentification.Sequence ? "sequence" : "ep"))
                        {
                            if (item.Stored == "ep" && episode.Type is "date" or "sequence" or "id")
                                Conflict(item, "identification-contradicts-history", episode.Id);
                            Incomplete(item, episode.Type switch
                            {
                                null => "untyped-episode",
                                "special" => "special-episode-unsupported",
                                _ => "unsupported-episode-identification"
                            }, episode.Id);
                            continue;
                        }
                        if (Canonical(episode) is not { } identifier)
                        {
                            Incomplete(item, "malformed-episode", episode.Id);
                            continue;
                        }
                        // Only episodic begin padding has the old placeholder-only rule.
                        // Sequence padding normalizes before duplicate checks, even with releases.
                        if (episode.Type == "ep" && (string)episode.Identifier != identifier)
                        {
                            if (episode.ReleaseRows > 0) Incomplete(item, "malformed-episode", episode.Id);
                            else Report(item.Id, "placeholder-episode", LegacyDiagnosticKind.Information, episode.Id);
                            continue;
                        }
                        if (episode.Type == NativeIdentification.Sequence && item.Begin == episode.Id && episode.ReleaseRows == 0)
                            Report(item.Id, "placeholder-episode", LegacyDiagnosticKind.Information, episode.Id);
                        if (!identifiers.Add(identifier)) Conflict(item, "duplicate-episode-identifier", episode.Id);
                        // Several downloads of one episode in one quality are normal history:
                        // Python FlexGet downloads a proper of what it already has. Every proper
                        // count keeps its own record, and rows of one release key become one.
                        // Both are noted, because the acceptance evaluator does not decide
                        // such an episode.
                        foreach (var release in episode.Releases.Where(release => release.Downloaded))
                        {
                            var quality = LegacyHistory.StoredQuality(release.Quality)!;
                            var sameKey = !downloadedKeys.Add((identifier, quality, release.ProperCount));
                            var sameQuality = !downloaded.Add((identifier, quality));
                            if (sameKey || sameQuality)
                                Report(item.Id, sameKey ? "duplicate-downloaded-release" : "downloaded-proper-history",
                                    LegacyDiagnosticKind.Information, release.SourceId);
                        }
                        item.Episodes.Add(new(episode.Id, identifier, (int)(long)episode.Season,
                            (int)(long)episode.Number, episode.Releases.ToArray()));
                    }
                }
            }

            private static string Identify(Series item, Episode[] rows) => LegacySeriesIdentities.Identify(item.Stored,
                rows.Where(episode => episode.Type is not (null or "special"))
                    .GroupBy(episode => episode.Type!, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal));

            private static string? Canonical(Episode episode) =>
                episode.Type is "ep" or "sequence" && episode.Identifier is string { Length: <= 32 } raw
                    && episode.Season is long season && episode.Number is long number
                    ? NativeIdentification.Normalize(episode.Type, raw, season, number)
                    : null;

            private void ReadBegin(Series item, Dictionary<long, Episode> episodes)
            {
                if (item.Begin is not { } id) return;
                if (!episodes.TryGetValue(id, out var episode) || episode.Series != item)
                    Conflict(item, "invalid-begin-episode", id);
                else if (Canonical(episode) is not { } identifier ||
                    !NativeIdentification.IsCanonical(item.Identification!, identifier, begin: true))
                    Report(item.Id, "unsupported-begin-episode", LegacyDiagnosticKind.Incomplete, id);
                else
                    item.BeginIdentifier = identifier;
            }

            internal LegacyExtraction Result(string fingerprint)
            {
                LegacyDiagnostic[] Findings(long? id) => findings.Where(finding => finding.Key.Series == id)
                    .OrderBy(finding => finding.Key.Code, StringComparer.Ordinal)
                    .Select(finding => new LegacyDiagnostic(finding.Key.Code, finding.Value.Kind, id, finding.Value.Row, finding.Value.Count))
                    .ToArray();
                static LegacyExtractionStatus StatusOf(IEnumerable<LegacyDiagnostic> diagnostics) => diagnostics.Select(diagnostic => diagnostic.Kind switch
                {
                    LegacyDiagnosticKind.Conflict => LegacyExtractionStatus.Conflicted,
                    LegacyDiagnosticKind.Incomplete => LegacyExtractionStatus.Incomplete,
                    _ => LegacyExtractionStatus.Complete
                }).DefaultIfEmpty(LegacyExtractionStatus.Complete).Max();
                static LegacyExtractionStatus Worst(LegacyExtractionStatus left, LegacyExtractionStatus right) => left > right ? left : right;

                var shared = Findings(null);
                // A finding about the source as a whole applies to every series in it.
                var floor = StatusOf(shared);
                if (historyUnavailable) floor = Worst(floor, LegacyExtractionStatus.Incomplete);
                var bySeries = findings.Keys.Where(key => key.Series is not null).Select(key => key.Series!.Value).ToHashSet();
                var result = series.Values.Select(item =>
                {
                    var diagnostics = bySeries.Contains(item.Id) ? Findings(item.Id) : [];
                    var withheld = historyUnavailable || item.HistoryDropped;
                    LegacyEpisode[] episodes = withheld ? [] : item.Episodes
                        .OrderBy(episode => episode.Season).ThenBy(episode => episode.Number).ThenBy(episode => episode.SourceId)
                        .ToArray();
                    LegacySeason[] seasons = withheld ? [] : item.Seasons
                        .Select(season => new LegacySeason(season.Key, season.Value.Ids.ToArray(), season.Value.Releases, season.Value.Downloaded)
                            { DownloadedReleaseIds = season.Value.DownloadedReleaseIds.Order().ToArray() })
                        .ToArray();
                    var aliases = item.Aliases.Values.OrderBy(alias => alias.Normalized, StringComparer.Ordinal).ToArray();
                    var tasks = item.Tasks.Order(StringComparer.Ordinal).ToArray();
                    var releases = episodes.SelectMany(episode => episode.Releases).ToArray();
                    return new LegacySeriesEvidence(item.Id, item.Name, item.Normalized, item.Stored, item.Identification ?? item.Stored ?? "auto",
                        item.BeginIdentifier, aliases, tasks, episodes, seasons,
                        Worst(floor, StatusOf(diagnostics)), diagnostics,
                        new(aliases.Length, tasks.Length, episodes.Length, releases.Length, releases.Count(release => release.Downloaded),
                            seasons.Length, seasons.Count(season => season.PackDownloaded), item.SkippedRows))
                    {
                        TitleDigests = releases.Where(release => item.Titles.ContainsKey(release.SourceId))
                            .ToDictionary(release => release.SourceId, release => item.Titles[release.SourceId])
                    };
                }).ToArray();
                var status = result.Select(item => item.Status).Append(floor).Max();
                return new(fingerprint, status, result, shared) { HistoryRead = historyRead };
            }

            private SqliteCommand Command(SqliteConnection db, SqliteTransaction transaction, string sql)
            {
                cancellation.ThrowIfCancellationRequested();
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                return command;
            }

            private object? Scalar(SqliteConnection db, SqliteTransaction transaction, string sql)
            {
                using var command = Command(db, transaction, sql);
                return command.ExecuteScalar();
            }

            /// <summary>Streams a table up to its bound.</summary>
            /// <returns>False, with a finding, when the table holds more rows than the bound.</returns>
            private bool Rows(SqliteConnection db, SqliteTransaction transaction, string sql, int limit, string code, Action<object[]> handle)
            {
                using var command = Command(db, transaction, sql + " LIMIT @limit");
                command.Parameters.AddWithValue("@limit", (long)limit + 1);
                using var row = command.ExecuteReader();
                var count = 0;
                var values = new object[row.FieldCount];
                while (row.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++count > limit)
                    {
                        Report(null, code, LegacyDiagnosticKind.Incomplete);
                        return false;
                    }
                    row.GetValues(values);
                    handle(values);
                }
                return true;
            }

            private static bool NativeName(string value) =>
                !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumNativeNameLength && !value.Any(c => c > 127 || char.IsControl(c));
        }
    }
}
