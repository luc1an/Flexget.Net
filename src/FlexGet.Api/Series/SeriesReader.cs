using FlexGet.Persistence;
using FlexGet.Api.State;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.Configuration;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Series
{
    public sealed record SeriesItem(object Id, string Name, string[] AlternateNames, string[] InTasks)
    {
        public string? HistoryState { get; init; }
        public string? HistorySource { get; init; }
        public object? Episodes { get; init; }
        public object? Seasons { get; init; }
        public string[]? Refusals { get; init; }
        public string? ArtworkUrl { get; init; }
        public string? ArtworkStatus { get; init; }
        public MetadataAssociation? Metadata { get; init; }
    }
    public sealed record LibraryEpisode(string Identifier, string Quality, int ProperCount, bool? Downloaded, string State, string Origin);
    public sealed record SeriesPage(IReadOnlyList<SeriesItem> Items, long Total, int Page, int PerPage);
    public sealed class LegacySeriesSchemaException() : Exception("The legacy database does not contain the supported series schema.");

    /// <summary>Legacy library reads before activation; owner-scoped native library reads after activation.</summary>
    public sealed class SeriesReader(IConfiguration configuration, ImportedSources? sources = null, ISeriesArtworkLookup? artwork = null, NativeStateStore? state = null, IExecutionHistoryStore? history = null)
    {
        public SeriesPage List(string inConfig = "configured", string? query = null, int page = 1, int perPage = 20, string order = "asc", CancellationToken cancellation = default, string owner = "")
        {
            if (inConfig is not ("configured" or "unconfigured" or "all"))
                throw new ArgumentException("in_config must be configured, unconfigured or all");
            if (order is not ("asc" or "desc")) throw new ArgumentException("order must be asc or desc");
            if (page < 1 || perPage < 1) throw new ArgumentException("page and per_page must be positive");
            perPage = Math.Min(perPage, 100);
            if (NativeAuthority) return NativeList(owner, inConfig, query, page, perPage, order, cancellation);
            using var lease = sources?.Acquire();
            using var db = Open(lease?.DatabasePath);
            var filter = inConfig switch
            {
                "configured" => "EXISTS (SELECT 1 FROM series_tasks st WHERE st.series_id = s.id)",
                "unconfigured" => "NOT EXISTS (SELECT 1 FROM series_tasks st WHERE st.series_id = s.id)",
                _ => "1=1"
            };
            var where = $"WHERE {filter} AND (@literal IS NULL OR s.name LIKE @literal ESCAPE '\\' OR (@normalized IS NOT NULL AND s.name_lower LIKE @normalized ESCAPE '\\'))";
            using var count = db.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM series s {where}";
            AddSearch(count, query);
            var total = Convert.ToInt64(count.ExecuteScalar());
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT s.id, s.name FROM series s {where}
                ORDER BY s.name COLLATE NOCASE {(order == "desc" ? "DESC" : "ASC")}, s.id ASC
                LIMIT @limit OFFSET @offset
                """;
            AddSearch(cmd, query);
            cmd.Parameters.AddWithValue("@limit", perPage);
            cmd.Parameters.AddWithValue("@offset", checked((long)(page - 1) * perPage));
            var ids = new List<(long Id, string Name)>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) ids.Add((reader.GetInt64(0), reader.GetString(1)));
            var items = WithArtwork(WithAssociations(db, ids), db.DataSource, cancellation, owner);
            return new SeriesPage(items, total, page, perPage);
        }

        public SeriesItem? Get(long id, CancellationToken cancellation = default, string owner = "") => Get(id.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellation, owner);

        public SeriesItem? Get(string id, CancellationToken cancellation = default, string owner = "")
        {
            if (NativeAuthority) return NativeGet(owner, id, cancellation);
            if (!long.TryParse(id, out var legacyId)) return null;
            using var lease = sources?.Acquire();
            using var db = Open(lease?.DatabasePath);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT name FROM series WHERE id=@id";
            cmd.Parameters.AddWithValue("@id", id);
            var name = cmd.ExecuteScalar() as string;
            return name is null ? null : WithArtwork(WithAssociations(db, [(legacyId, name)]), db.DataSource, cancellation, owner)[0];
        }

        public bool InvalidateArtwork(long id) => InvalidateArtwork(id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public bool InvalidateArtwork(string id, string owner = "", CancellationToken cancellation = default)
        {
            if (NativeAuthority)
            {
                var item = NativeGet(owner, id, cancellation);
                if (item is null) return false;
                if (artwork is TmdbSeriesArtwork provider && item.Metadata is { } metadata)
                    provider.RefreshMetadata(owner, metadata.Key, metadata.Version, cancellation);
                return true;
            }
            if (!long.TryParse(id, out var legacyId)) return false;
            using var lease = sources?.Acquire();
            using var db = Open(lease?.DatabasePath);
            using var read = db.CreateCommand();
            read.CommandText = "SELECT name FROM series WHERE id=@id";
            read.Parameters.AddWithValue("@id", id);
            if (read.ExecuteScalar() is not string name) return false;
            artwork?.Invalidate(new(SeriesArtworkIdentity.Source(db.DataSource), legacyId, name, []));
            return true;
        }

        // A storage probe only: no library projection, association or artwork lookup.
        internal void ProbeLegacyStorage()
        {
            using var lease = sources?.Acquire();
            using var db = Open(lease?.DatabasePath);
        }

        private bool NativeAuthority => (history as ExecutionHistoryStore)?.InstallationAuthority()?.Authority == ExecutionHistoryStore.NativeAuthority;

        private ILookup<string, string> ConfiguredAssociations(CancellationToken cancellation)
        {
            var tasks = sources is null ? null : ConfiguredSeriesTasks.Read(sources, TimeProvider.System, cancellation);
            if (tasks is null) throw new InvalidOperationException("Native library configuration unavailable.");
            return tasks.SelectMany(t => t.Rules.SelectMany(r => (r.Options.AlternateNames ?? []).Prepend(r.Name)
                .Select(NormalizeName).Select(n => (Name: n, Task: t.Name)))).ToLookup(t => t.Name, t => t.Task, StringComparer.Ordinal);
        }
        private static string[] AssociatedTasks(NativeSeriesRecord series, string[] aliases, ILookup<string, string> configured) =>
            aliases.Append(series.CanonicalName).SelectMany(n => configured[NormalizeName(n)]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        private SeriesPage NativeList(string owner, string inConfig, string? query, int page, int perPage, string order, CancellationToken cancellation)
        {
            var configured = ConfiguredAssociations(cancellation);
            var all = state!.ListSeries(owner, cancellation).Select(series =>
            {
                var aliases = state.SeriesAliases(owner, series.Id, cancellation).Select(a => a.Alias).ToArray();
                var associations = AssociatedTasks(series, aliases, configured);
                return (Series: series, Aliases: aliases, Tasks: associations);
            }).Where(x => inConfig == "all" || (x.Tasks.Length != 0) == (inConfig == "configured"));
            if (!string.IsNullOrWhiteSpace(query))
            {
                var literal = query.Trim(); var normalized = NormalizeName(literal);
                all = all.Where(x => x.Series.CanonicalName.Contains(literal, StringComparison.OrdinalIgnoreCase) ||
                    x.Aliases.Any(a => a.Contains(literal, StringComparison.OrdinalIgnoreCase)) ||
                    normalized.Length != 0 && x.Series.NormalizedName.Contains(normalized, StringComparison.Ordinal));
            }
            var sorted = (order == "desc" ? all.OrderByDescending(x => x.Series.CanonicalName, StringComparer.OrdinalIgnoreCase)
                : all.OrderBy(x => x.Series.CanonicalName, StringComparer.OrdinalIgnoreCase)).ThenBy(x => x.Series.Id, StringComparer.Ordinal).ToArray();
            var metadata = state.SeriesLibraryMetadata(owner);
            return new(sorted.Skip((int)Math.Min(sorted.LongLength, (long)(page - 1) * perPage)).Take(perPage).Select(x => NativeItem(owner, x.Series, x.Aliases, x.Tasks, metadata)).ToArray(), sorted.LongLength, page, perPage);
        }

        private SeriesItem? NativeGet(string owner, string id, CancellationToken cancellation)
        {
            if (state!.GetSeries(owner, id, cancellation) is not { } series) return null;
            var aliases = state.SeriesAliases(owner, id, cancellation).Select(a => a.Alias).ToArray();
            var item = NativeItem(owner, series, aliases, AssociatedTasks(series, aliases, ConfiguredAssociations(cancellation)), state.SeriesLibraryMetadata(owner));
            var native = (ExecutionHistoryStore)history!;
            var authority = native.InstallationAuthority();
            var inputs = RssSimulations.NativeInputs(state, native, owner, authority?.Boundary, null, cancellation);
            var associations = state.Associations(owner);
            var episodes = state.EpisodeHistory(owner, id, cancellation).Select(e => new LibraryEpisode(e.Identifier, e.Quality, e.ProperCount, e.Downloaded, e.State.ToString().ToLowerInvariant(), e.Origin))
                .Concat(inputs.Events.Where(e => e.HasIdentity && associations.Resolve(e.SeriesId, e.ConfiguredSeries, e.CanonicalSeries).Is(id))
                    .Select(e => new LibraryEpisode(e.Episode!, e.Quality!, e.ProperCount!.Value, null, e.Kind, "native-event"))).ToArray();
            if (episodes.Length > 4096) throw new NativeHistoryOverflowException("Native library episode history exceeds the supported bound.");
            return item with
            {
                Episodes = episodes,
                Seasons = state.SeasonHistory(owner, id, cancellation).Select(s => new { s.Season, s.PackDownloaded, s.Origin }).ToArray(),
                Refusals = UnifiedReleaseHistory.Read(state, inputs, owner, id, cancellation).Refusals.Select(r => r.Code).Distinct().ToArray()
            };
        }

        private SeriesItem NativeItem(string owner, NativeSeriesRecord series, string[] aliases, string[] tasks, IReadOnlyList<MetadataAssociation> known)
        {
            var target = new MetadataTarget("tv", "native-series:" + state!.Identity()?.StateId, series.Id, series.CanonicalName);
            var names = aliases.Append(series.CanonicalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var established = known.Where(m => m.Selection is "manual" or "automatic" or "cleared" && names.Contains(m.Name)).ToArray();
            var association = known.FirstOrDefault(m => m.Key == target.Key);
            if (association is null && established.Select(m => (m.Selection == "cleared", m.TmdbId)).Distinct().Count() == 1)
                association = established.OrderByDescending(m => m.Selection == "manual").ThenByDescending(m => m.UpdatedAt).First();
            try { association ??= state.RegisterMetadata(owner, target); }
            catch (MetadataProblem) { /* Optional metadata capacity does not hide the library. */ }
            return new(series.Id, series.CanonicalName, aliases, tasks)
            {
                HistoryState = series.HistoryState.ToString().ToLowerInvariant(), HistorySource = series.Origin,
                ArtworkUrl = association?.Information?.PosterUrl, ArtworkStatus = association?.Status ?? "provider_error", Metadata = association
            };
        }

        internal static IReadOnlyDictionary<long, SeriesArtworkIdentity> ArtworkIdentities(string databasePath, IReadOnlyList<(long Id, string Name)> rows, string? scope = null)
        {
            if (rows.Count == 0) return new Dictionary<long, SeriesArtworkIdentity>();
            var source = SeriesArtworkIdentity.Source(databasePath);
            using var db = ReadOnlyDatabase.Open(databasePath);
            Dictionary<long, List<string>> aliases;
            try { aliases = ReadAssociations(db, "series_alternate_names", "alt_name", rows.ToList()); }
            catch (SqliteException) { aliases = []; } // Optional metadata never requires a newer imported schema.
            bool providerCache = false;
            try
            {
                using var check = db.CreateCommand();
                check.CommandText = "SELECT s.tmdb_id,s.title,s.year,r.search FROM trakt_show_search_results r JOIN trakt_shows s ON s.id=r.series_id LIMIT 0";
                using var _ = check.ExecuteReader(); providerCache = true;
            }
            catch (SqliteException) { } // Old imports and installations without Trakt caches are supported.
            return rows.DistinctBy(row => row.Id).ToDictionary(row => row.Id, row =>
            {
                var alternateNames = aliases.GetValueOrDefault(row.Id)?.ToArray() ?? [];
                ImportedSeriesMetadata? evidence = null;
                if (providerCache)
                    try { evidence = ImportedMetadata(db, row.Name, alternateNames); }
                    catch (Exception e) when (e is SqliteException or InvalidCastException or FormatException or OverflowException) { }

                return new SeriesArtworkIdentity(source, row.Id, row.Name, alternateNames, evidence) { Scope = scope };
            });
        }

        private static ImportedSeriesMetadata? ImportedMetadata(SqliteConnection db, string name, string[] alternateNames)
        {
            var names = new[] { name }.Concat(alternateNames).Where(SeriesMetadataNames.Safe).DistinctBy(SeriesMetadataNames.Normalize).Take(4).ToArray();
            if (names.Length == 0) return null;
            using var read = db.CreateCommand();
            var parameters = names.Select((value, index) => { var parameter = "@name" + index; read.Parameters.AddWithValue(parameter, value); return parameter; }).ToArray();
            // r.series_id belongs to Trakt, NOT to the imported library's series table.
            read.CommandText = "SELECT DISTINCT s.tmdb_id,s.title,s.year FROM trakt_show_search_results r JOIN trakt_shows s ON s.id=r.series_id WHERE r.search COLLATE NOCASE IN (" + string.Join(',', parameters) + ") LIMIT 17";
            var matches = new List<ImportedSeriesMetadata>(); int count = 0;
            using var rows = read.ExecuteReader();
            while (rows.Read())
            {
                if (++count > 16) return null;
                if (rows.IsDBNull(0) || rows.IsDBNull(1) || rows.IsDBNull(2)) continue;
                var title = rows.GetString(1); long id = rows.GetInt64(0); long year = rows.GetInt64(2);
                if (id > 0 && year is >= 1870 and <= 2100 && SeriesMetadataNames.Safe(title) && names.Any(value => SeriesMetadataNames.Normalize(value) == SeriesMetadataNames.Normalize(title)))
                    matches.Add(new(id, title, (int)year));
            }
            return matches.Distinct().ToArray() is [var unique] ? unique : null;
        }

        private SeriesItem[] WithArtwork(SeriesItem[] items, string databasePath, CancellationToken cancellation, string owner)
        {
            if (artwork is null) return items;
            IReadOnlyDictionary<long, SeriesArtworkIdentity> metadata;
            try { metadata = ArtworkIdentities(databasePath, items.Select(item => ((long)item.Id, item.Name)).ToArray(), SeriesArtworkIdentity.PersistentScope(databasePath, configuration)); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException)
            { return items.Select(item => item with { ArtworkStatus = "provider_error" }).ToArray(); }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            budget.CancelAfter(TimeSpan.FromSeconds(6));
            var results = new SeriesItem[items.Length];
            Parallel.For(0, items.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
            {
                cancellation.ThrowIfCancellationRequested();
                var item = items[index];
                SeriesArtworkResolution resolved;
                try
                {
                    bool allowNetwork = index < 20 && !budget.IsCancellationRequested;
                    resolved = artwork.ResolveManaged(owner, metadata[(long)item.Id],
                        allowNetwork ? budget.Token : cancellation, allowNetwork);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { resolved = new("timeout"); }
                results[index] = item with { ArtworkUrl = MediaArtwork.Url(resolved.PosterPath, 185), ArtworkStatus = resolved.Status, Metadata = resolved.Association };
            });
            return results;
        }

        private SqliteConnection Open(string? overridePath = null)
        {
            var path = overridePath ?? configuration["FLEXGET_LEGACY_DB"];
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("FLEXGET_LEGACY_DB is not configured");
            if (!File.Exists(path)) throw new FileNotFoundException("Legacy SQLite database not found", path);
            var db = ReadOnlyDatabase.Open(path);
            try
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT 'series', name FROM pragma_table_info('series')
                    UNION ALL SELECT 'series_tasks', name FROM pragma_table_info('series_tasks')
                    UNION ALL SELECT 'series_alternate_names', name FROM pragma_table_info('series_alternate_names')
                    """;
                var columns = new HashSet<(string, string)>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) columns.Add((reader.GetString(0), reader.GetString(1)));
                (string, string)[] required = [("series", "id"), ("series", "name"), ("series", "name_lower"),
                    ("series_tasks", "series_id"), ("series_tasks", "name"),
                    ("series_alternate_names", "series_id"), ("series_alternate_names", "alt_name")];
                if (required.Any(column => !columns.Contains(column))) throw new LegacySeriesSchemaException();
                return db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        private static void AddSearch(SqliteCommand cmd, string? query)
        {
            query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
            // LIKE metacharacters are literal searches, including punctuation-only queries.
            var normalized = query is null || query.IndexOfAny(['%', '_', '\\']) >= 0 ? null : NormalizeName(query);
            cmd.Parameters.AddWithValue("@literal", query is null ? DBNull.Value : "%" + EscapeLike(query) + "%");
            cmd.Parameters.AddWithValue("@normalized", string.IsNullOrEmpty(normalized) ? DBNull.Value : "%" + EscapeLike(normalized) + "%");
        }

        // FlexGet 3.22.6 normalize_series_name, used for its legacy name_lower column.
        internal static string NormalizeName(string name)
        {
            name = name.ToLowerInvariant().Replace("&amp;", " and ").Replace("&", " and ");
            name = new string(name.Where(c => c is not ('\'' or '\\')).Select(c => "_./-,[]():".Contains(c) ? ' ' : c).ToArray());
            return string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        private static SeriesItem[] WithAssociations(SqliteConnection db, List<(long Id, string Name)> rows)
        {
            if (rows.Count == 0) return [];
            var aliases = ReadAssociations(db, "series_alternate_names", "alt_name", rows);
            var tasks = ReadAssociations(db, "series_tasks", "name", rows);
            return rows.Select(row => new SeriesItem(row.Id, row.Name,
                aliases.GetValueOrDefault(row.Id)?.ToArray() ?? [], tasks.GetValueOrDefault(row.Id)?.ToArray() ?? [])).ToArray();
        }

        private static Dictionary<long, List<string>> ReadAssociations(SqliteConnection db, string table, string column, List<(long Id, string Name)> rows)
        {
            using var cmd = db.CreateCommand();
            var parameters = rows.Select((row, index) =>
            {
                var parameter = "@id" + index;
                cmd.Parameters.AddWithValue(parameter, row.Id);
                return parameter;
            }).ToArray();
            // Table/column names are internal constants; all series IDs are parameters.
            cmd.CommandText = $"SELECT series_id, {column} FROM {table} WHERE series_id IN ({string.Join(",", parameters)}) ORDER BY {column}";
            using var reader = cmd.ExecuteReader();
            var result = new Dictionary<long, List<string>>();
            while (reader.Read())
            {
                if (reader.IsDBNull(1)) continue;
                var id = reader.GetInt64(0);
                if (!result.TryGetValue(id, out var values)) result[id] = values = [];
                values.Add(reader.GetString(1));
            }
            return result;
        }

        private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    }
}
