using FlexGet.Api.Series;
using FlexGet.DecisionPreview;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Simulation
{
    /// <summary>
    /// Resolves configured series names against the imported legacy library. The legacy database is
    /// only read: FlexGet.NET never creates, renames or migrates a series, and never writes an
    /// identification of its own.
    /// </summary>
    internal static class LegacySeriesIdentities
    {
        /// <summary>The upper bound of legacy rows read for one resolution.</summary>
        private const int Limit = 4096;

        /// <summary>One resolved legacy series.</summary>
        /// <param name="SeriesId">The legacy series row the configured name resolves to.</param>
        /// <param name="CanonicalName">The canonical legacy name of that series.</param>
        /// <param name="Identification">The verified identification mode of the series.</param>
        /// <param name="StoredIdentification">The identification stored in the legacy row, if any.</param>
        /// <param name="BeginEpisodeId">The legacy begin episode of the series, if any.</param>
        /// <param name="ViaAlternateName">True when the configured name is a legacy alternate name.</param>
        /// <param name="NativeSeriesId">The native series, when the identity comes from the native store (no Python row).</param>
        internal sealed record Row(long? SeriesId, string CanonicalName, string Identification,
            string? StoredIdentification, long? BeginEpisodeId, bool ViaAlternateName, string? NativeSeriesId = null);

        /// <summary>
        /// The resolved series of every configured name. A name that more than one legacy series
        /// claims is ambiguous: it has no row and no series is selected silently.
        /// </summary>
        internal sealed record Resolution(IReadOnlyDictionary<string, Row> Rows, IReadOnlySet<string> Ambiguous)
        {
            /// <summary>
            /// The series table was read completely and holds at least one series. Only then
            /// does a name without a row and not ambiguous mean the library does not have it:
            /// an empty library is not told apart from the wrong file.
            /// </summary>
            internal bool Listed { get; init; }

            internal Resolution ForRules(IEnumerable<FlexGet.OfflinePipeline.CompiledSeriesRule> rules)
            {
                var scoped = new Dictionary<string, Row>(Rows, StringComparer.Ordinal);
                var ambiguous = new HashSet<string>(Ambiguous, StringComparer.Ordinal);
                foreach (var rule in rules)
                {
                    var names = (rule.Options.AlternateNames ?? []).Prepend(rule.Name).ToArray();
                    var matches = names.Select(name => Rows.GetValueOrDefault(name)).OfType<Row>()
                        .DistinctBy(row => row.SeriesId).ToArray();
                    if (names.Any(Ambiguous.Contains) || matches.Length > 1)
                    {
                        scoped.Remove(rule.Name);
                        ambiguous.Add(rule.Name);
                    }
                    // A sequence series is also the one its configured alternate name names. An episodic
                    // one is not: whether the library has the configured series is then not established.
                    else if (matches is [{ Identification: "sequence" } named]) scoped.TryAdd(rule.Name, named);
                }
                return this with { Rows = scoped, Ambiguous = ambiguous };
            }
            /// <summary>The series rows that claim each ambiguous name.</summary>
            internal IReadOnlyDictionary<string, long[]> Claimants { get; init; } = new Dictionary<string, long[]>();

            /// <summary>The resolution of a library that has no usable series table.</summary>
            internal static Resolution Empty { get; } = new(new Dictionary<string, Row>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        }

        /// <summary>
        /// Resolves the configured names against the legacy library. A name identifies the series
        /// with the same canonical name, or the series that owns the legacy alternate name.
        /// </summary>
        internal static Resolution Read(SqliteConnection db, SqliteTransaction transaction, IReadOnlyList<string> names)
        {
            var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            if (names.Count == 0) return new(rows, ambiguous);
            var wanted = new HashSet<string>(names.Select(SeriesReader.NormalizeName), StringComparer.Ordinal);
            if (wanted.Count == 0) return new(rows, ambiguous);

            SqliteCommand Command(string sql)
            {
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.CommandTimeout = 2;
                return command;
            }

            // The stored identification is a short closed value. A longer or unreadable value is
            // not an identification this runtime knows.
            string? Stored(SqliteDataReader reader, int index)
            {
                if (reader.IsDBNull(index)) return null;
                var value = reader.GetString(index);
                // An empty value is an unset identification, exactly like a missing one.
                if (value.Length == 0) return null;
                return value.Length <= 16 ? value : "unsupported";
            }

            // The legacy schema has grown over time. A table that is not there simply holds no
            // evidence; it never invalidates the evidence of the tables that are there.
            bool Table(string name)
            {
                using var command = Command($"SELECT 1 FROM pragma_table_info('{name}') LIMIT 1");
                return command.ExecuteScalar() is not null;
            }

            // Every legacy series that claims one of the configured names.
            var claims = new Dictionary<string, Dictionary<long, SeriesClaim>>(StringComparer.Ordinal);
            var listed = false;
            using (var command = Command("SELECT id,name,name_lower,identified_by,begin_episode_id FROM series LIMIT @limit"))
            {
                command.Parameters.AddWithValue("@limit", Limit + 1);
                using var reader = command.ExecuteReader();
                var count = 0;
                while (reader.Read())
                {
                    if (++count > Limit) throw new InvalidDataException();
                    listed = true;
                    var canonical = reader.GetString(1);
                    var normalized = reader.IsDBNull(2) ? SeriesReader.NormalizeName(canonical) : reader.GetString(2);
                    if (!wanted.Contains(normalized)) continue;
                    Claim(claims, normalized, reader.GetInt64(0), canonical,
                        Stored(reader, 3), reader.IsDBNull(4) ? null : reader.GetInt64(4), false);
                }
            }

            // A legacy alternate name identifies the series that owns it. A library without the
            // alternate names still resolves its canonical names.
            if (Table("series_alternate_names"))
                using (var command = Command("SELECT a.series_id,a.alt_name_normalized,a.alt_name,s.name,s.identified_by,s.begin_episode_id FROM series_alternate_names a JOIN series s ON s.id=a.series_id LIMIT @limit"))
                {
                    command.Parameters.AddWithValue("@limit", Limit + 1);
                    using var reader = command.ExecuteReader();
                    var count = 0;
                    while (reader.Read())
                    {
                        if (++count > Limit) throw new InvalidDataException();
                        var normalized = reader.IsDBNull(1) ? (reader.IsDBNull(2) ? null : SeriesReader.NormalizeName(reader.GetString(2))) : reader.GetString(1);
                        if (normalized is null || !wanted.Contains(normalized)) continue;
                        Claim(claims, normalized, reader.GetInt64(0), reader.GetString(3),
                            Stored(reader, 4), reader.IsDBNull(5) ? null : reader.GetInt64(5), true);
                    }
                }

            // The identification of a series whose stored mode is automatic is derived from the
            // stored episode history, exactly like Python FlexGet derives it.
            var identifications = DeriveIdentifications(db, transaction, claims);

            var resolved = new Dictionary<string, Row>(StringComparer.Ordinal);
            foreach (var (normalized, claim) in claims)
            {
                if (claim.Count > 1) { ambiguous.Add(normalized); continue; }
                var only = claim.Values.Single();
                resolved[normalized] = new(only.Id, only.Canonical, identifications.GetValueOrDefault(only.Id) ?? only.Stored ?? "auto",
                    only.Stored, only.Begin, only.ViaAlternate);
            }
            // The result is keyed by the configured name, not by its normalized spelling.
            var ambiguousNames = new HashSet<string>(StringComparer.Ordinal);
            var claimants = new Dictionary<string, long[]>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var normalized = SeriesReader.NormalizeName(name);
                if (ambiguous.Contains(normalized))
                { ambiguousNames.Add(name); claimants[name] = [.. claims[normalized].Keys]; continue; }
                if (resolved.TryGetValue(normalized, out var row)) rows[name] = row;
            }
            return new(rows, ambiguousNames) { Listed = listed, Claimants = claimants };
        }

        /// <summary>
        /// The stored identification of every claimed series. A stored concrete mode is the
        /// identification; an automatic or missing mode is derived from the episode history.
        /// </summary>
        private static Dictionary<long, string> DeriveIdentifications(SqliteConnection db, SqliteTransaction transaction,
            Dictionary<string, Dictionary<long, SeriesClaim>> claims)
        {
            var result = new Dictionary<long, string>();
            var seriesIds = claims.Values.SelectMany(claim => claim.Keys).Distinct().ToArray();
            if (seriesIds.Length == 0) return result;
            using (var probe = db.CreateCommand())
            {
                probe.Transaction = transaction;
                probe.CommandText = "SELECT 1 FROM pragma_table_info('series_episodes') LIMIT 1";
                if (probe.ExecuteScalar() is null) return result;
            }
            var parameters = seriesIds.Select((_, index) => "@id" + index).ToArray();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 2;
            command.CommandText = "SELECT series_id,identified_by,COUNT(*) FROM series_episodes WHERE series_id IN (" +
                string.Join(',', parameters) + ") GROUP BY series_id,identified_by LIMIT @limit";
            for (int index = 0; index < seriesIds.Length; index++) command.Parameters.AddWithValue(parameters[index], seriesIds[index]);
            command.Parameters.AddWithValue("@limit", Limit + 1);
            var totals = new Dictionary<long, Dictionary<string, int>>();
            using (var reader = command.ExecuteReader())
            {
                var count = 0;
                while (reader.Read())
                {
                    if (++count > Limit) throw new InvalidDataException();
                    var seriesId = reader.GetInt64(0);
                    var identified = reader.IsDBNull(1) ? null : reader.GetString(1);
                    // Only episodes with a known type count towards the decision.
                    if (identified is null or "special") continue;
                    if (!totals.TryGetValue(seriesId, out var byType)) totals[seriesId] = byType = new(StringComparer.Ordinal);
                    byType[identified] = reader.GetInt32(2);
                }
            }
            foreach (var claim in claims.Values.SelectMany(claim => claim.Values).GroupBy(claim => claim.Id))
                result[claim.Key] = Identify(claim.First().Stored, totals.GetValueOrDefault(claim.Key));
            return result;
        }

        /// <summary>
        /// The identification of one series from its stored mode and the number of its episodes
        /// of each known type. Episodes without a type and specials are not counted.
        /// </summary>
        internal static string Identify(string? stored, IReadOnlyDictionary<string, int>? byType)
        {
            if (stored is "ep" or "date" or "sequence" or "id") return stored;
            if (stored is not (null or "" or "auto")) return "unsupported";
            if (byType is null || byType.Count == 0) return "auto";
            int total = byType.Values.Sum();
            // The episode identification locks in first, at two seen episodes.
            if (byType.TryGetValue("ep", out int episodes) && episodes >= 2 && episodes > total / 3d) return "ep";
            // A single known type locks in at three episodes, otherwise at five episodes.
            string best = byType.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal).First().Key;
            return byType.Count == 1 && total >= 3 || total >= 5 ? best : "auto";
        }

        private static void Claim(Dictionary<string, Dictionary<long, SeriesClaim>> claims, string name, long id, string canonical,
            string? stored, long? begin, bool viaAlternate)
        {
            if (!claims.TryGetValue(name, out var series)) claims[name] = series = new();
            series[id] = new(id, canonical, stored, begin, viaAlternate);
        }

        /// <summary>One claimed legacy series.</summary>
        private sealed record SeriesClaim(long Id, string Canonical, string? Stored, long? Begin, bool ViaAlternate);
    }
}