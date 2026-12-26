using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class ImdbWatchlistTests
{
    private const string Configuration = """
        tasks:
          fixture_task:
            rss: https://fixture.invalid/feed
            seen: false
            retry_failed: false
            seen_movies: strict
            quality: 720p+
            imdb_lookup: true
            crossmatch:
              from:
                - imdb_watchlist:
                    user_id: ur1234567
                    list: watchlist
                    type: movies
              fields: [imdb_id]
              action: accept
            transmission: {path: /movies}
        """;
    private static string Feed(string id = "tt1234567", string quality = "1080p", int count = 1) =>
        "<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<item><title>Fixture.Movie.2020.{quality}</title><link>https://fixture.invalid/torrent{i}</link><imdb_id>{id}</imdb_id></item>")) + "</channel></rss>";
    private sealed class Source : IImdbWatchlistSource
    {
        public IReadOnlySet<string> Ids = new HashSet<string> { "tt1234567" };
        public bool Unavailable, RemoveOnRefresh; public int Reads, Refreshes;
        public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false)
        {
            Reads++; if (refresh) Refreshes++;
            if (Unavailable) throw new SimulationProblem(502, "imdb-watchlist-unavailable");
            if (refresh && RemoveOnRefresh) Ids = new HashSet<string>();
            return new(new HashSet<string>(Ids));
        }
    }
    private sealed class FeedSource : IConfiguredRssFetcher
    { public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(Feed()); }
    private sealed class MultipleSources(bool fail = false) : IImdbWatchlistSource
    {
        public int Reads;
        public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false)
        {
            Reads++;
            if (fail && configuration.List != "watchlist") throw new SimulationProblem(502, "imdb-watchlist-unavailable");
            if (configuration.List == "watchlist") Assert.Equal("p.abcdefghijklmnopqrstuvwx", configuration.UserId);
            return new(new HashSet<string> { configuration.List == "watchlist" ? "tt7654321" : "tt1234567" });
        }
    }
    private static string CombinedConfiguration => Configuration.Replace("user_id: ur1234567", "user_id: p.abcdefghijklmnopqrstuvwx")
        .Replace("      fields: [imdb_id]", "        - imdb_watchlist:\n            list: ls123456789\n            type: movies\n      fields: [imdb_id]");
    [Theory]
    [InlineData("tt1234567", "accepted")]
    [InlineData("tt7654321", "accepted")]
    [InlineData("tt1111111", "undecided")]
    public async Task CustomListAndOpaqueProfileWatchlistMatchEitherSource(string id, string decision)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, CombinedConfiguration);
        var source = new MultipleSources();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(source); }));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed(id)); Assert.Equal(decision, result.GetProperty("entries")[0].GetProperty("decision").GetString()); Assert.Equal(2, source.Reads);
    }
    [Fact]
    public async Task FailureOfOneSourceBlocksTheCombinedRule()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, CombinedConfiguration);
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(new MultipleSources(fail: true)); }));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed("tt7654321")); var entry = result.GetProperty("entries")[0];
        Assert.Equal("undecided", entry.GetProperty("decision").GetString()); Assert.True(entry.GetProperty("provisional").GetBoolean()); Assert.Equal("imdb-watchlist-unavailable", entry.GetProperty("reason").GetString());
    }
    private sealed class FakeAcquirer : ITorrentAcquirer
    { public int Calls; public ITorrentPayload Acquire(string url, CancellationToken cancellation) { Calls++; return TorrentMetainfo.Parse(TransmissionTests.Metainfo("Fixture.Movie.2020.1080p.mkv")); } }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Task.FromResult(reply(request)); }
    private static async Task<JsonElement> Run(HttpClient client, string xml)
    {
        await RssSimulationTests.Token(client);
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, showTitles = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
    [Theory]
    [InlineData("tt1234567", "1080p", "accepted", "ImdbWatchlistMatch", "matched")]
    [InlineData("tt7654321", "1080p", "undecided", "imdb-watchlist-no-match", "not-matched")]
    [InlineData("tt1234567", "480p", "rejected", "QualityMismatch", "matched")]
    public async Task WatchlistIsAnAcceptingRuleButCannotOverrideQualityRejection(string id, string quality, string decision, string reason, string membership)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, Configuration);
        var source = new Source(); var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(source); }));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed(id, quality)); var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.Equal(decision, entry.GetProperty("decision").GetString()); Assert.Equal(reason, entry.GetProperty("reason").GetString());
        Assert.Equal(membership, entry.GetProperty("movie").GetProperty("watchlist").GetString()); Assert.Equal(1, source.Reads);
        Assert.DoesNotContain("ur1234567", result.GetRawText()); Assert.DoesNotContain(id, result.GetRawText());
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }
    [Fact]
    public async Task UnavailableWatchlistBlocksAcceptanceAndIsNeverAnEmptyList()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, Configuration);
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(new Source { Unavailable = true }); }));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed()); var entry = result.GetProperty("entries")[0];
        Assert.Equal("partial", result.GetProperty("status").GetString()); Assert.Equal("undecided", entry.GetProperty("decision").GetString()); Assert.True(entry.GetProperty("provisional").GetBoolean());
        Assert.Equal("imdb-watchlist-unavailable", entry.GetProperty("reason").GetString()); Assert.Equal("unavailable", entry.GetProperty("movie").GetProperty("watchlist").GetString());
    }
    [Fact]
    public async Task StrictMovieHistoryStillRejectsWatchlistMatchesAndDuplicateReleases()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, Configuration);
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(new Source()); }));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed(count: 2)); Assert.Equal("accepted", result.GetProperty("entries")[0].GetProperty("decision").GetString());
        Assert.Equal("rejected", result.GetProperty("entries")[1].GetProperty("decision").GetString()); Assert.Equal("state-DuplicateMovie", result.GetProperty("entries")[1].GetProperty("reason").GetString());
        using (var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False")) { db.Open(); using var command = db.CreateCommand(); command.CommandText = "INSERT INTO seen_entry VALUES(1,'fixture_task','2026-01-01 00:00:00',0); INSERT INTO seen_field VALUES(1,1,'imdb_id','tt1234567');"; command.ExecuteNonQuery(); }
        var seen = (await Run(client, Feed())).GetProperty("entries")[0]; Assert.Equal("rejected", seen.GetProperty("decision").GetString()); Assert.Equal("state-PreviouslySeen", seen.GetProperty("reason").GetString());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionRefreshesWatchlistAndRejectsPlansWhoseMembershipChanged(bool remove)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, Configuration);
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); var source = new Source { RemoveOnRefresh = remove }; var acquire = new FakeAcquirer();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => {
            builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true"); builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            builder.ConfigureTestServices(services => {
                services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(source);
                services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(new FeedSource());
                services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(acquire);
                services.RemoveAll<ITransmissionClient>(); services.AddSingleton(rpc.Client);
            });
        });
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        using var previewResponse = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" }); Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = await previewResponse.Content.ReadFromJsonAsync<JsonElement>(); Assert.Equal("eligible", preview.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(0, rpc.Adds); Assert.Equal(0, acquire.Calls);
        using var confirmResponse = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = preview.GetProperty("id").GetString(), confirm = true }); Assert.Equal(HttpStatusCode.OK, confirmResponse.StatusCode);
        var receipt = await confirmResponse.Content.ReadFromJsonAsync<JsonElement>(); var entry = receipt.GetProperty("entries")[0]; Assert.Equal(1, source.Refreshes);
        if (remove) { Assert.Equal("execution-sources-changed", entry.GetProperty("reason").GetString()); Assert.Equal(0, rpc.Adds); Assert.Equal(0, acquire.Calls); }
        else { Assert.Equal("submitted", entry.GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds); Assert.Equal(1, acquire.Calls); }
    }
    private static string Page(int total, params (string Id, string Type)[] items) => "<html><script type='application/json' id='__NEXT_DATA__'>" + JsonSerializer.Serialize(new {
        props = new { pageProps = new { totalItems = total, mainColumnData = new { advancedTitleSearch = new { edges = items.Select(item => new { node = new { title = new { id = item.Id, titleType = new { id = item.Type } } } }) } } } }
    }) + "</script></html>";
    private static readonly ImdbWatchlistConfiguration Watchlist = new("ur1234567", "watchlist", ["movies"], "en-us");
    private static ImdbWatchlistSource Provider(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), () => new Handler(reply))) { Spacing = TimeSpan.Zero };
    [Fact]
    public void PublicListPaginationTypeFilteringCacheAndRefreshUseOnlyImdb()
    {
        int calls = 0;
        var provider = Provider(request => {
            calls++; Assert.Equal("www.imdb.com", request.RequestUri!.Host); Assert.Equal("https", request.RequestUri.Scheme); Assert.Null(request.Headers.Authorization); Assert.Null(request.Headers.Referrer);
            Assert.Contains("text/html", request.Headers.Accept.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri.Query.Contains("page=1") ? Page(2, ("tt1234567", "movie")) : Page(2, ("tt7654321", "tvSeries"))) };
        });
        Assert.Equal(new[] { "tt1234567" }, provider.Read(Watchlist, default).Ids); Assert.Equal(2, calls);
        provider.Read(Watchlist, default); Assert.Equal(2, calls);
        provider.Read(Watchlist, default, refresh: true); Assert.Equal(4, calls);
    }
    [Theory]
    [InlineData("<html>PRIVATE captcha</html>", "imdb-watchlist-unexpected-page")]
    [InlineData("empty", "empty")]
    [InlineData("repeated", "imdb-watchlist-incomplete")]
    public void IncompleteOrBlockedPagesAreNeverAcceptedAsEmptySnapshots(string body, string expected)
    {
        var provider = Provider(_ => new(HttpStatusCode.OK) { Content = new StringContent(body == "empty" ? Page(0) : body == "repeated" ? Page(2, ("tt1234567", "movie")) : body) });
        if (expected == "empty") Assert.Empty(provider.Read(Watchlist, default).Ids);
        else Assert.Equal(expected, Assert.Throws<SimulationProblem>(() => provider.Read(Watchlist, default)).Message);
    }
    [Fact]
    public void PrivatePagesAndCrossOriginRedirectsProduceSanitizedErrors()
    {
        Assert.Equal("imdb-watchlist-forbidden", Assert.Throws<SimulationProblem>(() => Provider(_ => new(HttpStatusCode.Forbidden) { Content = new StringContent("PRIVATE") }).Read(Watchlist, default)).Message);
        var provider = Provider(_ => { var response = new HttpResponseMessage(HttpStatusCode.Found); response.Headers.Location = new("https://other.invalid/PRIVATE"); return response; });
        Assert.Equal("imdb-watchlist-redirect-denied", Assert.Throws<SimulationProblem>(() => provider.Read(Watchlist, default)).Message);
    }
    [Fact]
    public void OpaqueProfileIdBuildsTheCorrectWatchlistPath()
    {
        var provider = Provider(request => { Assert.Equal("/user/p.abcdefghijklmnopqrstuvwx/watchlist/", request.RequestUri!.AbsolutePath); return new(HttpStatusCode.OK) { Content = new StringContent(Page(0)) }; });
        Assert.Empty(provider.Read(Watchlist with { UserId = "p.abcdefghijklmnopqrstuvwx" }, default).Ids);
    }
    [Fact]
    public void Empty202ResponseIsAnAccessChallengeNotAnEmptyList()
    {
        Assert.Equal("imdb-watchlist-access-challenge", Assert.Throws<SimulationProblem>(() => Provider(_ => new(HttpStatusCode.Accepted)).Read(Watchlist, default)).Message);
    }
    [Fact]
    public void ChangingPaginationTotalsAndOversizedListsAreBlocked()
    {
        int pages = 0;
        var provider = Provider(_ => new(HttpStatusCode.OK) { Content = new StringContent(++pages == 1 ? Page(2, ("tt1234567", "movie")) : Page(3, ("tt7654321", "movie"))) });
        Assert.Equal("imdb-watchlist-changed-during-read", Assert.Throws<SimulationProblem>(() => provider.Read(Watchlist, default)).Message);
        Assert.Equal("imdb-watchlist-size-limit", Assert.Throws<SimulationProblem>(() => Provider(_ => new(HttpStatusCode.OK) { Content = new StringContent(Page(5001)) }).Read(Watchlist, default)).Message);
    }
    [Fact]
    public void RefreshFailureDoesNotFallBackToAStaleCachedList()
    {
        bool fail = false;
        var provider = Provider(_ => fail ? new(HttpStatusCode.Forbidden) : new(HttpStatusCode.OK) { Content = new StringContent(Page(1, ("tt1234567", "movie"))) });
        Assert.Single(provider.Read(Watchlist, default).Ids); fail = true;
        Assert.Throws<SimulationProblem>(() => provider.Read(Watchlist, default, refresh: true));
        Assert.Throws<SimulationProblem>(() => provider.Read(Watchlist, default));
    }
    [Fact]
    public void UnsupportedCrossmatchOptionsRequireNoNetworkAndCannotAccept()
    {
        var yaml = Configuration.Replace("fields: [imdb_id]", "fields: [title]");
        var report = DecisionPreviewEngine.Preview(yaml, new("T1", new(feed: Encoding.UTF8.GetBytes(Feed())), new FlexGet.StatefulCompatibility.SyntheticState("fixture", true), new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero), "seen-first", true) { ImdbWatchlistIds = new HashSet<string> { "tt1234567" } });
        Assert.Contains(report.Issues, issue => issue.Plugin == "crossmatch" && issue.Code == "unsupported-plugin-configuration");
        Assert.DoesNotContain(report.Entries, entry => entry.Decision == PreviewDecision.Accepted);
    }
    [Fact]
    public void OfflineAnalysisRequiresAnExplicitWatchlistSnapshot()
    {
        var report = DecisionPreviewEngine.Preview(Configuration, new("T1", new(feed: Encoding.UTF8.GetBytes(Feed())), new FlexGet.StatefulCompatibility.SyntheticState("fixture", true), new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero), "seen-first", true));
        Assert.Contains(report.Issues, issue => issue.Code == "imdb-watchlist-snapshot-required");
        Assert.DoesNotContain(report.Entries, entry => entry.Decision == PreviewDecision.Accepted);
    }
}
