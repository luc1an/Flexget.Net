using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// Native release events and the unified order, through real executions over disposable
    /// legacy, native and ledger databases and a fake Transmission daemon. The expected
    /// orders are what pinned FlexGet 3.22.6 stored for the same scenarios
    /// (Fixtures/native-order-cases.json, verified by release-identity-reference.py).
    /// </summary>
    public sealed partial class NativeReleaseEventTests
    {
        private const string A = "Show.S01E01.720p.HDTV.x264-AAA";
        private const string B = "Show.S01E01.720p.HDTV.x264-BBB";
        private const string Second = "Show.S01E02.720p.HDTV.x264-AAA";
        private const string Endpoint = "http://127.0.0.1:9091/transmission/rpc";

        private static string Sha(string title) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(title)));
        private static string Magnet(string title) => "magnet:?xt=urn:btih:" + Encoding.UTF8.GetBytes(title).Sum(b => b).ToString("x40");

        private sealed class Feed : IConfiguredRssFetcher
        {
            public string[] Titles = [];
            /// <summary>Further elements of an item, by title (S1C: movie identifiers).</summary>
            public Dictionary<string, string> Extra = [];
            /// <summary>Answers as an unreachable tracker does: a 5xx, said with the address.</summary>
            public bool Fail;
            /// <summary>The address of an item; a magnet unless a test needs a torrent file.</summary>
            public Func<string, string> Link = Magnet;
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Fail
                ? throw new FlexGet.Api.Simulation.SimulationProblem(502, "configured-rss-request-failed") :
                Encoding.UTF8.GetBytes("<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(Titles.Select(title =>
                    $"<item><title>{title}</title><link>{Link(title)}</link>{Extra.GetValueOrDefault(title)}</item>")) + "</channel></rss>");
        }

        private sealed class Clock : TimeProvider
        {
            public TimeSpan Offset;
            public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public int Calls;
            /// <summary>A test's own payload for an address; null leaves it to the fixture.</summary>
            public Func<string, ITorrentPayload?>? Payload;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                if (Payload?.Invoke(url) is { } payload) return payload;
                // A torrent file whose name is the path (S1B manual additions): its classification is verified.
                const string File = "https://fixture.invalid/manual/";
                return url.StartsWith(File, StringComparison.Ordinal)
                    ? TorrentMetainfo.Parse(TransmissionTests.Metainfo(url[File.Length..].Replace(".torrent", ".mkv", StringComparison.Ordinal)))
                    : TorrentMetainfo.Magnet(url);
            }
        }

        /// <summary>A Transmission daemon whose answer to an add is chosen by the test.</summary>
        private sealed class Daemon : ITransmissionClient
        {
            public string Mode = "ok";
            public readonly HashSet<string> Torrents = [];
            public readonly List<string> Calls = [];
            /// <summary>Where each torrent was added to.</summary>
            public readonly List<string?> Directories = [];
            /// <summary>A test's chance to hold the daemon at one of its calls.</summary>
            public Action<string>? At;
            public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation)
            {
                Calls.Add("verify");
                At?.Invoke("verify");
                if (Mode == "unreachable") throw new ExecutionProblem("transmission-unavailable", 503);
                return Task.FromResult(new TransmissionSession(16, true));
            }
            public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation)
            { Calls.Add("find:" + hash); At?.Invoke("find"); return Task.FromResult(Torrents.Contains(hash) ? new TorrentSubmission(7, hash, false) : null); }
            public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
            {
                Calls.Add("add:" + payload.Hash);
                Directories.Add(settings.Directory);
                At?.Invoke("add");
                if (Mode == "add-refused") throw new ExecutionProblem("transmission-rejected", 502, definitelyNotSubmitted: true);
                Torrents.Add(payload.Hash);
                At?.Invoke("added");
                if (Mode == "response-lost") throw new ExecutionProblem("transmission-unavailable", 503);
                return Task.FromResult(new TorrentSubmission(7, payload.Hash, Mode == "duplicate", Mode != "post-add-error"));
            }
        }

        /// <summary>Records nothing: the executions without any native event observation.</summary>
        private sealed class Silent(NativeStateStore state, IExecutionHistoryStore history, ILogger<ReleaseEvents> logger)
            : ReleaseEvents(state, history, logger)
        {
            internal override void Discovered(string owner, string executionId, ExecutionCapture capture) { }
            internal override void Project(string owner) { }
        }

        private sealed class Harness : IAsyncDisposable
        {
            public readonly ApiFixture Fixture;
            public Harness() : this(new ApiFixture()) { }
            public Harness(ApiFixture fixture) => Fixture = fixture;
            public readonly Feed Feed = new();
            public readonly Daemon Daemon = new();
            public readonly Acquirer Acquirer = new();
            public WebApplicationFactory<Program> Factory = null!;
            public HttpClient Client = null!;
            public string Owner = "";
            private bool observe = true;
            /// <summary>
            /// Pairing as it decides before an installation has an identity: what provisioning uses, and
            /// what a build before S4B.2 did. The stores the host starts with are verified all the same.
            /// </summary>
            public bool Unestablished;
            /// <summary>Extra server settings, applied at every start.</summary>
            public Dictionary<string, string> Settings = [];
            /// <summary>The application's clock when a test moves it.</summary>
            public Clock? Clock;
            /// <summary>Further service replacements, applied at every start after the fakes above.</summary>
            public Action<IServiceCollection>? Services;

            /// <param name="releases">Rows of the legacy library: title, downloaded; all of Show S01E01.</param>
            public static async Task<Harness> Start(string[]? series = null, string plugins = "", string yaml = "",
                (string Title, bool Downloaded)[]? releases = null, bool observe = true, bool import = true,
                Dictionary<string, string>? settings = null, Clock? clock = null, Action<IServiceCollection>? services = null,
                string? tasks = null)
            {
                var h = new Harness { observe = observe, Settings = settings ?? [], Clock = clock, Services = services };
                series ??= ["Show"];
                File.Delete(h.Fixture.DatabasePath);
                var rows = new StringBuilder();
                for (var i = 0; i < series.Length; i++)
                    rows.Append($"INSERT INTO series VALUES({i + 1},'{series[i]}','{series[i].ToLowerInvariant()}','ep',NULL);");
                if (releases is not null)
                {
                    rows.Append("INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1);");
                    for (var i = 0; i < releases.Length; i++)
                        rows.Append($"INSERT INTO episode_releases VALUES({i + 1},1,'720p hdtv h264',0,{(releases[i].Downloaded ? 1 : 0)},'{releases[i].Title}','2020');");
                }
                h.Sql(h.Fixture.DatabasePath, """
                    CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR, identified_by VARCHAR, begin_episode_id INTEGER);
                    CREATE TABLE series_alternate_names(id INTEGER PRIMARY KEY, alt_name VARCHAR, alt_name_normalized VARCHAR, series_id INTEGER);
                    CREATE TABLE series_tasks(id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                    CREATE TABLE series_episodes(id INTEGER PRIMARY KEY, identifier VARCHAR, season INTEGER, number INTEGER, identified_by VARCHAR, series_id INTEGER);
                    CREATE TABLE episode_releases(id INTEGER PRIMARY KEY, episode_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    CREATE TABLE series_seasons(id INTEGER PRIMARY KEY, identifier VARCHAR, identified_by VARCHAR, season INTEGER, series_id INTEGER);
                    CREATE TABLE season_releases(id INTEGER PRIMARY KEY, season_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    CREATE TABLE seen_entry(id INTEGER PRIMARY KEY, feed TEXT, added TEXT, local INTEGER);
                    CREATE TABLE seen_field(id INTEGER PRIMARY KEY, seen_entry_id INTEGER, field TEXT, value TEXT);
                    CREATE TABLE failed(id INTEGER PRIMARY KEY, title TEXT, url TEXT, count INTEGER, retry_time TEXT);
                    """ + rows);
                var rules = yaml.Length > 0 ? yaml : "[" + string.Join(", ", series.Select(name => $"{{{name}: {{identified_by: ep}}}}")) + "]";
                File.WriteAllText(h.Fixture.YamlPath,
                    $"templates: {{base: {{seen: false, retry_failed: false, series: {rules}{plugins}}}}}\n" +
                    (tasks ?? "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}"));
                await h.Boot();
                if (import) h.Import();
                return h;
            }

            public async Task Boot()
            {
                Fixture.Provision(Settings.Select(s => (s.Key, s.Value)).ToArray());
                Factory = Fixture.CreateFactory().WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                    builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", Endpoint);
                    builder.UseSetting("FLEXGET_TRANSMISSION_SERIES_DIR", "/volume1/video/Series");
                    builder.UseSetting("FLEXGET_TRANSMISSION_MOVIES_DIR", "/volume1/video/Movies");
                    builder.UseSetting("FLEXGET_TRANSMISSION_OTHER_DIR", "/volume1/video/Other");
                    foreach (var (name, value) in Settings) builder.UseSetting(name, value);
                    builder.ConfigureTestServices(s =>
                    {
                        if (Clock is not null) { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(Clock); }
                        s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(Feed);
                        s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(Acquirer);
                        s.RemoveAll<ITransmissionClient>(); s.AddSingleton<ITransmissionClient>(Daemon);
                        if (!observe) { s.RemoveAll<ReleaseEvents>(); s.AddSingleton<ReleaseEvents, Silent>(); }
                        if (Unestablished)
                        {
                            s.RemoveAll<FlexGet.Api.Authority.StorePairing>();
                            s.AddSingleton(provider => new FlexGet.Api.Authority.StorePairing(
                                provider.GetRequiredService<IExecutionHistoryStore>(), provider.GetRequiredService<NativeStateStore>(),
                                provider.GetRequiredService<TimeProvider>(),
                                provider.GetRequiredService<ILogger<FlexGet.Api.Authority.StorePairing>>()));
                        }
                        Services?.Invoke(s);
                    });
                });
                Client = await SeriesEndpointTests.Login(Factory);
                await RssSimulationTests.Token(Client);
                using var scope = Factory.Services.CreateScope();
                Owner = (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin"))!.Id;
            }

            public async Task Restart()
            {
                Client.Dispose();
                Factory.Dispose();
                await Boot();
            }

            public void Sql(string path, string sql)
            {
                using var db = new SqliteConnection($"Data Source={path};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            public string[] Rows(string path, string query)
            {
                using var db = new SqliteConnection($"Data Source={path};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = query;
                using var row = command.ExecuteReader();
                var rows = new List<string>();
                while (row.Read()) rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
                return [.. rows];
            }

            public string State => Path.Combine(Fixture.DirectoryPath, "state.sqlite");
            public string Ledger => Path.Combine(Fixture.DirectoryPath, "executions.sqlite");
            public NativeStateStore Store => Factory.Services.GetRequiredService<NativeStateStore>();
            public ExecutionHistoryStore History => (ExecutionHistoryStore)Factory.Services.GetRequiredService<IExecutionHistoryStore>();
            public IReleaseLedger Outbox => History;
            public ReleaseEvents Events => Factory.Services.GetRequiredService<ReleaseEvents>();

            public void Import() => Assert.Equal(LegacyImportOutcome.Completed,
                new LegacySeriesImporter(Store).Import(Owner, Fixture.DatabasePath).Outcome);

            private async Task<JsonElement> Post(string path, object body)
            {
                using var response = await Client.PostAsJsonAsync(path, body);
                var text = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode, text);
                return JsonDocument.Parse(text).RootElement.Clone();
            }

            /// <summary>One confirmed execution of the task over these feed titles.</summary>
            public async Task<JsonElement> Run(string[] titles, string mode = "ok")
            {
                Feed.Titles = titles;
                Daemon.Mode = mode;
                var plan = await Post("/api/execution/plan", new { task = "fixture_task" });
                return await Post("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            }

            public Task<JsonElement> Reconcile(JsonElement record) =>
                Post("/api/execution/history/" + record.GetProperty("id").GetString() + "/reconcile", new { });

            public UnifiedHistory Unified(string name = "Show", string? owner = null) => UnifiedReleaseHistory.Read(Store, Outbox,
                owner ?? Owner, Store.ResolveSeries(owner ?? Owner, name)!.Id);

            /// <summary>The order as digest and held, which is what the scenarios compare.</summary>
            public (string?, bool)[] Order(string name = "Show")
            {
                var history = Unified(name);
                Assert.Empty(history.Refusals);
                return history.Releases.Select(release => (release.TitleDigest, release.Held)).ToArray();
            }

            public string[] Refusals(string name = "Show") => Unified(name).Refusals.Select(refusal => refusal.Code).Distinct().ToArray();

            public string[] Stored() => Rows(State, "SELECT kind,episode,title_digest,ledger_sequence FROM native_release_event ORDER BY sequence");

            public async ValueTask DisposeAsync()
            {
                Client.Dispose();
                Factory.Dispose();
                await Task.CompletedTask;
                Fixture.Dispose();
            }
        }

        private static (string?, bool)[] Expected(params (string Title, bool Held)[] releases) =>
            releases.Select(release => ((string?)Sha(release.Title), release.Held)).ToArray();

        // ---------- Differential against pinned FlexGet ----------

        private static JsonElement[] Cases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "native-order-cases.json")));
            return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        // A case that needs two downloaded qualities as its starting history is not reachable by
        // running it here; its own test imports that history.
        public static TheoryData<string> CaseNames() => new(Cases().Where(item => !item.TryGetProperty("historyRuns", out _))
            .Select(item => item.GetProperty("name").GetString()!).ToArray());

        [Theory, MemberData(nameof(CaseNames))]
        public async Task TheUnifiedOrderIsTheOrderPinnedFlexGetStored(string name)
        {
            var item = Cases().Single(c => c.GetProperty("name").GetString() == name);
            var series = item.TryGetProperty("series", out var names) ? names.EnumerateArray().Select(s => s.GetString()!).ToArray() : ["Show"];
            var plugins = item.TryGetProperty("quality", out var quality) ? ", quality: " + quality.GetString() : "";
            await using var h = await Harness.Start(series, plugins);

            foreach (var step in item.GetProperty("runs").EnumerateArray())
                await h.Run(step.GetProperty("titles").EnumerateArray().Select(t => t.GetString()!).ToArray(), step.GetProperty("output").GetString()!);

            foreach (var one in series)
            {
                var expected = item.GetProperty("python").EnumerateArray().Where(row => row[0].GetString() == one)
                    .Select(row => (row[1].GetString()!, (string?)Sha(row[2].GetString()!), row[3].GetInt32(), row[4].GetInt32() == 1)).ToArray();
                var history = h.Unified(one);
                Assert.Empty(history.Refusals);
                Assert.Equal(expected, history.Releases.Select(r => (r.Episode, r.TitleDigest, r.ProperCount, r.Held)));
            }
        }

        /// <summary>The first run is Python's and imported; the rest happen here.</summary>
        [Fact]
        public async Task AnImportedReleaseKeepsItsPositionWhenSeenAgain()
        {
            await using var h = await Harness.Start(releases: [(A, false)]);
            var imported = h.Rows(h.State, "SELECT * FROM native_release_occurrence");
            var digest = h.Store.SourceEvidence(h.Owner, h.Store.ResolveSeries(h.Owner, "Show")!.Id).Digest;

            await h.Run([B], "add-refused");
            await h.Run([A]);

            var history = h.Unified();
            Assert.Empty(history.Refusals);
            Assert.Equal(Expected((A, true), (B, false)), history.Releases.Select(r => (r.TitleDigest, r.Held)));
            Assert.Equal((true, 1L, "added"), (history.Releases[0].Imported, history.Releases[0].Position, history.Releases[0].HeldBy));
            Assert.False(history.Releases[1].Imported);
            Assert.Equal(["discovered", "not-submitted", "rediscovered", "handed-off"], h.Stored().Select(row => row.Split('|')[0]));
            // The imported evidence is what it was: events are not part of it.
            Assert.Equal(imported, h.Rows(h.State, "SELECT * FROM native_release_occurrence"));
            Assert.Equal(digest, h.Store.SourceEvidence(h.Owner, h.Store.ResolveSeries(h.Owner, "Show")!.Id).Digest);
            Assert.Equal(NativeOrderingStatus.Ordered, h.Store.OrderedHistory(h.Owner, h.Store.ResolveSeries(h.Owner, "Show")!.Id).Status);
        }

        [Fact]
        public async Task APositionSurvivesRestartReplayAndRediscovery()
        {
            await using var h = await Harness.Start();
            await h.Run([A, Second]);
            await h.Run([B]);
            var order = h.Unified().Releases.ToArray();

            await h.Restart();
            Assert.Equal(0, h.Events.Replay(h.Owner));
            await h.Run([Second, B, A]);

            Assert.Equal(order, h.Unified().Releases);
            Assert.Equal(order.Select(r => r.Position).Order(), order.Select(r => r.Position));
        }

        /// <summary>A schedule sees the same feed for ever; only two sightings are kept.</summary>
        [Fact]
        public async Task RepeatedRunsStopAddingRows()
        {
            await using var h = await Harness.Start();
            for (var i = 0; i < 4; i++) await h.Run([A, B]);

            Assert.Equal(4, h.Rows(h.Ledger, "SELECT * FROM release_observations").Length);
            Assert.Equal(4, h.Rows(h.Ledger, "SELECT * FROM release_observation_batches").Length);
            Assert.Equal(["discovered", "discovered", "handed-off", "rediscovered", "rediscovered"],
                h.Stored().Select(row => row.Split('|')[0]).Order());
            Assert.Equal(Expected((A, true), (B, false)), h.Order());
        }

        [Fact]
        public async Task ConcurrentDiscoveriesGetDistinctPositionsAndRepeatsAddNothing()
        {
            await using var h = await Harness.Start();
            var releases = Enumerable.Range(1, 40).Select(i => new ReleaseObservation("E1",
                new("Show", Episode: "S01E01", Quality: "720p hdtv h264", ProperCount: 0, TitleDigest: Sha("t" + i % 20)), null, null)).ToArray();

            Parallel.For(0, releases.Length, i =>
            {
                h.Outbox.RecordDiscoveries(h.Owner, "run-" + i, [releases[i]]);
                h.Events.Project(h.Owner);
            });
            h.Events.Replay(h.Owner);

            var history = h.Unified();
            Assert.Empty(history.Refusals);
            Assert.Equal(20, history.Releases.Count);
            Assert.Equal(20, history.Releases.Select(r => r.Position).Distinct().Count());
            Assert.Equal(40, h.Stored().Length);
        }

        // ---------- What cannot be ordered ----------

        [Fact]
        public async Task AnUnsupportedDiscoveryPathIsNotClaimed()
        {
            // The plugin is supported by the preview, but its order against the series filter is not established.
            await using var h = await Harness.Start(plugins: ", imdb_lookup: false");

            await h.Run([A]);

            Assert.Contains("unsupported-discovery-path", h.Refusals());
            Assert.Empty(h.Unified().Releases);
        }

        [Fact]
        public async Task ATaskBlockedBeforeMatchingIsRecordedAgainstItsConfiguredSeries()
        {
            await using var h = await Harness.Start(["Show", "Other"], yaml: "[{Show: {identified_by: ep}}]", plugins: ", unknown_plugin: true");

            await h.Run([A]);

            Assert.Equal(["unsupported-discovery-path"], h.Refusals());
            Assert.Empty(h.Refusals("Other"));
        }

        [Theory]
        [InlineData("title_digest=NULL", "release-identity-incomplete")]
        [InlineData("episode=NULL", "release-identity-incomplete")]
        [InlineData("quality=NULL", "release-identity-incomplete")]
        [InlineData("proper_count=NULL", "release-identity-incomplete")]
        public async Task AHandOffWithoutAFullIdentityIsNotHistory(string damage, string refusal)
        {
            await using var h = await Harness.Start(observe: false);
            await h.Run([A]);
            h.Sql(h.Ledger, "DROP TRIGGER submission_intent_transitions; UPDATE submission_intents SET " + damage);

            Real(h).Replay(h.Owner);

            Assert.Contains(refusal, h.Refusals());
        }

        private static ReleaseEvents Real(Harness h) => new(h.Store, h.History, h.Factory.Services.GetRequiredService<ILogger<ReleaseEvents>>());

        [Fact]
        public async Task AMissingTitleInTheImportedHistoryMakesTheEpisodeUndecidable()
        {
            await using var h = await Harness.Start(releases: [(A, false)], import: false);
            h.Sql(h.Fixture.DatabasePath, "UPDATE episode_releases SET title=NULL");
            h.Import();

            await h.Run([A]);

            Assert.Equal([new UnifiedRefusal("imported-title-unknown", "S01E01")],
                h.Unified().Refusals.Where(r => r.Code == "imported-title-unknown"));
        }

        [Fact]
        public async Task ASeriesNameThatResolvesTwiceIsAmbiguous()
        {
            await using var h = await Harness.Start(["Show", "Other"]);
            var fact = new NativeReleaseFact("observed", "x", "E1", 1, "Show", "Other", "S01E01", "720p hdtv h264", 0, Sha(A));

            h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, fact);

            Assert.Equal(["series-identity-ambiguous"], h.Refusals("Show"));
            Assert.Equal(["series-identity-ambiguous"], h.Refusals("Other"));
        }

        [Fact]
        public async Task EventsRecordedBeforeASeriesWasImportedAreNotOrderedAgainstIt()
        {
            await using var h = await Harness.Start(releases: [(B, false)], import: false);
            await h.Run([A]);

            h.Import();

            Assert.Equal(["native-and-imported-order-unknown"], h.Refusals());
        }

        [Fact]
        public async Task AReleaseAddedByPythonAfterADiscoveryLeavesTheOrderUnknownUnlessItIsTheSame()
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            await h.Run([A], "add-refused");
            h.Sql(h.Fixture.DatabasePath, $"INSERT INTO episode_releases VALUES(2,1,'720p hdtv h264',0,0,'{A}','2021')");
            h.Import();
            // Python stored the same release: it takes its imported position.
            Assert.Equal(Expected((B, false), (A, false)), h.Order());
            Assert.All(h.Unified().Releases, release => Assert.True(release.Imported));

            // Imported before the next discovery, so that one is known to come after it.
            h.Sql(h.Fixture.DatabasePath, "INSERT INTO episode_releases VALUES(3,1,'720p hdtv h264',0,0,'another','2022')");
            h.Import();
            await h.Run(["Show.S01E01.720p.HDTV.x264-CCC"], "add-refused");
            h.Import();
            Assert.Equal(Expected((B, false), (A, false), ("another", false), ("Show.S01E01.720p.HDTV.x264-CCC", false)), h.Order());
            // One that Python adds afterwards may have been stored before or after it.
            h.Sql(h.Fixture.DatabasePath, "INSERT INTO episode_releases VALUES(4,1,'720p hdtv h264',0,0,'later','2023')");
            h.Import();
            Assert.Equal([new UnifiedRefusal("native-and-imported-order-unknown", "S01E01")], h.Unified().Refusals);
        }

        [Fact]
        public async Task OwnersDoNotShareEventsOrSeries()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            Assert.Equal(LegacyImportOutcome.Completed, new LegacySeriesImporter(h.Store).Import("owner-2", h.Fixture.DatabasePath).Outcome);

            h.Outbox.RecordDiscoveries("owner-2", "other-run", [new("E1",
                new("Show", Episode: "S01E01", Quality: "720p hdtv h264", ProperCount: 0, TitleDigest: Sha(B)), null,
                h.Store.LatestCompletedImportRun("owner-2"))]);
            h.Events.Replay("owner-2");

            Assert.Equal(Expected((A, true)), h.Order());
            Assert.Equal([Sha(B)], h.Unified(owner: "owner-2").Releases.Select(r => r.TitleDigest));
            var mine = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            Assert.Equal(["series-unknown"], UnifiedReleaseHistory.Read(h.Store, h.Outbox, "owner-2", mine).Refusals.Select(r => r.Code));
            Assert.All(h.Store.ReleaseEvents("owner-2"), item => Assert.NotEqual(mine, item.SeriesId));
        }

        // ---------- Hand-off outcomes ----------

        [Theory]
        [InlineData("ok", "added")]
        [InlineData("duplicate", "duplicate")]
        [InlineData("present", "present-before-add")]
        [InlineData("post-add-error", "added")]
        public async Task AConfirmedHandOffIsHeldWithItsProvenance(string mode, string provenance)
        {
            await using var h = await Harness.Start();
            if (mode == "present") h.Daemon.Torrents.Add(TorrentMetainfo.Magnet(Magnet(A)).Hash);

            await h.Run([A], mode);

            var release = Assert.Single(h.Unified().Releases);
            Assert.Equal(provenance, release.HeldBy);
        }

        [Fact]
        public async Task ADefiniteNonSubmissionIsNotHeld()
        {
            await using var h = await Harness.Start();

            await h.Run([A], "add-refused");

            Assert.Equal(Expected((A, false)), h.Order());
            Assert.Equal(["discovered", "not-submitted"], h.Stored().Select(row => row.Split('|')[0]));
        }

        [Fact]
        public async Task AnUncertainSubmissionIsUndecidedUntilReconciled()
        {
            await using var h = await Harness.Start();
            var record = await h.Run([A], "response-lost");

            Assert.Equal(["submission-uncertain"], h.Refusals());
            Assert.Empty(h.Unified().Releases);
            Assert.Single(h.Rows(h.Ledger, "SELECT * FROM submission_reservations WHERE execution_id<>'' GROUP BY execution_id"));
            var adds = h.Daemon.Calls.Count(c => c.StartsWith("add:"));
            await h.Restart();
            Assert.Equal(["submission-uncertain"], h.Refusals());

            await h.Reconcile(record);

            Assert.Equal(Expected((A, true)), h.Order());
            Assert.Equal("reconciled", h.Unified().Releases[0].HeldBy);
            Assert.Equal(["discovered", "uncertain", "reconciled"], h.Stored().Select(row => row.Split('|')[0]));
            Assert.Equal(adds, h.Daemon.Calls.Count(c => c.StartsWith("add:")));
            await h.Reconcile(record);
            Assert.Equal(3, h.Stored().Length);
        }

        [Fact]
        public async Task AManualAddIsNeverAttributed()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            using var inspected = await h.Client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = Magnet(B) + "&dn=Show.S01E01.720p" });
            var plan = await inspected.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(inspected.IsSuccessStatusCode, plan.ToString());
            using var confirmed = await h.Client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());

            Assert.Equal(["manual-submission-unattributed"], h.Refusals());
            var manual = h.Store.ReleaseEvents(h.Owner).Single(item => item.Refusal == "manual-submission-unattributed");
            Assert.Equal(((string?)null, (string?)null, (string?)null), (manual.SeriesId, manual.Episode, manual.TitleDigest));
        }

        [Theory]
        [InlineData("DELETE FROM submission_intents", "submission-without-intent")]
        [InlineData("DELETE FROM release_observations; DELETE FROM release_observation_batches", "execution-without-discovery-record")]
        public async Task LedgerGapsAreReported(string damage, string refusal)
        {
            await using var h = await Harness.Start(observe: false);
            await h.Run([A]);
            h.Sql(h.Ledger, damage);

            Assert.Contains(refusal, h.Refusals());
        }

        /// <summary>A submission made before observation existed has no position.</summary>
        [Fact]
        public async Task AnEarlierHandOffWithoutADiscoveryIsNotGivenAPosition()
        {
            await using var h = await Harness.Start(observe: false);
            await h.Run([A]);
            // The ledger as an upgrade finds it: the execution predates observation.
            h.Sql(h.Ledger, "DROP TABLE release_observation_schema; DROP TABLE release_observations; DROP TABLE release_observation_batches;" +
                "DROP TABLE release_observation_predating");
            await h.Restart();

            Real(h).Replay(h.Owner);

            Assert.Equal(["handoff-without-discovery"], h.Refusals());
            Assert.Single(h.Rows(h.Ledger, "SELECT * FROM release_observation_predating"));
            Assert.Empty(h.Rows(h.Ledger, "SELECT * FROM release_observations"));
        }

        [Theory]
        [InlineData("UPDATE executions SET body=replace(body,'\"submitted\"','\"failed\"')", "intent-receipt-conflict")]
        public async Task AReceiptThatContradictsItsIntentIsReported(string damage, string refusal)
        {
            await using var h = await Harness.Start();
            await h.Run([A]);

            h.Sql(h.Ledger, damage);

            Assert.Contains(refusal, h.Refusals());
        }

        [Fact]
        public async Task AProjectionThatSaysSomethingElseThanTheLedgerIsReportedAndKept()
        {
            await using var h = await Harness.Start(observe: false);
            await h.Run([A]);
            var intent = Assert.Single(h.History.SubmissionIntents(h.Owner));
            var other = ReleaseEvents.Outcome(intent)! with { Episode = "S01E09" };
            h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, other);
            var stored = h.Stored();

            Real(h).Replay(h.Owner);

            Assert.Equal(stored, h.Stored().Where(row => row.StartsWith("handed-off")));
            Assert.Contains("intent-event-conflict", h.Refusals());
        }

        [Fact]
        public async Task EventsAreNeverUpdatedOrDeleted()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);

            Assert.Throws<SqliteException>(() => h.Sql(h.State, "UPDATE native_release_event SET kind='uncertain'"));
            Assert.Throws<SqliteException>(() => h.Sql(h.State, "DELETE FROM native_release_event"));
            // The events hold digests, never a title.
            Assert.All(h.Rows(h.State, "SELECT * FROM native_release_event"), row => Assert.DoesNotContain("x264", row));
        }

        // ---------- Crash and replay ----------

        [Theory]
        [InlineData("reserved", "not-submitted")]
        [InlineData("submitting", "uncertain")]
        public async Task ACrashBeforeAnOutcomeLeavesAnOpenIntentThatRecoveryNamesAndNothingIsResent(string boundary, string state)
        {
            await using var h = await Harness.Start(observe: false);
            var record = new ExecutionRecord("exec-" + new string('1', 32), "fixture_task", "src", "execute", "running",
                DateTimeOffset.UtcNow, null, [new("E1", "title", "accepted", boundary == "reserved" ? "acquiring" : "eligible", "r", "ab")]);
            h.History.Save(h.Owner, record);
            var intent = new SubmissionIntent(h.Owner, "task", new("Show", Episode: "S01E01", Quality: "720p hdtv h264", ProperCount: 0, TitleDigest: Sha(A)));
            Assert.True(h.History.Reserve(["identity"], record.Id, "E1", "ab", "endpoint", intent));
            if (boundary == "submitting")
            {
                record.Entries[0] = record.Entries[0] with { Status = "submitting" };
                Assert.True(h.History.BeginRemoteSubmission(h.Owner, record, "E1", ["identity"]));
            }
            Assert.Contains("intent-open", h.Refusals());

            await h.Restart();
            Real(h).Replay(h.Owner);

            Assert.Equal(state, Assert.Single(h.History.SubmissionIntents(h.Owner)).State);
            Assert.Equal(state == "uncertain", h.Refusals().Contains("submission-uncertain"));
            Assert.Equal([state], h.Stored().Select(row => row.Split('|')[0]));
            Assert.Empty(h.Daemon.Calls);
        }

        [Theory]
        [InlineData("BeforeEvent", "handed-off")]
        [InlineData("BeforeCommit", "handed-off")]
        [InlineData("AfterCommit", "handed-off")]
        [InlineData("BeforeCommit", "observed")]
        [InlineData("AfterCommit", "observed")]
        public async Task AProjectionThatStopsAnywhereIsCompletedByReplay(string stage, string kind)
        {
            await using var h = await Harness.Start();
            h.Events.Observe = (at, what) => { if (at.ToString() == stage && what == kind) throw new IOException("stopped"); };

            var record = await h.Run([A, Second]);

            // The execution is unaffected, and the ledger holds the outcome.
            Assert.Equal("completed", record.GetProperty("status").GetString());
            Assert.Equal(2, h.Daemon.Calls.Count(c => c.StartsWith("add:")));
            var stopped = h.Stored().Length;
            var checkpoint = h.Store.ObservationCheckpoint(h.Owner, h.Outbox.ReleaseLedgerId);
            if (stage != "AfterCommit" || kind == "observed") Assert.NotEmpty(h.Unified().Refusals);

            await h.Restart();
            h.Events.Replay(h.Owner);
            h.Events.Replay(h.Owner);

            Assert.True(h.Stored().Length >= stopped && checkpoint <= h.Store.ObservationCheckpoint(h.Owner, h.Outbox.ReleaseLedgerId));
            Assert.Equal(4, h.Stored().Length);
            Assert.Equal(Expected((A, true), (Second, true)), h.Order());
            Assert.Equal(2, h.History.SubmissionIntents(h.Owner).Count);
            Assert.Equal(2, h.Daemon.Calls.Count(c => c.StartsWith("add:")));
        }

        [Fact]
        public async Task ACancelledReplayKeepsWhatItCommittedAndContinuesLater()
        {
            await using var h = await Harness.Start(observe: false);
            await h.Run([A, Second]);
            var events = Real(h);
            events.Replay(h.Owner, default);
            h.Outbox.RecordDiscoveries(h.Owner, "more", Enumerable.Range(1, 5).Select(i => new ReleaseObservation("E" + i,
                new("Show", Episode: "S02E0" + i, Quality: "720p hdtv h264", ProperCount: 0, TitleDigest: Sha("m" + i)), null,
                h.Store.LatestCompletedImportRun(h.Owner))).ToArray());
            var before = h.Stored().Length;
            using var cancellation = new CancellationTokenSource();
            var seen = 0;
            events.Observe = (at, _) => { if (at == ProjectionStage.AfterCommit && ++seen == 2) cancellation.Cancel(); };

            Assert.Throws<OperationCanceledException>(() => events.Replay(h.Owner, cancellation.Token));

            Assert.Equal(before + 2, h.Stored().Length);
            events.Observe = null;
            Assert.Equal(3, events.Replay(h.Owner));
            Assert.Equal(0, events.Replay(h.Owner));
        }

        [Fact]
        public async Task ProjectionAndImportCanRunTogether()
        {
            await using var h = await Harness.Start();
            h.Outbox.RecordDiscoveries(h.Owner, "many", Enumerable.Range(1, 60).Select(i => new ReleaseObservation("E" + i,
                new("Show", Episode: "S01E01", Quality: "720p hdtv h264", ProperCount: 0, TitleDigest: Sha("c" + i)), null,
                h.Store.LatestCompletedImportRun(h.Owner))).ToArray());

            var projection = Task.Run(() => h.Events.Replay(h.Owner));
            for (var i = 0; i < 3; i++) h.Import();
            await projection;

            Assert.Equal(60, h.Unified().Releases.Count);
        }

        // ---------- Migration ----------

        private static void DowngradeToFive(Harness h) => h.Sql(h.State,
            "DROP TABLE native_generation_retirement; DROP TABLE native_archived_row; DROP TABLE native_release_event; DROP TABLE native_event_checkpoint; UPDATE native_schema_meta SET version=5");

        private static readonly string[] VersionFiveTables = ["native_series", "native_episode_history", "native_release_occurrence",
            "native_history_ordering", "native_source_generation", "native_release_title", "native_series_source"];

        private static string[] Snapshot(Harness h) => VersionFiveTables.SelectMany(table => h.Rows(h.State, "SELECT * FROM " + table)).ToArray();

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task AVersionFiveStoreMigratesTransactionallyAndRepeatably(int interruptAt)
        {
            await using var h = await Harness.Start(releases: [(A, true)]);
            var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            var digest = h.Store.SourceEvidence(h.Owner, series).Digest;
            DowngradeToFive(h);
            var before = Snapshot(h);
            Assert.Equal(5, NativeStateSchema.Steps.Single(step => step.Version == 6).Statements.Length);

            using (var db = new SqliteConnection($"Data Source={h.State};Pooling=False"))
            {
                db.Open();
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UnixEpoch, index =>
                {
                    if (index == interruptAt) throw new IOException("interrupted");
                }));
                Assert.Equal(5, NativeStateMigrator.ReadVersion(db));
            }
            Assert.Empty(h.Rows(h.State, "SELECT name FROM sqlite_master WHERE name LIKE 'native_%event%'"));
            await h.Restart();
            _ = h.Store;
            await h.Restart();

            Assert.Equal([NativeStateSchema.CurrentVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)], h.Rows(h.State, "SELECT version FROM native_schema_meta"));
            Assert.Equal(before, Snapshot(h));
            Assert.Empty(h.Rows(h.State, "SELECT * FROM native_release_event"));
            Assert.Equal(digest, h.Store.SourceEvidence(h.Owner, series).Digest);
            Assert.Equal(Expected((A, true)), h.Order());
        }

        // ---------- Runtime isolation ----------

        private static async Task<string[]> Script(Harness h)
        {
            var seen = new List<string>();
            void Add(JsonElement record) => seen.Add(record.GetProperty("status").GetString() + ":" + string.Join(';',
                record.GetProperty("entries").EnumerateArray().Select(e => string.Join(',', e.GetProperty("decision").GetString(),
                    e.GetProperty("status").GetString(), e.GetProperty("reason").GetString()))));
            Add(await h.Run([A, B, Second]));
            Add(await h.Run([A, "Show.S01E01.PROPER.720p.HDTV.x264-AAA"]));
            Add(await h.Run(["Show.S01E03.720p.HDTV.x264-AAA"], "add-refused"));
            var lost = await h.Run(["Show.S01E04.720p.HDTV.x264-AAA"], "response-lost");
            Add(lost);
            Add(await h.Reconcile(lost));
            Add(await h.Run(["Show.S01E03.720p.HDTV.x264-AAA", "Show.S01E04.720p.HDTV.x264-AAA"]));
            seen.AddRange(h.Daemon.Calls);
            seen.Add("acquired:" + h.Acquirer.Calls);
            seen.AddRange(h.Rows(h.Ledger, "SELECT entry_id,hash FROM submission_reservations ORDER BY hash,entry_id"));
            seen.AddRange(h.Rows(h.Ledger, "SELECT kind,episode,state,provenance FROM submission_intents ORDER BY sequence"));
            seen.AddRange(h.Rows(h.State, "SELECT field,value FROM native_seen ORDER BY field,value"));
            return [.. seen];
        }

        [Fact]
        public async Task AManualAddIsTheSameWithAndWithoutObservation()
        {
            async Task<string[]> Add(bool observe)
            {
                await using var h = await Harness.Start(observe: observe);
                using var inspected = await h.Client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = Magnet(A) + "&dn=Show.S01E01.720p" });
                var plan = await inspected.Content.ReadFromJsonAsync<JsonElement>();
                using var confirmed = await h.Client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
                var record = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(observe ? 1 : 0, h.Rows(h.State, "SELECT * FROM native_release_event").Length);
                return [record.GetProperty("status").GetString()!,
                    .. record.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("status").GetString() + "|" + e.GetProperty("reason").GetString()),
                    .. h.Daemon.Calls, .. h.Rows(h.Ledger, "SELECT hash FROM submission_reservations"),
                    .. h.Rows(h.Ledger, "SELECT kind,state,provenance FROM submission_intents")];
            }

            Assert.Equal(await Add(false), await Add(true));
        }

        [Theory]
        [InlineData("none")]
        [InlineData("projection-fails")]
        [InlineData("native-events-unwritable")]
        [InlineData("ledger-observations-unwritable")]
        public async Task ExecutionsAreTheSameWithAndWithoutObservation(string failure)
        {
            await using var without = await Harness.Start(observe: false);
            var expected = await Script(without);
            await using var with = await Harness.Start();
            if (failure == "projection-fails") with.Events.Observe = (_, _) => throw new IOException("projection");
            if (failure == "native-events-unwritable")
                with.Sql(with.State, "CREATE TRIGGER block BEFORE INSERT ON native_release_event BEGIN SELECT RAISE(ABORT,'blocked'); END");
            if (failure == "ledger-observations-unwritable")
                with.Sql(with.Ledger, "CREATE TRIGGER block BEFORE INSERT ON release_observation_batches BEGIN SELECT RAISE(ABORT,'blocked'); END");

            var actual = await Script(with);

            Assert.Equal(expected, actual);
            if (failure == "none") Assert.NotEmpty(with.Stored());
            if (failure == "native-events-unwritable") Assert.Empty(with.Stored());
            if (failure != "none") Assert.NotEmpty(with.Unified().Refusals);
        }
    }
}
