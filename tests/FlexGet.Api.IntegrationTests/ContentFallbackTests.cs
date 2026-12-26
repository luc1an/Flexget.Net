using System.Net.Http.Json;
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
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The next release after a content rejection, through confirmed executions with fake torrent
    /// files and a fake Transmission daemon. The expectations are what pinned FlexGet 3.22.6 sent,
    /// fetched and remembered for the same scenarios (Fixtures/content-fallback-cases.json,
    /// verified by release-identity-reference.py).
    /// </summary>
    public sealed partial class ContentFallbackTests
    {
        private const string Show = "Show.S01E01.720p.HDTV.x264-";
        private const string A = Show + "AAA";
        private const string B = Show + "BBB";

        /// <param name="address">What names the address, when it is not the title.</param>
        private static string Url(string title, string kind, string? address = null) => kind == "magnet"
            ? "magnet:?xt=urn:btih:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(title)))
            : $"https://fixture.invalid/{(string.IsNullOrEmpty(address) ? title : address)}-{kind}.torrent";

        private sealed record Item(string Title, string Kind, string? Address = null, string? Description = null);

        private sealed class Feed : IConfiguredRssFetcher
        {
            private Item[] items = [];
            // Every address ever served: a plan keeps the feed it was made from. One address is
            // one file, named by the first entry that has it.
            public readonly Dictionary<string, (string Title, string Kind)> Served = [];
            public Item[] Items
            {
                get => items;
                set
                {
                    items = value;
                    foreach (var e in value) Served.TryAdd(Url(e.Title, e.Kind, e.Address), (e.Title, e.Kind));
                }
            }
            public (string Title, string Kind)[] Entries
            {
                set => Items = [.. value.Select(e => new Item(e.Title, e.Kind))];
            }
            /// <summary>A feed served as written, instead of the items.</summary>
            public string? Xml;
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) =>
                Encoding.UTF8.GetBytes(Xml ?? "<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(Items.Select(e =>
                    $"<item><title>{e.Title}</title><link>{Url(e.Title, e.Kind, e.Address)}</link>" +
                    (e.Description is null ? "" : $"<description>{e.Description}</description>") + "</item>")) + "</channel></rss>");
        }

        /// <summary>A torrent holds one file, named by the release and the kind of the scenario.</summary>
        private sealed class Acquirer(Feed feed) : ITorrentAcquirer
        {
            public readonly List<string> Fetched = [];
            public readonly Dictionary<string, string> Titles = [];
            public Action<string>? Before;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                var (title, kind) = feed.Served[url];
                Before?.Invoke(title);
                cancellation.ThrowIfCancellationRequested();
                ITorrentPayload payload;
                if (kind == "magnet") payload = TorrentMetainfo.Magnet(url);
                else
                {
                    Fetched.Add(title);
                    if (kind == "missing") throw new ExecutionProblem("torrent-download-failed", 502);
                    if (kind == "timeout") throw new OperationCanceledException();
                    payload = TorrentMetainfo.Parse(kind == "broken" ? Encoding.UTF8.GetBytes("not a torrent")
                        : TransmissionTests.Metainfo(title + "." + kind));
                }
                Titles[payload.Hash] = title;
                return payload;
            }
        }

        private sealed class Daemon : ITransmissionClient
        {
            public string Mode = "ok";
            public readonly List<string> Added = [];
            public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation) => Task.FromResult(new TransmissionSession(16, true));
            public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation) => Task.FromResult<TorrentSubmission?>(null);
            public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
            {
                Added.Add(payload.Hash);
                if (Mode == "add-refused") throw new ExecutionProblem("transmission-rejected", 502, definitelyNotSubmitted: true);
                return Task.FromResult(new TorrentSubmission(7, payload.Hash, false));
            }
        }

        private sealed class Harness : IAsyncDisposable
        {
            public readonly ApiFixture Fixture = new();
            public readonly Feed Feed = new();
            public readonly Daemon Daemon = new();
            public Acquirer Acquirer;
            public WebApplicationFactory<Program> Factory = null!;
            public HttpClient Client = null!;
            private string[] series = ["Show"];
            private string? filter;
            private bool bare, seen;
            private string? media;

            private Harness() => Acquirer = new(Feed);

            /// <param name="bare">The series are bare names the library does not hold.</param>
            public static async Task<Harness> Start(string[]? series = null, string? filter = "{require: ['*.mkv', '*.avi']}",
                bool bare = false, bool seen = false, string? media = null)
            {
                var h = new Harness { series = series ?? ["Show"], filter = filter, bare = bare, seen = seen, media = media };
                File.Delete(h.Fixture.DatabasePath);
                var names = (bare ? [] : h.series).Append("Another Series").Select((name, i) =>
                    $"INSERT INTO series VALUES({i + 1},'{name}','{name.ToLowerInvariant()}','ep',NULL);");
                using (var db = new SqliteConnection($"Data Source={h.Fixture.DatabasePath};Pooling=False"))
                {
                    db.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = """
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
                        """ + string.Concat(names);
                    command.ExecuteNonQuery();
                }
                h.Write(changed: false);
                await h.Boot();
                using var scope = h.Factory.Services.CreateScope();
                Assert.Equal(LegacyImportOutcome.Completed, new LegacySeriesImporter(h.Factory.Services.GetRequiredService<NativeStateStore>())
                    .Import(await h.Owner(), h.Fixture.DatabasePath).Outcome);
                return h;
            }

            public void Write(bool changed)
            {
                var names = changed ? series.Append("Another Series") : series;
                File.WriteAllText(Fixture.YamlPath,
                    "templates: {base: {" + (seen ? "" : "seen: false, ") + "retry_failed: false, series: [" +
                    string.Join(", ", names.Select(name => bare ? name : $"{{{name}: {{identified_by: ep}}}}")) + "]" +
                    (filter is null ? "" : ", content_filter: " + filter) + "}}\n" +
                    "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
            }

            private async Task Boot()
            {
                Factory = Fixture.CreateFactory().WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                    if (media is not null) builder.UseSetting("FLEXGET_SERIES_MOUNTS",
                        JsonSerializer.Serialize(new Dictionary<string, string> { ["/volume2/series/"] = media }));
                    builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                    builder.UseSetting("FLEXGET_TRANSMISSION_SERIES_DIR", "/volume1/video/Series");
                    builder.UseSetting("FLEXGET_TRANSMISSION_MOVIES_DIR", "/volume1/video/Movies");
                    builder.UseSetting("FLEXGET_TRANSMISSION_OTHER_DIR", "/volume1/video/Other");
                    builder.ConfigureTestServices(s =>
                    {
                        s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(Feed);
                        s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(Acquirer);
                        s.RemoveAll<ITransmissionClient>(); s.AddSingleton<ITransmissionClient>(Daemon);
                    });
                });
                Client = await SeriesEndpointTests.Login(Factory);
                await RssSimulationTests.Token(Client);
            }

            public async Task Restart()
            {
                Client.Dispose();
                Factory.Dispose();
                await Boot();
            }

            public async Task<string> Owner()
            {
                using var scope = Factory.Services.CreateScope();
                return (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin"))!.Id;
            }

            public ExecutionHistoryStore History => (ExecutionHistoryStore)Factory.Services.GetRequiredService<IExecutionHistoryStore>();

            public async Task<JsonElement> Post(string path, object body)
            {
                using var response = await Client.PostAsJsonAsync(path, body);
                var text = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode, text);
                return JsonDocument.Parse(text).RootElement.Clone();
            }

            public Task<JsonElement> Plan(params (string, string)[] entries)
            {
                Feed.Entries = entries;
                return Post("/api/execution/plan", new { task = "fixture_task" });
            }

            public Task<JsonElement> Confirm(JsonElement plan) =>
                Post("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });

            public async Task<JsonElement> Run(params (string, string)[] entries) => await Confirm(await Plan(entries));

            public string[] Sent(int after = 0) => Daemon.Added.Skip(after).Select(hash => Acquirer.Titles[hash]).ToArray();

            public string[] Rows(string query)
            {
                using var db = new SqliteConnection($"Data Source={Path.Combine(Fixture.DirectoryPath, "executions.sqlite")};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = query;
                using var row = command.ExecuteReader();
                var rows = new List<string>();
                while (row.Read()) rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
                return [.. rows];
            }

            public ValueTask DisposeAsync()
            {
                Client.Dispose();
                Factory.Dispose();
                Fixture.Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private static (string?, string?)[] Statuses(JsonElement record) => record.GetProperty("entries").EnumerateArray()
            .Select(entry => (entry.GetProperty("status").GetString(), entry.GetProperty("reason").GetString())).ToArray();

        private static JsonElement[] Cases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "content-fallback-cases.json")));
            return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        public static TheoryData<string> CaseNames() => new(Cases().Select(item => item.GetProperty("name").GetString()!).ToArray());

        private static string[] Strings(JsonElement value) => value.EnumerateArray().Select(v => v.GetString()!).ToArray();

        [Theory, MemberData(nameof(CaseNames))]
        public async Task TheSameReleasesAreFetchedSentAndRememberedAsPinnedFlexGet(string name)
        {
            var item = Cases().Single(c => c.GetProperty("name").GetString() == name);
            var series = item.TryGetProperty("series", out var names) ? Strings(names) : ["Show"];
            var rules = item.GetProperty("filter");
            var filter = "{require: [" + string.Join(", ", Strings(rules.GetProperty("require")).Select(m => $"'{m}'")) + "]" +
                (rules.TryGetProperty("strict", out var strict) && strict.GetBoolean() ? ", strict: true" : "") + "}";
            await using var h = await Harness.Start(series, filter);
            // Where this application is known to differ, per run, and why.
            var expected = item.TryGetProperty("dotnet", out var different) ? different.GetProperty("runs") : item.GetProperty("python");
            var steps = item.GetProperty("runs").EnumerateArray().ToArray();
            var evidence = (IExecutionEvidence)h.History;

            for (var run = 0; run < steps.Length; run++)
            {
                var entries = steps[run].GetProperty("entries").EnumerateArray().Select(e => (e[0].GetString()!, e[1].GetString()!)).ToArray();
                h.Write(steps[run].TryGetProperty("changed", out var changed) && changed.GetBoolean());
                h.Daemon.Mode = steps[run].TryGetProperty("output", out var output) ? output.GetString()! : "ok";
                var (added, fetched) = (h.Daemon.Added.Count, h.Acquirer.Fetched.Count);

                await h.Run(entries);

                var want = expected[run];
                // An add the daemon refused is an attempt here and nothing sent there.
                Assert.Equal(Strings(want.GetProperty("sent")), h.Daemon.Mode == "ok" ? h.Sent(added) : []);
                Assert.Equal(Strings(want.GetProperty("fetched")), h.Acquirer.Fetched.Skip(fetched));
                var rows = h.Rows("SELECT release FROM content_rejections").ToHashSet();
                var kinds = steps.SelectMany(s => s.GetProperty("entries").EnumerateArray()).Select(e => (Title: e[0].GetString()!, Kind: e[1].GetString()!)).Distinct();
                var remembered = kinds.Where(e => rows.Contains(LedgerEvidence.ReleaseKey(evidence, e.Title, Url(e.Title, e.Kind)))).Select(e => e.Title);
                Assert.Equal(Strings(want.GetProperty("remembered")).Distinct().Order(), remembered.Distinct().Order());
            }
        }

        [Fact]
        public async Task ARejectionIsRememberedAcrossARestartAndNeverCountsAsADownload()
        {
            await using var h = await Harness.Start();
            var first = await h.Run((A, "exe"));
            Assert.Equal(("filtered-out", "RequiredFilesMissing"), Assert.Single(Statuses(first)));
            await h.Restart();

            var again = await h.Run((A, "exe"));

            Assert.Equal(("filtered-out", "content-rejection-remembered"), Assert.Single(Statuses(again)));
            Assert.Equal([A], h.Acquirer.Fetched);
            Assert.Empty(h.Daemon.Added);
            // No intent, no reservation: the episode is as free as before.
            Assert.Empty(h.Rows("SELECT * FROM submission_intents"));
            Assert.Empty(h.Rows("SELECT * FROM submission_reservations"));
            Assert.Equal("submitted", Statuses(await h.Run((B, "mkv"))).Single().Item1);
        }

        [Fact]
        public async Task ADryRunAndASimulationRememberNothingAndAgreeWithTheExecution()
        {
            await using var h = await Harness.Start();
            var plan = await h.Plan((A, "exe"), (B, "mkv"));
            Assert.Equal(["eligible", "filtered-out"], Statuses(plan).Select(s => s.Item1));
            Assert.Empty(h.Rows("SELECT * FROM content_rejections"));
            Assert.Empty(h.Acquirer.Fetched);

            var record = await h.Confirm(plan);
            Assert.Equal(["filtered-out", "submitted"], Statuses(record).Select(s => s.Item1));
            Assert.Equal("accepted", record.GetProperty("entries")[1].GetProperty("decision").GetString());

            // What the next simulation says is what the next execution does.
            var simulation = await h.Post("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            Assert.Equal(["rejected", "rejected"], simulation.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("decision").GetString()));
            Assert.Equal("content-rejection-remembered", simulation.GetProperty("entries")[0].GetProperty("reason").GetString());
        }

        [Fact]
        public async Task APlanMadeBeforeARejectionSetsTheReleaseAsideToo()
        {
            await using var h = await Harness.Start();
            var stale = await h.Plan((A, "exe"), (B, "mkv"));
            await h.Run((A, "exe"));

            var record = await h.Confirm(stale);

            Assert.Equal(["filtered-out", "submitted"], Statuses(record).Select(s => s.Item1));
            Assert.Equal([A, B], h.Acquirer.Fetched);
        }

        [Theory]
        [InlineData("missing")]
        [InlineData("broken")]
        [InlineData("timeout")]
        public async Task ATorrentThatCannotBeReadIsAFailureAndSetsNothingAside(string kind)
        {
            await using var h = await Harness.Start();

            var record = await h.Run((A, kind), (B, "mkv"));

            Assert.Equal(["failed", "filtered-out"], Statuses(record).Select(s => s.Item1));
            Assert.Empty(h.Daemon.Added);
            Assert.Empty(h.Rows("SELECT * FROM content_rejections"));
        }

        [Fact]
        public async Task ACancellationDuringTheFallbackStopsIt()
        {
            await using var h = await Harness.Start();
            using var cancel = new CancellationTokenSource();
            h.Feed.Entries = [(A, "exe"), (B, "mkv")];
            var coordinator = h.Factory.Services.GetRequiredService<ITaskExecutionCoordinator>();
            var owner = await h.Owner();
            var plan = coordinator.Plan(owner, "fixture_task", null, default);
            h.Acquirer.Before = title => { if (title == B) cancel.Cancel(); };

            var record = await coordinator.Execute(owner, plan.Id, cancel.Token);

            Assert.Equal(["filtered-out", "failed"], record.Entries.Select(e => e.Status));
            Assert.Equal("execution-cancelled", record.Entries[1].Reason);
            Assert.Empty(h.Daemon.Added);
        }

        [Fact]
        public async Task TheFallbackIsBoundedAndNoReleaseIsFetchedTwice()
        {
            await using var h = await Harness.Start();
            var entries = Enumerable.Range(0, 12).Select(i => (Show + "G" + i.ToString("00"), "exe")).ToArray();

            await h.Run(entries);
            // The first pass and five more, as pinned FlexGet reruns.
            Assert.Equal(6, h.Acquirer.Fetched.Count);
            await h.Run(entries);

            Assert.Equal(12, h.Acquirer.Fetched.Count);
            Assert.Equal(12, h.Acquirer.Fetched.Distinct().Count());
            Assert.Empty(h.Daemon.Added);
        }

        [Fact]
        public async Task OnlyTheSubmittedReleaseIsNotifiedAndDiscoveryKeepsFeedOrder()
        {
            await using var h = await Harness.Start();
            File.AppendAllText(h.Fixture.YamlPath, "\n");
            File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true}}",
                "transmission: true, notify: {task: {via: [{email: {to: 'someone@example.com', smtp_host: '127.0.0.1', smtp_port: 1}}]}}}}"));

            var record = await h.Run((A, "exe"), (B, "mkv"));

            var owner = await h.Owner();
            var notified = h.History.Attempts(owner, record.GetProperty("id").GetString()!);
            Assert.NotEmpty(notified);
            Assert.All(notified, attempt => Assert.DoesNotContain("E1", attempt.EntryId));
            // The releases were observed once, in feed order, whatever was fetched later.
            Assert.Equal(["E1", "E2"], h.Rows("SELECT entry_id FROM release_observations ORDER BY sequence"));
        }
    }
}
