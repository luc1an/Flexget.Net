using System.Globalization;
using FlexGet.Core.Execution;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using FlexGet.Quality;
using FlexGet.OfflinePipeline;
using FlexGet.SeriesParsing;
using FlexGet.Rss;
using FlexGet.StatefulCompatibility;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Simulation
{
    internal sealed record HistorySnapshot(SyntheticState State, string[] Issues, int Seen, int Failures, int Episodes,
        bool SharedComplete = true, IReadOnlyDictionary<string, string[]>? ScopeIssues = null, string[]? SharedIssues = null)
    {
        /// <summary>
        /// A series history that could not be read holds, or may hold, one quality of an
        /// episode downloaded more than once.
        /// </summary>
        public bool RepeatedInUnreadable { get; init; }
        /// <summary>The native series, begin and source each sequence history was read from, by rule.</summary>
        public IReadOnlyDictionary<string, string> SequenceBasis { get; init; } = new Dictionary<string, string>();
    }

    /// <summary>Relevant legacy rows to immutable evaluator inputs; never learns, migrates or writes.</summary>
    internal static class LegacyHistory
    {
        private const int Limit = 4096;

        /// <summary>The canonical form of a stored ep identifier, or null when it disagrees with the stored numbers.</summary>
        internal static string? CanonicalEpisodeIdentifier(string raw, long season, long episode)
        {
            if (season is < 0 or > int.MaxValue || episode is < 0 or > int.MaxValue) return null;
            var match = System.Text.RegularExpressions.Regex.Match(raw, "^S([0-9]+)E([0-9]+)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s == season &&
                long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var e) && e == episode
                ? string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{episode:00}")
                : null;
        }

        /// <summary>The quality a stored release description names, or null when it is not understood.</summary>
        internal static QualityValue? StoredQuality(string description) =>
            description == "unknown" ? OfflineQuality.ParseTitle("").Value : OfflineQuality.ParseDescription(description).Value;

        /// <summary>What the library holds for one configured series, without any feed.</summary>
        /// <param name="BeginOnly">A sequence series nothing was downloaded of: evaluated, and acquired only from native history.</param>
        internal sealed record SeriesEvidence(string[] Issues, bool Unlisted, bool BeginOnly);
        internal sealed record LibraryEvidence(string[] SharedIssues, IReadOnlyList<SeriesEvidence> Series, bool Repeated);

        /// <summary>
        /// Every configured series on its own, by the same reading an evaluation does. No row
        /// or time bound across series applies: no evaluation loads them all.
        /// </summary>
        internal static LibraryEvidence Assess(SqliteConnection db, SqliteTransaction transaction, PreviewPlan plan,
            LegacySeriesIdentities.Resolution identities, DateOnly referenceDate, CancellationToken cancellation)
        {
            var shared = ReadPart(db, transaction, plan, [], "", "T1", null, referenceDate, cancellation, identities: identities, sharedOnly: true);
            var wide = shared.Issues.ToList(); var series = new List<SeriesEvidence>(); var repeated = false;
            foreach (var rule in plan.Pipeline.SeriesRules.Where(rule => rule.Acceptance is not null))
            {
                cancellation.ThrowIfCancellationRequested();
                var part = ReadPart(db, transaction, plan, [], "", "T1", null, referenceDate, cancellation, identities: identities, selectedScope: rule, scopeOnly: true);
                var history = part.State.SeriesHistories.SingleOrDefault();
                if (!part.SharedComplete) wide.AddRange(part.Issues);
                series.Add(new(part.Issues, history?.Unlisted == true && part.Issues.Length == 0,
                    part.Issues.Length == 0 && history is { Identification: "sequence" } && !history.Releases.Any(release => release.Downloaded)));
                repeated |= part.Issues.Length > 0 ? MayRepeat(db, transaction, identities, rule.Name, cancellation)
                    : Api.Execution.RepeatedDownloadExecution.InHistory(part.State);
            }
            return new([.. wide.Distinct()], series, repeated);
        }

        internal static HistorySnapshot Read(SqliteConnection db, SqliteTransaction transaction, PreviewPlan plan,
            IReadOnlyList<RssEntry> entries, string task, string taskId, string? timeZone, DateOnly referenceDate, CancellationToken cancellation,
            LegacySeriesIdentities.Resolution? identities = null, CandidateParsing? parsing = null)
        {
            parsing ??= new();
            var shared = ReadPart(db, transaction, plan, entries, task, taskId, timeZone, referenceDate, cancellation, identities: identities, sharedOnly: true, parsing: parsing);
            var scopes = new List<CompiledSeriesRule>();
            foreach (var entry in entries)
                foreach (var rule in plan.Pipeline.SeriesRules)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var parsed = parsing.Parse(entry.Id, SeriesParsePhase.History, entry.Title, rule.Name,
                        rule.Options with { ReferenceDate = referenceDate }, null, cancellation);
                    if (parsed.Status == SeriesParseStatus.OperationLimit) break;
                    if (parsed.Value is null) continue;
                    if (rule.Acceptance is not null && scopes.All(s => s.Name != rule.Name)) scopes.Add(rule);
                    break;
                }
            bool multi = plan.Pipeline.SeriesRules.Count > 0;
            if (!multi && plan.Pipeline.EpisodeAcceptance is { } options && plan.Pipeline.SeriesName is { } name)
                scopes.Add(new(name, plan.Pipeline.SeriesOptions!, options));
            var histories = new List<EpisodeAcceptanceSnapshot>(); var issues = shared.Issues.ToList();
            var scopeIssues = new Dictionary<string, string[]>(StringComparer.Ordinal); int count = shared.Seen + shared.Failures;
            // What concerns every series: the database, its schema and the bounds on reading it.
            var wide = new List<string>(); bool repeated = false;
            foreach (var rule in scopes)
            {
                var part = ReadPart(db, transaction, plan, entries, task, taskId, timeZone, referenceDate, cancellation, identities: identities, selectedScope: rule, scopeOnly: true, parsing: parsing);
                var history = part.State.SeriesHistories.SingleOrDefault() ?? part.State.EpisodeAcceptance ?? new(rule.Name, false, true, true, []);
                var problems = part.Issues;
                if (!part.SharedComplete) wide.AddRange(problems);
                if (history.Releases.Count > Limit - count)
                { problems = ["legacy-history-combined-row-limit"]; history = new(rule.Name, false, true, true, []); wide.AddRange(problems); }
                if (problems.Length > 0) repeated |= MayRepeat(db, transaction, identities, rule.Name, cancellation);
                count += history.Releases.Count; histories.Add(history); scopeIssues[rule.Name] = problems; issues.AddRange(problems);
            }
            // A series history that could not be read leaves the others as they are. For one
            // series alone the snapshot is that history.
            bool complete = shared.State.Complete && wide.Count == 0 && (multi || histories.All(h => h.Complete));
            var state = new SyntheticState("legacy-snapshot", complete,
                shared.State.Seen, shared.State.Failures, episodeAcceptance: multi ? null : histories.SingleOrDefault(), seriesHistories: multi ? histories : []);
            return new(state, issues.Distinct().ToArray(), shared.Seen, shared.Failures, count - shared.Seen - shared.Failures,
                shared.State.Complete && wide.Count == 0, scopeIssues, [.. shared.Issues.Concat(wide).Distinct()])
            { RepeatedInUnreadable = repeated };
        }

        /// <summary>
        /// Whether the rows of a series that could not be read hold one stored quality of an
        /// episode downloaded twice; true as well when that cannot be asked.
        /// </summary>
        private static bool MayRepeat(SqliteConnection db, SqliteTransaction transaction,
            LegacySeriesIdentities.Resolution? identities, string name, CancellationToken cancellation)
        {
            long[] series = identities?.Rows.GetValueOrDefault(name) is { SeriesId: { } rowId } ? [rowId]
                : identities?.Claimants.GetValueOrDefault(name) ?? [];
            try
            {
                foreach (var id in series)
                {
                    cancellation.ThrowIfCancellationRequested();
                    using var command = db.CreateCommand();
                    command.Transaction = transaction; command.CommandTimeout = 2;
                    command.CommandText = "SELECT 1 FROM series_episodes e JOIN episode_releases r ON r.episode_id=e.id " +
                        "WHERE e.series_id=@id AND r.downloaded=1 GROUP BY e.identifier,r.quality HAVING COUNT(*)>1 LIMIT 1";
                    command.Parameters.AddWithValue("@id", id);
                    if (command.ExecuteScalar() is not null) return true;
                }
                return false;
            }
            catch (SqliteException) { cancellation.ThrowIfCancellationRequested(); return true; }
        }

        private static HistorySnapshot ReadPart(SqliteConnection db, SqliteTransaction transaction, PreviewPlan plan,
            IReadOnlyList<RssEntry> entries, string task, string taskId, string? timeZone, DateOnly referenceDate, CancellationToken cancellation,
            LegacySeriesIdentities.Resolution? identities = null, CompiledSeriesRule? selectedScope = null, bool sharedOnly = false, bool scopeOnly = false, CandidateParsing? parsing = null)
        {
            parsing ??= new();
            var seen = new List<SeenRecord>(); var failures = new List<FailureRecord>(); var episodes = new List<EpisodeHistoryRecord>();
            string phase = "legacy-history";
            // Set when the failure is not of the one series being read.
            bool beyondSeries = false;
            var issues = new List<string>(); EpisodeAcceptanceSnapshot? acceptance = null; var histories = new List<EpisodeAcceptanceSnapshot>();
            SqliteCommand Command(string sql)
            { cancellation.ThrowIfCancellationRequested(); var c = db.CreateCommand(); c.Transaction = transaction; c.CommandText = sql; c.CommandTimeout = 2; return c; }
            bool Schema(string table, params string[] columns)
            {
                using var c = Command($"SELECT name FROM pragma_table_info('{table}')"); using var r = c.ExecuteReader();
                var found = new HashSet<string>(); while (r.Read()) found.Add(r.GetString(0));
                return columns.All(found.Contains);
            }
            void Require(bool ok) { if (!ok) throw new InvalidDataException(); }
            void RequireShared(bool ok) { if (!ok) beyondSeries = true; Require(ok); }
            string Text(SqliteDataReader r, int i, int max = 1024)
            { Require(r.GetFieldType(i) == typeof(string)); var v = r.GetString(i); Require(v.Length <= max); return v; }
            long Integer(SqliteDataReader r, int i) { Require(r.GetFieldType(i) == typeof(long)); return r.GetInt64(i); }
            string CanonicalIdentifier(string mode, string raw, long season, long episode)
            {
                var canonical = mode == "sequence" ? NativeIdentification.Normalize(mode, raw, season, episode) : CanonicalEpisodeIdentifier(raw, season, episode);
                Require(canonical is not null);
                return canonical!;
            }
            bool Flag(SqliteDataReader r, int i) { var v = Integer(r, i); Require(v is 0 or 1); return v == 1; }
            void Budget() { cancellation.ThrowIfCancellationRequested(); RequireShared(seen.Count + failures.Count + episodes.Count < Limit); }
            try
            {
                // Unrelated legacy cache tables can contain orphan rows. Validate selected
                // evidence and its required parents rather than claiming whole-database integrity.
                if (!scopeOnly && (plan.StateRules.Seen || plan.StateRules.Movies))
                {
                    Require(Schema("seen_entry", "id", "feed", "added", "local") && Schema("seen_field", "id", "seen_entry_id", "field", "value"));
                    // The verified seen predicate compares field VALUES, not just matching field names.
                    // Only the fields a seen rule looks up can match a row.
                    var looked = (plan.StateRules.Seen ? plan.StateRules.SeenFields : []).Concat(plan.StateRules.Movies ? MovieMetadata.Fields : [])
                        .ToHashSet(StringComparer.Ordinal);
                    var values = entries.SelectMany(e => e.Fields.Where(p => looked.Contains(p.Key)).Select(p => p.Value))
                        .Where(v => v.Kind is RssValueKind.String or RssValueKind.Integer)
                        .Select(v => v.Text ?? v.Integer!.Value.ToString(CultureInfo.InvariantCulture)).Where(v => v.Length is > 0 and <= 1024).Distinct().ToArray();
                    if (values.Length > 4096) throw new InvalidDataException();
                    if (values.Length > 0)
                    {
                        using var c = Command("SELECT f.id,e.id,e.feed,e.added,e.local,f.field,f.value FROM seen_field f LEFT JOIN seen_entry e ON e.id=f.seen_entry_id WHERE f.value IN (" + string.Join(',', values.Select((_, i) => "@v" + i)) + ") ORDER BY e.id,f.id LIMIT 4097");
                        for (int i = 0; i < values.Length; i++) c.Parameters.AddWithValue("@v" + i, values[i]);
                        using var r = c.ExecuteReader(); var owners = new Dictionary<long, string>();
                        while (r.Read())
                        {
                            Budget(); long id = Integer(r, 1);
                            if (!owners.TryGetValue(id, out var owner)) owners[id] = owner = "O" + (owners.Count + 1);
                            // Seen added time is required for evidence only; it is never compared to the clock.
                            var added = DateTime.Parse(Text(r, 3, 64), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces);
                            string? scopeTask = r.IsDBNull(2) ? null : Text(r, 2, 256) == task ? taskId : "T998";
                            seen.Add(new("H" + (seen.Count + 1), owner, scopeTask, r.IsDBNull(4) ? null : Flag(r, 4), Text(r, 5, 64), Text(r, 6), new DateTimeOffset(DateTime.SpecifyKind(added, DateTimeKind.Utc))));
                        }
                    }
                }
                if (!scopeOnly && plan.StateRules.RetryFailed)
                {
                    Require(Schema("failed", "id", "title", "url", "count", "retry_time"));
                    // In batches: SQLite bounds how deep one condition may be.
                    foreach (var batch in entries.Select(e => (e.Title, Url: e.Fields.TryGetValue("original_url", out var u) ? u.Text! : e.Url)).Distinct().Chunk(200))
                    {
                        using var c = Command("SELECT title,url,count,retry_time FROM failed WHERE " + string.Join(" OR ", batch.Select((_, i) => $"(title=@t{i} AND url=@u{i})")) + " ORDER BY id LIMIT 4097");
                        for (int i = 0; i < batch.Length; i++) { c.Parameters.AddWithValue("@t" + i, batch[i].Title); c.Parameters.AddWithValue("@u" + i, batch[i].Url); }
                        using var r = c.ExecuteReader();
                        while (r.Read())
                        {
                            Budget(); long count = Integer(r, 2); Require(count is >= 0 and <= 101);
                            DateTimeOffset? retry = null;
                            if (!r.IsDBNull(3))
                            {
                                var value = Text(r, 3, 64);
                                if (value.EndsWith('Z') || System.Text.RegularExpressions.Regex.IsMatch(value, "[+-][0-9]{2}:[0-9]{2}$")) retry = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).ToUniversalTime();
                                else if (!string.IsNullOrWhiteSpace(timeZone))
                                {
                                    var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone); var date = DateTime.SpecifyKind(DateTime.Parse(value, CultureInfo.InvariantCulture), DateTimeKind.Unspecified);
                                    Require(!zone.IsAmbiguousTime(date) && !zone.IsInvalidTime(date)); retry = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date, zone));
                                }
                                else { issues.Add("legacy-retry-timezone-unverified"); break; }
                            }
                            failures.Add(new("F" + (failures.Count + 1), Text(r, 0), Text(r, 1), (int)count, retry));
                        }
                    }
                }
                var scopes = plan.Pipeline.SeriesRules.Where(r => r.Acceptance is not null).ToArray();
                bool multiple = plan.Pipeline.SeriesRules.Count > 0;
                if (sharedOnly) scopes = [];
                else if (selectedScope is not null) scopes = [selectedScope];
                else if (multiple)
                {
                    var matched = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var entry in entries)
                        foreach (var candidate in plan.Pipeline.SeriesRules)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var parseResult = parsing.Parse(entry.Id, SeriesParsePhase.History, entry.Title, candidate.Name,
                                candidate.Options with { ReferenceDate = referenceDate }, null, cancellation);
                            if (parseResult.Status == SeriesParseStatus.OperationLimit) break;
                            if (parseResult.Value is null) continue;
                            if (candidate.Acceptance is not null) matched.Add(candidate.Name);
                            break;
                        }
                    scopes = scopes.Where(r => matched.Contains(r.Name)).ToArray();
                }
                if (!sharedOnly && selectedScope is null && !multiple && plan.Pipeline.EpisodeAcceptance is { } options && plan.Pipeline.SeriesName is { } single)
                    scopes = [new(single, plan.Pipeline.SeriesOptions!, options)];
                int totalEpisodeRows = 0;
                foreach (var rule in scopes)
                {
                    string name = rule.Name; var scopedEpisodes = new List<EpisodeHistoryRecord>(); string? begin = rule.Begin;
                    string mode = rule.Options.IdentifiedBy == SeriesIdentification.Sequence ? "sequence" : "ep";
                    long? storedBegin = null;
                    string? sourceBegin = null;
                    phase = "legacy-series-schema";
                    RequireShared(Schema("series", "id", "name", "name_lower", "identified_by", "begin_episode_id") &&
                        Schema("series_episodes", "id", "series_id", "identifier", "season", "number", "identified_by") &&
                        Schema("episode_releases", "id", "episode_id", "quality", "proper_count", "downloaded") && Schema("series_seasons", "id", "series_id"));
                    phase = "legacy-series-parent-links";
                    using (var c = Command("SELECT 1 FROM series_episodes e LEFT JOIN series s ON s.id=e.series_id WHERE s.id IS NULL LIMIT 1")) using (var r = c.ExecuteReader()) RequireShared(!r.Read());
                    using (var c = Command("SELECT 1 FROM episode_releases r LEFT JOIN series_episodes e ON e.id=r.episode_id LEFT JOIN series s ON s.id=e.series_id WHERE e.id IS NULL OR s.id IS NULL LIMIT 1")) using (var r = c.ExecuteReader()) RequireShared(!r.Read());
                    phase = "legacy-series-identity";
                    // The configured name resolves against the canonical name and the legacy
                    // alternate names. An ambiguous name has no series: none is selected silently.
                    var identity = identities?.Rows.GetValueOrDefault(name);
                    if (identities?.Ambiguous.Contains(name) == true) issues.Add("legacy-series-identity-ambiguous");
                    long? seriesId = identity?.SeriesId;
                    if (identity is not null)
                    {
                        var identification = identity.StoredIdentification;
                        // Legacy auto/empty values are unresolved, not a conflicting type.
                        // The episode scan below still requires every stored row to be a
                        // valid ep record before its history can support acceptance.
                        if (mode == "sequence" ? identity.Identification != mode :
                            identity.Identification == "sequence" || rule.RequiresStoredEpisodeType && identification is not (null or "" or "auto" or "ep"))
                            issues.Add("legacy-series-identification-unsupported");
                        if (identity.BeginEpisodeId is { } beginEpisode) storedBegin = beginEpisode;
                    }
                    if (storedBegin is { } beginId && (begin is null || mode == "sequence"))
                    {
                        if (!multiple) issues.Add("legacy-series-begin-policy-unsupported");
                        else
                        {
                            using var b = Command("SELECT identifier,season,number,identified_by,series_id FROM series_episodes WHERE id=@begin LIMIT 2");
                            b.Parameters.AddWithValue("@begin", beginId); using var br = b.ExecuteReader(); Require(br.Read());
                            phase = "legacy-series-begin";
                            sourceBegin = CanonicalIdentifier(mode, Text(br, 0, 32), Integer(br, 1), Integer(br, 2));
                            Require(Text(br, 3, 16) == mode && Integer(br, 4) == seriesId && !br.Read());
                            if (mode == "sequence") Require(SequenceIdentifier.IsCanonical(sourceBegin, begin: true));
                            begin ??= sourceBegin;
                        }
                    }
                    // A name the library established it does not hold has an empty history. A
                    // configured alternate name that belongs to a series of the library makes
                    // that unestablished.
                    bool unlisted = mode != "sequence" && seriesId is null && identities is { Listed: true } && !identities.Ambiguous.Contains(name) &&
                        !(rule.Options.AlternateNames ?? []).Any(other => identities.Rows.ContainsKey(other) || identities.Ambiguous.Contains(other));
                    if (seriesId is null && !unlisted) issues.Add(rule.RequiresStoredEpisodeType
                        ? "legacy-auto-series-identification-unverified" : "legacy-series-identity-unverified");
                    if (seriesId is { } key)
                    {
                        phase = "legacy-season-history";
                        using (var c = Command("SELECT COUNT(*) FROM series_seasons WHERE series_id=@id"))
                        {
                            c.Parameters.AddWithValue("@id", key);
                            if (Convert.ToInt64(c.ExecuteScalar()) != 0)
                            {
                                Require(mode != "sequence");
                                // Season.completed and get_latest_season_pack_release consult downloaded
                                // flags only. An empty/non-downloaded historical season cannot exclude eps.
                                RequireShared(Schema("season_releases", "season_id", "downloaded"));
                                using var packs = Command("SELECT r.downloaded FROM series_seasons s JOIN season_releases r ON r.season_id=s.id WHERE s.series_id=@id LIMIT 4097");
                                packs.Parameters.AddWithValue("@id", key); using var sr = packs.ExecuteReader(); int count = 0;
                                while (sr.Read()) { RequireShared(++count <= Limit); if (Flag(sr, 0)) issues.Add("legacy-downloaded-season-pack-history-unsupported"); }
                            }
                        }

                        var order = mode == "sequence" ? "r.id,e.id" : "e.id,r.id";
                        using var c2 = Command("SELECT e.identifier,e.season,e.number,e.identified_by,r.id,r.quality,r.proper_count,r.downloaded,e.id FROM series_episodes e LEFT JOIN episode_releases r ON r.episode_id=e.id WHERE e.series_id=@id ORDER BY " + order + " LIMIT 4097"); c2.Parameters.AddWithValue("@id", key);
                        using var r = c2.ExecuteReader();
                        int readRows = 0; var episodeIds = new Dictionary<string, long>(); var releaseIds = new HashSet<long>();
                        while (r.Read())
                        {
                            phase = "legacy-episode-history";
                            RequireShared(++readRows <= Limit && ++totalEpisodeRows <= Limit);
                            cancellation.ThrowIfCancellationRequested(); Require(Text(r, 3, 16) == mode && !r.IsDBNull(1) && !r.IsDBNull(2));
                            var rawIdentifier = Text(r, 0, 32); var identifier = CanonicalIdentifier(mode, rawIdentifier, Integer(r, 1), Integer(r, 2));
                            // set_series_begin preserves padding in its identifier string. Such a
                            // placeholder has comparison fields but cannot be merged with downloaded releases.
                            if (mode == "ep" && rawIdentifier != identifier) { Require(r.IsDBNull(4)); continue; }
                            var episodeId = Integer(r, 8);
                            if (episodeIds.TryGetValue(identifier, out var prior)) Require(prior == episodeId); else episodeIds.Add(identifier, episodeId);
                            if (r.IsDBNull(4)) continue; // An episode with no releases contributes no downloaded evidence.
                            Require(releaseIds.Add(Integer(r, 4)));
                            phase = "legacy-release-quality";
                            Budget(); var quality = StoredQuality(Text(r, 5, 128));
                            Require(quality is not null); long proper = Integer(r, 6); Require(proper is >= 0 and <= 100);
                            var record = new EpisodeHistoryRecord("R" + (episodes.Count + 1), identifier, quality!, (int)proper, Flag(r, 7));
                            episodes.Add(record); scopedEpisodes.Add(record);
                        }
                    }
                    if (mode == "sequence" && scopedEpisodes.Count == 0 && (sourceBegin is null || sourceBegin != begin))
                        issues.Add("legacy-sequence-begin-unverified");
                    var history = new EpisodeAcceptanceSnapshot(name, issues.Count == 0, begin is null, true, scopedEpisodes, begin, mode)
                    { Unlisted = unlisted };
                    if (multiple) histories.Add(history); else acceptance = history;
                }
            }
            catch (Exception e) when (e is InvalidCastException or SqliteException or InvalidDataException or FormatException or InvalidOperationException or OverflowException or ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                cancellation.ThrowIfCancellationRequested(); issues.Add(phase + "-missing-incompatible-or-over-limit");
                beyondSeries |= e is SqliteException;
            }
            return new(new("legacy-snapshot", issues.Count == 0, seen, failures, episodeAcceptance: acceptance, seriesHistories: histories), issues.Distinct().ToArray(), seen.Count, failures.Count, episodes.Count,
                SharedComplete: !beyondSeries);
        }
    }
}
