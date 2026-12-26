using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using ManagementLogs = FlexGet.Api.Management.ManagementLogs;
using FlexGet.Api.Recovery;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>Production maintenance corrections (synthetic fixtures only).</summary>
public sealed class ProductionMaintenanceTests
{
    private const string MovieConfiguration = """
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
    // The FlexGet imdb_list source signs in to IMDb; it is outside the supported subset.
    private const string ImdbListConfiguration = """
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
                - imdb_list:
                    login: fixture-login
                    password: fixture-password
                    list: watchlist
              fields: [imdb_id]
              action: accept
            transmission: {path: /movies}
        """;

    private static string MovieFeed(string id = "tt1234567") =>
        $"<rss version='2.0'><channel><title>Fixture</title><item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/torrent0</link><imdb_id>{id}</imdb_id></item></channel></rss>";

    private sealed class Watchlist(bool unavailable = false) : IImdbWatchlistSource
    {
        public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
            unavailable ? throw new SimulationProblem(502, "imdb-watchlist-unavailable") : new(new HashSet<string> { "tt1234567" });
    }

    private static (ApiFixture Fixture, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory) Host(string? yaml, IImdbWatchlistSource? watchlist = null)
    {
        var fixture = new ApiFixture();
        RssSimulationTests.Seed(fixture);
        if (yaml is not null) File.WriteAllText(fixture.YamlPath, yaml);
        var factory = fixture.CreateFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("FLEXGET_EXECUTION_DB", Path.Combine(fixture.DirectoryPath, "executions.sqlite"));
            b.UseSetting("FLEXGET_STATE_DB", Path.Combine(fixture.DirectoryPath, "state.sqlite"));
            if (watchlist is not null)
                b.ConfigureTestServices(s => { s.RemoveAll<IImdbWatchlistSource>(); s.AddSingleton(watchlist); });
        });
        return (fixture, factory);
    }

    private static async Task<JsonElement> Simulate(HttpClient client, string xml)
    {
        await RssSimulationTests.Token(client);
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, showTitles = true });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string> Readiness(HttpClient client)
    {
        using var response = await client.GetAsync("/api/management/readiness");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return text;
    }

    // ---------------------------------------------------------------- 1. assessment boundary

    [Fact]
    public async Task Boundary_AnOversizedConfigurationIsUnavailableWithoutBytesOrADigest()
    {
        const int limit = FlexGet.Api.Configuration.TaskYamlMetadata.MaximumBytes;
        var (fixture, factory) = Host(null); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        var boundary = factory.Services.GetRequiredService<HistoricalAssessmentBoundary>();
        var sources = factory.Services.GetRequiredService<FlexGet.Api.Configuration.ImportedSources>();

        // Up to and including the limit: the exact bytes and their digest.
        void Bounded()
        {
            var expected = File.ReadAllBytes(fixture.YamlPath);
            var read = boundary.Configuration()!.Value;
            Assert.Equal(expected, read.Bytes);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), read.Digest);
            Assert.Equal(read.Digest, boundary.ConfigurationDigest());
            Assert.Equal(expected, Encoding.UTF8.GetBytes(sources.ReadRawConfiguration()));
        }
        Bounded();
        var filler = RssSimulationTests.Configuration + "\n#";
        File.WriteAllText(fixture.YamlPath, filler + new string('x', limit - Encoding.UTF8.GetByteCount(filler)));
        Assert.Equal(limit, new FileInfo(fixture.YamlPath).Length);
        Bounded();

        // One byte more is refused, although what precedes it is a complete valid configuration.
        File.AppendAllText(fixture.YamlPath, "x");
        Assert.Null(boundary.Configuration());
        Assert.Null(boundary.ConfigurationDigest());
        Assert.Throws<InvalidDataException>(() => sources.ReadRawConfiguration());
        Assert.Equal((FlexGet.Api.Configuration.TaskConfigurationAvailability.Unreadable, null, null),
            FlexGet.Api.Configuration.ConfiguredTaskReader.ReadCurrentTaskSnapshot(fixture.YamlPath, "fixture_task", default));
        Assert.Null(FlexGet.Api.Configuration.ConfiguredSeriesTasks.Read(sources, TimeProvider.System, default));
        // Every reader that answers a person says so, and none of them shows a task of it.
        var readiness = await Readiness(client);
        Assert.Contains("configuration-unavailable", readiness);
        Assert.DoesNotContain("fixture_task", readiness);
        using (var editor = await client.GetAsync("/api/management/configuration")) Assert.False(editor.IsSuccessStatusCode);
        using (var tasks = await client.GetAsync("/api/tasks")) Assert.False(tasks.IsSuccessStatusCode);

        // A size far beyond the limit is refused without reading or allocating the file.
        using (var grown = File.OpenWrite(fixture.YamlPath)) grown.SetLength(64L * limit);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(boundary.Configuration());
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, limit);

        // The refusal holds nothing: a configuration within the limit is read again.
        File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration);
        Bounded();
        Assert.DoesNotContain("configuration-unavailable", await Readiness(client));
    }

    // ---------------------------------------------------------------- M2. movie acceptance

    [Fact]
    public async Task M2_AnImdbListCrossmatchIsNotReadyAndItsMoviesSayWhyTheyStayUndecided()
    {
        var (fixture, factory) = Host(ImdbListConfiguration, new Watchlist()); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        var readiness = await Readiness(client);
        Assert.Contains("imdb_list:", ImdbListConfiguration);
        Assert.Contains("crossmatch-options-unsupported", readiness);
        Assert.DoesNotContain("fixture-password", readiness);
        var entry = Assert.Single((await Simulate(client, MovieFeed())).GetProperty("entries").EnumerateArray());
        Assert.NotEqual("accepted", entry.GetProperty("decision").GetString());
        // The specific refusal, never the generic "no accepting rule".
        Assert.Equal("crossmatch:unsupported-plugin-configuration", entry.GetProperty("reason").GetString());
        Assert.Contains("imdb-watchlist:crossmatch-unsupported", entry.GetProperty("trace").EnumerateArray().Select(t => t.GetString()));
    }

    [Theory]
    [InlineData("tt1234567", false, "accepted", "imdb-watchlist:matched")]
    [InlineData("tt7654321", false, "undecided", "imdb-watchlist:not-matched")]
    [InlineData("tt1234567", true, "undecided", "imdb-watchlist:unavailable")]
    public async Task M2_MembershipNonmembershipAndAnUnavailableWatchlistAreToldApart(string id, bool unavailable, string decision, string trace)
    {
        var (fixture, factory) = Host(MovieConfiguration, new Watchlist(unavailable)); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        Assert.DoesNotContain("crossmatch-options-unsupported", await Readiness(client));
        var entry = Assert.Single((await Simulate(client, MovieFeed(id))).GetProperty("entries").EnumerateArray());
        Assert.Equal(decision, entry.GetProperty("decision").GetString());
        Assert.Contains(trace, entry.GetProperty("trace").EnumerateArray().Select(t => t.GetString()));
        if (unavailable) Assert.Equal("imdb-watchlist-unavailable", entry.GetProperty("reason").GetString());
        // A movie is never accepted without established acceptance evidence.
        if (decision == "accepted") Assert.Contains("imdb-watchlist:matched", entry.GetProperty("trace").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task M2_AMovieTaskWithoutAnyAcceptingRuleIsNamedBeforeAnyRun()
    {
        // The production shape: a movie feed task with quality and seen_movies but no crossmatch.
        const string yaml = """
            tasks:
              fixture_task:
                rss: https://fixture.invalid/feed
                seen_movies: strict
                quality: 720p+
                transmission: {path: /movies}
            """;
        var (fixture, factory) = Host(yaml); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        Assert.Contains("acceptance-rule-missing", await Readiness(client));
        var entry = Assert.Single((await Simulate(client, MovieFeed())).GetProperty("entries").EnumerateArray());
        Assert.Equal("undecided", entry.GetProperty("decision").GetString());
        Assert.Equal("no-accepting-rule", entry.GetProperty("reason").GetString());
        // No crossmatch was evaluated and no watchlist assessment is invented for it.
        Assert.DoesNotContain(entry.GetProperty("trace").EnumerateArray(), t => t.GetString()!.StartsWith("imdb-watchlist:", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- M3. quality upgrades

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M3_ReadinessNamesATaskThatEnablesAutomaticQualityUpgrades(bool upgrade)
    {
        var yaml = upgrade ? RssSimulationTests.Configuration : RssSimulationTests.Configuration.Replace(", upgrade: true", "");
        var (fixture, factory) = Host(yaml); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        Assert.Equal(upgrade, (await Readiness(client)).Contains("series-quality-upgrade-enabled"));
    }

    [Fact]
    public async Task M3_WithoutUpgradeABetterQualityOfADownloadedEpisodeIsRejected()
    {
        using var fixture = new ApiFixture();
        RssSimulationTests.Seed(fixture, "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'720p hdtv',0,1);");
        File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration.Replace(", upgrade: true", ""));
        using var factory = fixture.CreateFactory();
        using var client = await SeriesEndpointTests.Login(factory);
        var entry = Assert.Single((await Simulate(client, "<rss version='2.0'><channel><title>F</title><item><title>Show.S01E01.1080p.WEB-DL.H264-GRP</title><link>https://fixture.invalid/a</link></item></channel></rss>"))
            .GetProperty("entries").EnumerateArray());
        Assert.Equal("rejected", entry.GetProperty("decision").GetString());
    }

    // ---------------------------------------------------------------- M4. repeated episodes

    [Theory]
    [InlineData("submitted", false)]
    [InlineData("reconciliation-required", false)]
    [InlineData("failed", true)]
    public async Task M4_AManuallySubmittedEpisodeIsNotSubmittedAgainAutomaticallyUnlessItsSubmissionDefinitelyFailed(string status, bool eligible)
    {
        var (fixture, factory) = Host(RssSimulationTests.Configuration.Replace(", upgrade: true", "")); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        string owner;
        using (var scope = factory.Services.CreateScope())
            owner = (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin"))!.Id;
        factory.Services.GetRequiredService<IExecutionHistoryStore>().Save(owner, new ExecutionRecord("exec-" + new string('a', 32), "Manual add",
            "src-" + new string('b', 16), "execute", status == "reconciliation-required" ? status : "completed", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(-1),
            [new ExecutionEntry("E1", "Show.S01E01.720p.HDTV.x264-OTHER", "accepted", status, "manual-user-confirmed-no-task-filters", new string('c', 40), null, 1, null,
                new("SeriesEpisode", "SeriesEpisode", "Show", "Show", 1, 1, null, "720p hdtv", "high", "native-series-parser-match", "Series", false, "torrent-metadata"))],
            Origin: "manual"));
        var before = Directory.GetFiles(fixture.DirectoryPath).Select(f => (f, new FileInfo(f).Length)).ToArray();
        var entries = (await Simulate(client, "<rss version='2.0'><channel><title>F</title>" +
            "<item><title>Show.S01E01.1080p.WEB-DL.H264-GRP</title><link>https://fixture.invalid/a</link></item>" +
            "<item><title>Show.S01E02.1080p.WEB-DL.H264-GRP</title><link>https://fixture.invalid/b</link></item></channel></rss>")).GetProperty("entries").EnumerateArray().ToArray();
        var first = entries.Single(e => e.GetProperty("title").GetString()!.Contains("S01E01"));
        var second = entries.Single(e => e.GetProperty("title").GetString()!.Contains("S01E02"));
        if (eligible) Assert.Equal("accepted", first.GetProperty("decision").GetString());
        else
        {
            Assert.Equal("undecided", first.GetProperty("decision").GetString());
            Assert.Equal("episode-manually-submitted", first.GetProperty("reason").GetString());
        }
        // Another episode is unaffected, and no acquisition history is fabricated from the manual classification.
        Assert.Equal("accepted", second.GetProperty("decision").GetString());
        Assert.Empty(factory.Services.GetRequiredService<IExecutionHistoryStore>() is IExecutionEvidence ledger
            ? ledger.ConfirmedHandoffs(owner, "any", 10) : []);
    }

    [Fact]
    public void M4_ManualEpisodesComeOnlyFromClassifiedManualSubmissionActivity()
    {
        ExecutionRecord Manual(string status, int? season, int? episode, string origin = "manual") => new("exec-" + Guid.NewGuid().ToString("N"), "Manual add", "src-" + new string('b', 16),
            "execute", "completed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            [new ExecutionEntry("E1", "Show", "accepted", status, "r", null, null, 1, null,
                new("SeriesEpisode", "SeriesEpisode", "Show", "Show", season, episode, null, null, "high", "native-series-parser-match", "Series", false, "torrent-metadata"))], Origin: origin);
        var episodes = LedgerEvidence.ManualEpisodes([Manual("submitted", 2, 8), Manual("already-present", 2, 4), Manual("failed", 3, 1),
            Manual("submitted", null, null), Manual("submitted", 4, 4, origin: "task")]);
        Assert.Equal([("Show", "S02E08"), ("Show", "S02E04")], episodes);
    }

    // ---------------------------------------------------------------- M5. log view

    private static LogEvent Request(string method, string path, int status, LogEventLevel level = LogEventLevel.Information) =>
        new(DateTimeOffset.UtcNow, level, null, new MessageTemplateParser().Parse("HTTP {RequestMethod} {RequestPath} responded {StatusCode}"),
        [
            new LogEventProperty("SourceContext", new ScalarValue("Serilog.AspNetCore.RequestLoggingMiddleware")),
            new LogEventProperty("RequestMethod", new ScalarValue(method)), new LogEventProperty("RequestPath", new ScalarValue(path)),
            new LogEventProperty("StatusCode", new ScalarValue(status))
        ]);

    [Fact]
    public async Task M5_TheDefaultLogViewLeavesOutRoutineHttpButKeepsSignInRefusalsAndErrors()
    {
        var (fixture, factory) = Host(null); using var _ = fixture; using var __ = factory;
        using var client = await SeriesEndpointTests.Login(factory);
        var logs = factory.Services.GetRequiredService<ManagementLogs>();
        logs.Emit(Request("POST", "/api/simulation/run", 200));
        logs.Emit(Request("POST", "/api/auth/login", 200));
        logs.Emit(Request("POST", "/api/simulation/run", 403, LogEventLevel.Warning));
        logs.Emit(Request("POST", "/api/simulation/run", 500, LogEventLevel.Error));
        async Task<string[]> Messages(string query) => [.. (await client.GetFromJsonAsync<JsonElement>("/api/management/logs?perPage=100" + query))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("message").GetString()!)];
        var standard = await Messages("");
        Assert.DoesNotContain("POST RSS simulation returned 200.", standard);
        Assert.Contains("POST sign in returned 200.", standard);
        Assert.Contains("POST RSS simulation returned 403.", standard);
        Assert.Contains("POST RSS simulation returned 500.", standard);
        // Asking for the HTTP component shows the routine entries too.
        Assert.Contains("POST RSS simulation returned 200.", await Messages("&component=HTTP"));
    }
}
