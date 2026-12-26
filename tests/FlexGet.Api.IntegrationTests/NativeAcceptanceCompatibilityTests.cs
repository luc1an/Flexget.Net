using System.Text;
using System.Text.Json;
using FlexGet.Api.Import;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.ConfigurationPreview;
using FlexGet.Core.Execution;
using FlexGet.DecisionPreview;
using FlexGet.Persistence;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// Episode acceptance over the same history in two forms: read from a legacy database by
    /// the runtime reader, and imported into a temporary native store. The expected decisions
    /// come from the pinned Python methods.
    /// <para>
    /// Native projections exist only for explicitly invoked comparisons, never for
    /// production decisions.
    /// </para>
    /// </summary>
    public sealed partial class NativeAcceptanceCompatibilityTests
    {
        private const string Owner = "owner-1";
        private static readonly DateTimeOffset Clock = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

        private sealed record Release(string Quality, int Proper, bool Downloaded, string Identifier = "S01E01");

        public static TheoryData<string> Histories()
        {
            var result = new TheoryData<string>();
            foreach (var name in Pinned().Select(c => c.GetProperty("history").GetString()!).Distinct()) result.Add(name);
            return result;
        }

        private static JsonElement[] Pinned()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "episode-history-cases.json")));
            return document.RootElement.EnumerateArray().Select(c => c.Clone()).ToArray();
        }

        private static Release[] HistoryOf(string history) => Pinned().First(c => c.GetProperty("history").GetString() == history)
            .GetProperty("snapshot").GetProperty("releases").EnumerateArray().Select(r => new Release(
                r.GetProperty("quality").GetString()!, r.GetProperty("proper").GetInt32(), r.GetProperty("downloaded").GetBoolean(),
                r.GetProperty("identifier").GetString()!)).ToArray();

        /// <summary>
        /// Every pinned case of one history, evaluated over the legacy reader's snapshot, when
        /// given, and over the persisted native projection: outcome and reason.
        /// </summary>
        /// <param name="onlyIf">False skips the pinned comparison and compares the two forms only.</param>
        private static void DecidesAsPython(string history, string name, EpisodeAcceptanceSnapshot? legacy,
            EpisodeAcceptanceSnapshot native, bool onlyIf = true)
        {
            var compared = 0;
            foreach (var c in Pinned().Where(c => c.GetProperty("history").GetString() == history))
            {
                var candidates = c.GetProperty("entries").EnumerateArray().Select(e => Candidate(e.GetProperty("id").GetString()!,
                    name, name + e.GetProperty("title").GetString()!["Show".Length..], e.GetProperty("quality").GetString()!,
                    e.GetProperty("proper").GetInt32())).ToArray();
                var options = new EpisodeAcceptanceOptions(c.GetProperty("upgrade").GetBoolean(), c.GetProperty("propers").GetBoolean());
                var expected = c.GetProperty("expected").GetProperty("items").EnumerateArray()
                    .Select(i => (i.GetProperty("id").GetString()!, i.GetProperty("decision").GetString()!, i.GetProperty("reason").GetString()!)).ToArray();
                if (!onlyIf)
                {
                    var reference = EpisodeAcceptanceEvaluator.Evaluate(candidates, legacy, options);
                    expected = reference.Items.Select(i => (i.Id, i.Decision.ToString(), i.Reason.ToString())).ToArray();
                }

                foreach (var (form, snapshot) in new[] { ("legacy", legacy), ("native", native) })
                {
                    if (snapshot is null) continue;
                    var result = EpisodeAcceptanceEvaluator.Evaluate(candidates, snapshot, options);
                    Assert.Equal((form, c.GetProperty("id").GetString(), StateStatus.Completed),
                        (form, c.GetProperty("id").GetString(), result.Status));
                    Assert.Equal(expected, result.Items.Select(i => (i.Id, i.Decision.ToString(), i.Reason.ToString())));
                }
                compared++;
            }
            Assert.Equal(44, compared);
        }

        [Theory, MemberData(nameof(Histories))]
        public void LegacyAndImportedHistoryDecideAsPython(string history)
        {
            using var fixture = new Fixture(("Show", HistoryOf(history)));
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            var legacy = fixture.Legacy("Show");

            Assert.True(legacy.Complete);
            DecidesAsPython(history, "Show", legacy, fixture.Native("Show"));
        }

        /// <summary>
        /// The shape of the real library: an original and its proper downloaded, in many series.
        /// Before the correction one such pair stopped the evaluation of the whole task.
        /// </summary>
        [Fact]
        public void TwentyThreeSeriesWithADownloadedProperAreDecidedAgain()
        {
            var names = Enumerable.Range(1, 23).Select(i => "Show" + (char)('a' + i - 1)).ToArray();
            using var fixture = new Fixture(names.Select(name => (name, new Release[]
            {
                new("720p", 0, true), new("720p", 1, true)
            })).ToArray());
            var report = fixture.Import();
            Assert.Equal((LegacyImportOutcome.Completed, 23), (report.Outcome, report.Completed));

            var legacy = fixture.LegacyAll(names);
            var native = names.Select(fixture.Native).ToArray();
            foreach (var histories in new[] { legacy.SeriesHistories.ToArray(), native })
            {
                Assert.Equal(23, histories.Length);
                var state = new SyntheticState("history", true, seriesHistories: histories);
                // Nothing already held is wanted again; a newer proper and the next episode are.
                Assert.All(Preview(names, state, " S01E01 720p"), e => Assert.Equal(PreviewDecision.Rejected, e));
                Assert.All(Preview(names, state, " S01E01 720p REPACK"), e => Assert.Equal(PreviewDecision.Rejected, e));
                Assert.All(Preview(names, state, " S01E01 720p PROPER REPACK"), e => Assert.Equal(PreviewDecision.Accepted, e));
                Assert.All(Preview(names, state, " S01E02 720p"), e => Assert.Equal(PreviewDecision.Accepted, e));
            }
        }

        /// <summary>The history facts shown beside a simulation follow the same rules.</summary>
        [Fact]
        public void TheSimulationEvidenceDescribesRepeatedDownloads()
        {
            using var fixture = new Fixture(("Show", [new("720p", 0, true), new("720p", 1, true)]));
            var history = fixture.Legacy("Show");
            var candidate = Candidate("E1", "Show", "Show S01E01 720p PROPER REPACK", "720p", 2);
            var rule = fixture.Plan("Show").Pipeline.SeriesRules.Single();

            var evidence = SqliteEvidence.Inspect(candidate.Parsed, rule, history, true, default);

            Assert.Equal(("complete", "equivalent-or-better", "proper-replacement", 2),
                (evidence.Status, evidence.DownloadedQuality, evidence.Upgrade, evidence.DownloadedCount));
        }

        [Fact]
        public void AnUnrecognizedQualityAndMissingHistoryStayUndecided()
        {
            using var fixture = new Fixture(("Show", [new("nonsense", 0, true)]));

            var report = fixture.Import();
            var legacy = fixture.Legacy("Show");

            // Python reads such a quality as unknown. Neither .NET form decides on it.
            Assert.False(legacy.Complete);
            Assert.Equal(1, report.Incomplete);
            var candidate = Candidate("E1", "Show", "Show S01E01 720p", "720p", 0);
            Assert.Equal(StateStatus.MissingState, EpisodeAcceptanceEvaluator.Evaluate([candidate], legacy, new()).Status);
            Assert.Equal(NativeHistoryState.Incomplete, fixture.Store.ResolveSeries(Owner, "Show")!.HistoryState);
            Assert.Equal(NativeOrderingStatus.HistoryNotComplete, fixture.Ordered("Show").Status);
        }

        private static EpisodeDecisionCandidate Candidate(string id, string series, string title, string quality, int proper)
        {
            var parsed = OfflineSeriesParser.Parse(title, series, new(ReferenceDate: DateOnly.FromDateTime(Clock.UtcDateTime))).Value!;
            Assert.Equal(proper, parsed.ProperCount);
            return new(id, parsed, LegacyHistory.StoredQuality(quality)!, proper);
        }

        private static string Yaml(IEnumerable<string> names) => "tasks: {fixture: {seen: false, retry_failed: false, series: [" +
            string.Join(", ", names.Select(name => "{" + name + ": {identified_by: ep}}")) + "]}}";

        /// <summary>The decisions of the whole preview pipeline, one candidate per series.</summary>
        private static PreviewDecision[] Preview(string[] names, SyntheticState state, string suffix)
        {
            var entries = names.Select((name, i) => new CapturedEntry(name + suffix, "https://fixture.invalid/E" + i)).ToArray();
            var report = DecisionPreviewEngine.Preview(Yaml(names), new("T1", new(entries), state, Clock,
                "seen-first", preferBestSeriesRelease: true));
            Assert.Equal(PreviewStatus.Completed, report.Status);
            return report.Entries.Select(e => e.Decision).ToArray();
        }

        private sealed class Fixture : IDisposable
        {
            private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-native-acceptance-" + Guid.NewGuid().ToString("N"));
            private string LegacyPath => Path.Combine(folder, "legacy.sqlite");
            private string StatePath => Path.Combine(folder, "state.sqlite");
            public NativeStateStore Store { get; private set; }

            public Fixture(params (string Name, Release[] Releases)[] library) : this(false, library) { }

            /// <param name="interleaved">Release ids alternate between the series.</param>
            public Fixture(bool interleaved, params (string Name, Release[] Releases)[] library)
            {
                Directory.CreateDirectory(folder);
                var sql = new StringBuilder("""
                    CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR, identified_by VARCHAR, begin_episode_id INTEGER);
                    CREATE TABLE series_alternate_names(id INTEGER PRIMARY KEY, alt_name VARCHAR, alt_name_normalized VARCHAR, series_id INTEGER);
                    CREATE TABLE series_tasks(id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                    CREATE TABLE series_episodes(id INTEGER PRIMARY KEY, identifier VARCHAR, season INTEGER, number INTEGER, identified_by VARCHAR, series_id INTEGER);
                    CREATE TABLE episode_releases(id INTEGER PRIMARY KEY, episode_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    CREATE TABLE series_seasons(id INTEGER PRIMARY KEY, identifier VARCHAR, identified_by VARCHAR, season INTEGER, series_id INTEGER);
                    CREATE TABLE season_releases(id INTEGER PRIMARY KEY, season_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    """);
                int episode = 0, release = 0;
                var rows = new List<(int Position, int Series, string Sql)>();
                for (var series = 1; series <= library.Length; series++)
                {
                    var (name, releases) = library[series - 1];
                    sql.Append($"INSERT INTO series VALUES({series},'{name}','{name.ToLowerInvariant()}','ep',NULL);");
                    var episodes = new Dictionary<string, int>();
                    // Release ids follow the order of the list, which is the order of the history.
                    foreach (var (item, position) in releases.Select((item, position) => (item, position)))
                    {
                        if (!episodes.TryGetValue(item.Identifier, out var id))
                        {
                            episodes[item.Identifier] = id = ++episode;
                            sql.Append($"INSERT INTO series_episodes VALUES({id},'{item.Identifier}',{int.Parse(item.Identifier.AsSpan(1, 2))},{int.Parse(item.Identifier.AsSpan(4, 2))},'ep',{series});");
                        }
                        rows.Add((position, series, $"{id},'{item.Quality}',{item.Proper},{(item.Downloaded ? 1 : 0)},'t',NULL);"));
                    }
                }
                foreach (var row in interleaved ? rows.OrderBy(row => row.Position).ThenBy(row => row.Series).ToList() : rows)
                    sql.Append($"INSERT INTO episode_releases VALUES({++release},{row.Sql}");
                Execute(sql.ToString());
                Store = Open();
            }

            private NativeStateStore Open() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_STATE_DB"] = StatePath,
                ["FLEXGET_AUTH_DB"] = Path.Combine(folder, "auth.sqlite")
            }).Build(), TimeProvider.System);

            public void Reopen() => Store = Open();

            /// <summary>One more release row of the first episode.</summary>
            public void Add(long id, Release release) => Execute(
                $"INSERT INTO episode_releases VALUES({id},1,'{release.Quality}',{release.Proper},{(release.Downloaded ? 1 : 0)},'t',NULL)");

            public SqliteConnection OpenState()
            {
                var db = new SqliteConnection($"Data Source={StatePath};Pooling=False");
                db.Open();
                return db;
            }

            public void State(string sql)
            {
                using var db = OpenState();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            /// <summary>Every column of every row of one native table.</summary>
            public string[] Table(string table)
            {
                using var db = OpenState();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT * FROM " + table;
                using var row = command.ExecuteReader();
                var rows = new List<string>();
                while (row.Read())
                    rows.Add(table + "|" + string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
                return [.. rows.Order(StringComparer.Ordinal)];
            }

            public long SchemaVersion()
            {
                using var db = OpenState();
                return NativeStateMigrator.ReadVersion(db);
            }

            public bool HasTable(string table)
            {
                using var db = OpenState();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='" + table + "'";
                return (long)command.ExecuteScalar()! == 1;
            }

            public NativeOrderedHistory Ordered(string name) => Store.OrderedHistory(Owner, Store.ResolveSeries(Owner, name)!.Id);

            public void Execute(string sql)
            {
                using var db = new SqliteConnection($"Data Source={LegacyPath};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            public LegacyImportReport Import(CancellationToken cancellation = default, Action<LegacyImportStage, long?>? observe = null) =>
                new LegacySeriesImporter(Store).Import(Owner, LegacyPath, cancellation, observe: observe);

            public EpisodeAcceptanceSnapshot Legacy(string name) => Assert.Single(LegacyAll(name).SeriesHistories);

            public VerifiedLegacyAcceptance Verified(string name = "Show", string owner = Owner)
            {
                var feed = "<rss version=\"2.0\"><channel><item><title>" + name +
                    " S01E01 720p</title><link>https://fixture.invalid/E1</link></item></channel></rss>";
                var entries = OfflineRssParser.Parse(Encoding.UTF8.GetBytes(feed), new()).Entries;
                using var db = ReadOnlyDatabase.Open(LegacyPath);
                using var transaction = db.BeginTransaction(deferred: true);
                return VerifiedLegacyAcceptance.Read(owner, name, db, transaction, Plan(name), entries,
                    "fixture", "T1", DateOnly.FromDateTime(Clock.UtcDateTime));
            }

            public AcceptanceParityResult Compare(EpisodeDecisionCandidate[]? candidates = null, string name = "Show",
                string owner = Owner, string? seriesId = null, int maxRecords = 1024, int maxDifferences = 32,
                CancellationToken cancellation = default) => EpisodeAcceptanceParity.Compare(Store, owner,
                    seriesId ?? Store.ResolveSeries(Owner, name)!.Id, Verified(name), candidates ??
                    [Candidate("E1", name, name + " S01E01 720p PROPER", "720p", 1)], new(),
                    maxRecords, maxDifferences, cancellation);

            /// <summary>A <c>begin</c> in the task configuration of the plan.</summary>
            public string? ConfiguredBegin { get; set; }

            /// <summary>The plan, with the request options of the application.</summary>
            public PreviewPlan Plan(params string[] names)
            {
                var yaml = ConfiguredBegin is null ? Yaml(names)
                    : Yaml(names).Replace("identified_by: ep", "identified_by: ep, begin: " + ConfiguredBegin);
                var configuration = TaskPreviewReader.Select(yaml, "T1", default).Expansion.Configuration!;
                var request = new DecisionPreviewRequest("T1", new(feed: "<rss/>"u8.ToArray()), null, Clock,
                    "seen-first", preferBestSeriesRelease: true);
                return ConfigurationAdapter.Build(configuration, request, default);
            }

            /// <summary>The runtime reader, as the application calls it.</summary>
            public SyntheticState LegacyAll(params string[] names)
            {
                var feed = "<rss version=\"2.0\"><channel>" + string.Concat(names.Select((name, i) =>
                    $"<item><title>{name} S01E01 720p</title><link>https://fixture.invalid/E{i}</link></item>")) + "</channel></rss>";
                var entries = OfflineRssParser.Parse(Encoding.UTF8.GetBytes(feed), new()).Entries;
                var plan = Plan(names);
                using var db = ReadOnlyDatabase.Open(LegacyPath);
                using var transaction = db.BeginTransaction(deferred: true);
                var identities = LegacySeriesIdentities.Read(db, transaction, names);
                var read = LegacyHistory.Read(db, transaction, plan, entries, "fixture", "T1", null,
                    DateOnly.FromDateTime(Clock.UtcDateTime), default, identities);
                return read.State;
            }

            /// <summary>The persisted ordered projection of the store, in the form the evaluator takes.</summary>
            public EpisodeAcceptanceSnapshot Native(string name) => Assert.IsType<EpisodeAcceptanceSnapshot>(Ordered(name).Snapshot(name));

            public void Dispose()
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
            }
        }
    }
}
