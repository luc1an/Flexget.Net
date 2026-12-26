using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Simulation;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class RssSimulationTests
    {
        private sealed class SnapshotLatch : ILogEventSink, IDisposable
        {
            public readonly ManualResetEventSlim Acquired = new(false), Release = new(false);
            private int remaining = 1;
            public void Emit(LogEvent e)
            {
                if (e.MessageTemplate.Text == "RSS source snapshot acquired (effects disabled)" && Interlocked.Exchange(ref remaining, 0) == 1)
                { Acquired.Set(); if (!Release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Synthetic test latch timed out."); }
            }
            public void Dispose() { Release.Set(); Acquired.Dispose(); Release.Dispose(); }
        }
        private const string Clock = "2026-10-26T12:00:00Z";
        internal const string Configuration = "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}]}}\ntasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'}}";
        internal static void Seed(ApiFixture fixture, string? history = null)
        {
            File.WriteAllText(fixture.YamlPath, Configuration);
            using var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"); db.Open();
            using var c = db.CreateCommand(); c.CommandText = """
                ALTER TABLE series ADD COLUMN identified_by TEXT;
                ALTER TABLE series ADD COLUMN begin_episode_id INTEGER;
                UPDATE series SET name='Show',name_lower='show',identified_by='ep';
                ALTER TABLE series_alternate_names ADD COLUMN alt_name_normalized TEXT;
                UPDATE series_alternate_names SET alt_name_normalized='fixture alias';
                CREATE TABLE series_episodes(id INTEGER PRIMARY KEY,series_id INTEGER,identifier TEXT,season INTEGER,number INTEGER,identified_by TEXT);
                CREATE TABLE episode_releases(id INTEGER PRIMARY KEY,episode_id INTEGER,quality TEXT,proper_count INTEGER,downloaded INTEGER);
                CREATE TABLE series_seasons(id INTEGER PRIMARY KEY,series_id INTEGER);
                CREATE TABLE seen_entry(id INTEGER PRIMARY KEY,feed TEXT,added TEXT,local INTEGER);
                CREATE TABLE seen_field(id INTEGER PRIMARY KEY,seen_entry_id INTEGER,field TEXT,value TEXT);
                CREATE TABLE failed(id INTEGER PRIMARY KEY,title TEXT,url TEXT,count INTEGER,retry_time TEXT);
                """ + (history ?? ""); c.ExecuteNonQuery();
        }
        private static string Feed(params string[] titles) => "<rss version='2.0'><channel><title>PRIVATE_FEED_TITLE</title>" + string.Join("", titles.Select(t => "<item><title>" + t + "</title><link>https://fixture.invalid/PRIVATE_URL_TOKEN</link></item>")) + "</channel></rss>";
        internal static async Task Token(HttpClient client)
        { client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN"); var value = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf"); client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", value.GetProperty("token").GetString()); }
        private static async Task<JsonElement> Run(HttpClient client, string xml, string? task = "fixture_task")
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task, rssXml = xml, simulationTime = Clock });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }
        [Theory]
        [InlineData(null, "Show S01E01 720p", "accepted")]
        [InlineData("S01E01", "Show S01E01 720p", "rejected")]
        [InlineData("S01E01", "Show S01E01 1080p", "accepted")]
        [InlineData("S01E01", "Show S01E01 480p", "rejected")]
        [InlineData("S01E01", "Show S01E01 720p PROPER", "accepted")]
        [InlineData("S01E01", "Show S01E05 720p", "accepted")]
        [InlineData("S01E05", "Show S01E01 720p", "accepted")]
        public async Task ConfiguredTaskCapturedFeedAndRealSqliteAdapterCompose(string? downloaded, string title, string decision)
        {
            using var fixture = new ApiFixture(); Seed(fixture, downloaded is null ? null :
                $"INSERT INTO series_episodes VALUES(1,1,'{downloaded}',1,{(downloaded == "S01E05" ? 5 : 1)},'ep'); INSERT INTO episode_releases VALUES(1,1,'720p',0,1);");
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var result = await Run(client, Feed(title));
            var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
            Assert.Equal(decision, entry.GetProperty("decision").GetString()); Assert.True(entry.GetProperty("sourceVerified").GetBoolean());
            Assert.Contains(entry.GetProperty("trace").EnumerateArray(), e => e.GetString()!.Contains("template-expanded"));
            Assert.Equal("simulation", result.GetProperty("mode").GetString()); Assert.False(result.GetProperty("effectsEnabled").GetBoolean());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }
        [Fact]
        public async Task MultipleEpisodeGroupsRankCandidatesWithoutLearning()
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var result = await Run(client, Feed("Show S01E01 720p", "Show S01E02 720p", "Show S01E01 1080p"));
            Assert.Equal(new[] { "rejected", "accepted", "accepted" }, result.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("decision").GetString()));
            using var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Mode=ReadOnly;Pooling=False"); db.Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT COUNT(*) FROM episode_releases"; Assert.Equal(0L, c.ExecuteScalar());
        }
        [Theory]
        [InlineData(1, 5)]
        [InlineData(5, 1)]
        public async Task OtherDownloadedEpisodeParticipatesWithTrackingEnabled(int prior, int candidate)
        {
            using var fixture = new ApiFixture(); Seed(fixture, $"INSERT INTO series_episodes VALUES(1,1,'S01E{prior:00}',1,{prior},'ep'); INSERT INTO episode_releases VALUES(1,1,'720p',0,1)");
            File.WriteAllText(fixture.YamlPath, Configuration.Replace("upgrade: true", "upgrade: false"));
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var result = await Run(client, Feed($"Show S01E{candidate:00} 720p"));
            // Pinned ep-only/no-begin tracking uses the temporary S01E01 lower bound,
            // not a guessed latest-downloaded progression rule.
            Assert.Equal("accepted", result.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }
        [Fact]
        public async Task RedactedDeterministicResultsAndBoundedOwnerHistoryHaveNoNetworkEffects()
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var xml = Feed("Show S01E01 720p").Replace("https://fixture.invalid/PRIVATE_URL_TOKEN", $"http://127.0.0.1:{port}/PRIVATE_URL_TOKEN");
            var a = await Run(client, xml); var b = await Run(client, xml); Assert.Equal(a.GetRawText(), b.GetRawText()); Assert.False(listener.Pending());
            Assert.DoesNotContain("PRIVATE", a.GetRawText()); Assert.DoesNotContain("https://", a.GetRawText()); Assert.DoesNotContain("Show", a.GetRawText()); Assert.DoesNotContain("fixture_task", a.GetRawText());
            var id = a.GetProperty("simulationId").GetString(); Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/simulation/runs/" + id)).StatusCode);
            var store = factory.Services.GetRequiredService<RssSimulations>();
            Assert.Empty(store.List("other-user")); Assert.Null(store.Find("other-user", id!));
            for (int i = 2; i < 13; i++) await Run(client, Feed($"Show S01E{i:00} 720p"));
            var history = await client.GetFromJsonAsync<JsonElement>("/api/simulation/runs"); Assert.Equal(10, history.GetProperty("items").GetArrayLength());
            Assert.True(history.GetProperty("nonDurable").GetBoolean()); Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/simulation/runs/" + id)).StatusCode);
            var logs = await client.GetStringAsync("/api/management/logs?component=Simulation"); Assert.DoesNotContain("PRIVATE", logs); Assert.Contains("effects disabled", logs);
        }
        [Theory]
        [InlineData("begin")]
        [InlineData("season")]
        [InlineData("missing")]
        [InlineData("unsupported-option")]
        [InlineData("invalid-storage-type")]
        [InlineData("duplicate-episode")]
        [InlineData("missing-file")]
        public async Task MissingOrUnsupportedEvidenceNeverBecomesAcceptance(string kind)
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            if (kind == "unsupported-option") File.WriteAllText(fixture.YamlPath, Configuration.Replace("upgrade: true", "upgrade: true, timeframe: 1 day"));
            using (var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                db.Open(); using var c = db.CreateCommand(); c.CommandText = kind switch
                {
                    "begin" => "UPDATE series SET begin_episode_id=1",
                    "season" => "INSERT INTO series_seasons VALUES(1,1)",
                    "missing" => "DROP TABLE episode_releases",
                    "invalid-storage-type" => "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'720p',0,'invalid')",
                    "duplicate-episode" => "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'),(2,1,'S01E01',1,1,'ep')",
                    _ => "SELECT 1"
                }; c.ExecuteNonQuery();
            }
            if (kind == "missing-file") File.Delete(fixture.DatabasePath);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var result = await Run(client, Feed("Show S01E01 720p"));
            Assert.Equal("undecided", result.GetProperty("entries")[0].GetProperty("decision").GetString()); Assert.Equal("partial", result.GetProperty("status").GetString());
        }
        [Fact]
        public async Task SeenAndFailureRowsAreMappedWithoutInventingTimezone()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "INSERT INTO seen_entry VALUES(1,'fixture_task','2026-01-01 12:00:00',0); INSERT INTO seen_field VALUES(1,1,'title','Show S01E01 720p'); INSERT INTO failed VALUES(1,'Show S01E02 720p','https://fixture.invalid/PRIVATE_URL_TOKEN',5,NULL);");
            File.WriteAllText(fixture.YamlPath, Configuration.Replace("seen: false", "seen: true").Replace("retry_failed: false", "retry_failed: true"));
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var result = await Run(client, Feed("Show S01E01 720p", "Show S01E02 720p"));
            Assert.All(result.GetProperty("entries").EnumerateArray(), e => Assert.Equal("rejected", e.GetProperty("decision").GetString()));
            using (var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            { db.Open(); using var c = db.CreateCommand(); c.CommandText = "UPDATE failed SET count=1,retry_time='2026-10-27 12:00:00'"; c.ExecuteNonQuery(); }
            var unknown = await Run(client, Feed("Show S01E02 720p"));
            Assert.Equal("undecided", unknown.GetProperty("entries")[0].GetProperty("decision").GetString()); Assert.Contains("legacy-retry-timezone-unverified", unknown.GetRawText());
        }
        [Fact]
        public async Task AuthenticationCsrfAndCapturedXmlLimitsAreEnforced()
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var factory = fixture.CreateFactory(); using var anonymous = factory.CreateHttpsClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("Show S01E01") })).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "PRIVATE" })).StatusCode);
            await Token(client);
            foreach (var xml in new[] { "<rss>PRIVATE", "<!DOCTYPE rss SYSTEM 'http://127.0.0.1/PRIVATE'><rss/>" })
            { var r = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, simulationTime = Clock }); Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode); Assert.DoesNotContain("PRIVATE", await r.Content.ReadAsStringAsync()); }
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = new string('x', FlexGet.Rss.RssLimits.FeedBytes + 1), simulationTime = Clock })).StatusCode);
        }

        [Fact]
        public async Task SourceReloadWaitsForSnapshotThenNextRunUsesNewGeneration()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            string replacement = Path.Combine(fixture.DirectoryPath, "replacement.sqlite"); File.Copy(fixture.DatabasePath, replacement);
            using (var db = new SqliteConnection($"Data Source={replacement};Pooling=False"))
            { db.Open(); using var c = db.CreateCommand(); c.CommandText = "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'720p',0,1)"; c.ExecuteNonQuery(); }
            using var latch = new SnapshotLatch(); using var parent = new ApiFactory(fixture, ApiFixture.Password, true);
            using var factory = parent.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ILogEventSink>(latch)));
            using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var running = Run(client, Feed("Show S01E01 720p"));
            Assert.True(await Task.Run(() => latch.Acquired.Wait(TimeSpan.FromSeconds(5))));
            using var body = new MultipartFormDataContent();
            body.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(Configuration)), "configuration", "fixture.yml");
            body.Add(new ByteArrayContent(File.ReadAllBytes(replacement)), "database", "fixture.sqlite"); body.Add(new StringContent("true"), "sanitized");
            var uploading = client.PostAsync("/api/management/sources", body);
            try
            {
                using var busy = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("Show S01E01") });
                Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
                await Task.Delay(150); Assert.False(uploading.IsCompleted);
            }
            finally { latch.Release.Set(); }
            var first = await running; using var uploaded = await uploading; Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
            var second = await Run(client, Feed("Show S01E01 720p"));
            Assert.Equal("accepted", first.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.Equal("rejected", second.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.NotEqual(first.GetProperty("sourceGeneration").GetString(), second.GetProperty("sourceGeneration").GetString());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }

        [Fact]
        public async Task CancelledRunIsNotRetainedAndReleasesItsSlot()
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var latch = new SnapshotLatch(); using var parent = fixture.CreateFactory();
            using var factory = parent.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ILogEventSink>(latch)));
            using var client = await SeriesEndpointTests.Login(factory); await Token(client); using var cancelled = new CancellationTokenSource();
            var request = client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("Show S01E01 720p"), simulationTime = Clock }, cancelled.Token);
            Assert.True(await Task.Run(() => latch.Acquired.Wait(TimeSpan.FromSeconds(5))));
            cancelled.Cancel(); latch.Release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            var store = factory.Services.GetRequiredService<RssSimulations>();
            IDisposable? slot = null;
            for (int i = 0; i < 100 && slot is null; i++) { await Task.Delay(10); slot = store.TryRun(); }
            Assert.NotNull(slot); slot!.Dispose(); Assert.Empty(store.List("fixture-admin"));
            var history = await client.GetFromJsonAsync<JsonElement>("/api/simulation/runs"); Assert.Empty(history.GetProperty("items").EnumerateArray());
            Assert.Equal("completed", (await Run(client, Feed("Show S01E01 720p"))).GetProperty("status").GetString());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnlyRelevantLegacyParentsAreRequired(bool orphanSeen)
        {
            using var fixture = new ApiFixture(); Seed(fixture, "PRAGMA foreign_keys=OFF; CREATE TABLE missing_owner(id INTEGER PRIMARY KEY); CREATE TABLE unrelated_cache(id INTEGER, owner INTEGER REFERENCES missing_owner(id)); INSERT INTO unrelated_cache VALUES(1,999);" +
                (orphanSeen ? "INSERT INTO seen_field VALUES(1,999,'title','Show S01E01 720p');" : ""));
            File.WriteAllText(fixture.YamlPath, Configuration.Replace("seen: false", "seen: true"));
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            var result = await Run(client, Feed("Show S01E01 720p"));
            Assert.Equal(orphanSeen ? "undecided" : "accepted", result.GetProperty("entries")[0].GetProperty("decision").GetString());
        }

        [Fact]
        public async Task InvalidActiveYamlAndUnzonedClockHaveSafeErrors()
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            using var unzoned = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("Show S01E01"), simulationTime = "2026-10-26T12:00:00" });
            Assert.Equal(HttpStatusCode.BadRequest, unzoned.StatusCode);
            File.WriteAllText(fixture.YamlPath, "tasks: [PRIVATE_BROKEN_YAML");
            using var broken = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("Show S01E01"), simulationTime = Clock });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, broken.StatusCode); Assert.DoesNotContain("PRIVATE", await broken.Content.ReadAsStringAsync());
            Assert.DoesNotContain("PRIVATE", await client.GetStringAsync("/api/management/logs"));
        }

        /// <summary>One item without a title or link is that item's problem, not the feed's.</summary>
        [Theory]
        [InlineData("<item><title>PRIVATE</title></item>", "entry-url-missing")]
        [InlineData("<item><link>https://fixture.invalid/PRIVATE</link></item>", "entry-title-missing")]
        public async Task AnUnusableItemIsReportedAtItsPosition(string item, string reason)
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "<rss version='2.0'><channel>" + item + "</channel></rss>", simulationTime = Clock });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var entry = Assert.Single(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal(("E1", "undecided", reason), (entry.GetProperty("id").GetString(), entry.GetProperty("decision").GetString(), entry.GetProperty("reason").GetString()));
        }

        [Theory]
        [InlineData("<rss>", "captured-rss-malformed", "MalformedXml")]
        [InlineData("<html/>", "captured-rss-unsupported", "UnsupportedFeed")]
        [InlineData("https://fixture.invalid/PRIVATE", "captured-rss-url-not-xml", null)]
        public async Task RejectedCapturedInputReportsClosedParserDiagnostics(string xml, string error, string? diagnostic)
        {
            using var fixture = new ApiFixture(); Seed(fixture); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await Token(client);
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, simulationTime = Clock });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain("PRIVATE", text);
            var body = JsonDocument.Parse(text).RootElement; Assert.Equal(error, body.GetProperty("error").GetString());
            if (diagnostic is not null) Assert.Contains(body.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == diagnostic);
            Assert.DoesNotContain("PRIVATE", await client.GetStringAsync("/api/management/logs"));
        }
    }
}
