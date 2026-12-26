using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class MovieMetadataTests
{
    private sealed class FakeLookup : IMovieMetadataLookup
    {
        public int Calls;
        public string ExpectedTitle = "Fixture Movie";
        public int ExpectedYear = 2020;
        public MovieLookupResult Result = new("tmdb-match", "tt1234567", "42");
        public MovieLookupResult Lookup(string title, int year, CancellationToken cancellation)
        { Calls++; Assert.Equal(ExpectedTitle, title); Assert.Equal(ExpectedYear, year); return Result; }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Task.FromResult(reply(request));
    }
    private const string MovieConfig = "tasks: {fixture_task: {rss: 'https://fixture.invalid/feed', seen: false, retry_failed: false, seen_movies: strict}}";
    private static string Feed(string extra = "", int count = 1) => "<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/{i}</link>{extra}</item>")) + "</channel></rss>";
    private static async Task<JsonElement> Run(HttpClient client, string feed)
    {
        await RssSimulationTests.Token(client);
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = feed, showTitles = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
    [Theory]
    [InlineData("<imdb_id>tt1234567</imdb_id>")]
    [InlineData("<description>IMDb: https://www.imdb.com/title/tt1234567/</description>")]
    [InlineData("<tmdb_id>42</tmdb_id>")]
    [InlineData("<trakt_movie_id>42</trakt_movie_id>")]
    public async Task FeedIdsReachStrictFilterAndLegacyHistoryBeforeDecisions(string extra)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, MovieConfig);
        string field = extra.Contains("tmdb_id") ? "tmdb_id" : extra.Contains("trakt_movie_id") ? "trakt_movie_id" : "imdb_id";
        string value = field == "imdb_id" ? "tt1234567" : "42";
        using (var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
        {
            db.Open(); using var command = db.CreateCommand(); command.CommandText = "INSERT INTO seen_entry VALUES(1,'fixture_task','2026-01-01 00:00:00',0); INSERT INTO seen_field VALUES(1,1,@field,@value);";
            command.Parameters.AddWithValue("@field", field); command.Parameters.AddWithValue("@value", value); command.ExecuteNonQuery();
        }
        var hash = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)); var lookup = new FakeLookup();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed(extra)); var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.Equal("rejected", entry.GetProperty("decision").GetString());
        Assert.Contains(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString()!.Contains("state-PreviouslySeen"));
        Assert.Contains(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString() == "movie-metadata:feed-id");
        Assert.Equal("previously-seen", entry.GetProperty("movie").GetProperty("history").GetString());
        Assert.Equal(0, lookup.Calls); Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        if (field == "imdb_id") Assert.DoesNotContain(value, result.GetRawText());
    }
    [Fact]
    public async Task NumericMovieTitleReportsLookupAndHistoryInsteadOfInputMarkerOrSeriesAssessments()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, MovieConfig);
        var lookup = new FakeLookup { ExpectedTitle = "911 Reclaiming Ground Zero", ExpectedYear = 2026 };
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed().Replace("Fixture.Movie.2020.1080p", "911.Reclaiming.Ground.Zero.2026.1080p.AMZN.WEB-DL.AAC2.0.H.264-NYXIS"));
        var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.Equal("undecided", entry.GetProperty("decision").GetString());
        Assert.Equal("no-accepting-rule", entry.GetProperty("reason").GetString());
        var movie = entry.GetProperty("movie");
        Assert.Equal("911 Reclaiming Ground Zero", movie.GetProperty("title").GetString());
        Assert.Equal(2026, movie.GetProperty("year").GetInt32());
        Assert.Equal("tmdb-match", movie.GetProperty("metadata").GetString());
        Assert.Equal("checked-no-match", movie.GetProperty("history").GetString());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("series").ValueKind);
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("episode").ValueKind);
        Assert.Equal(1, lookup.Calls);
    }
    [Fact]
    public async Task HiddenTitlesDoNotExposeParsedMovieTitle()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, MovieConfig);
        using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("<imdb_id>tt1234567</imdb_id>") });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, result.GetProperty("entries")[0].GetProperty("movie").GetProperty("title").ValueKind);
        Assert.DoesNotContain("Fixture Movie", result.GetRawText());
        Assert.DoesNotContain("Fixture.Movie", result.GetRawText());
    }
    [Fact]
    public async Task TitleLookupEnrichesBothPassesAndQueriesEachMovieOnlyOnce()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, MovieConfig);
        var lookup = new FakeLookup();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed(count: 2));
        Assert.Equal(1, lookup.Calls);
        Assert.All(result.GetProperty("entries").EnumerateArray(), entry => {
            Assert.DoesNotContain(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString()!.Contains("MovieIdMissing"));
            Assert.Contains(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString() == "movie-metadata:tmdb-match");
        });
        Assert.DoesNotContain("tt1234567", result.GetRawText());
    }
    [Fact]
    public async Task ConflictingFeedIdsNeverInvokeLookupOrBypassStrictChecking()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, MovieConfig);
        var lookup = new FakeLookup();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed("<imdb_id>tt1234567</imdb_id><description>https://www.imdb.com/title/tt7654321/</description>"));
        var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.Equal("undecided", entry.GetProperty("decision").GetString());
        Assert.Equal("movie-metadata:conflicting-movie-identifiers", entry.GetProperty("reason").GetString());
        Assert.Contains(entry.GetProperty("unsupportedRules").EnumerateArray(), rule => rule.GetString() == "movie-metadata:conflicting-movie-identifiers");
        Assert.Contains(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString()!.Contains("state-MovieIdMissing"));
        Assert.Contains(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString() == "movie-metadata:id-conflict"); Assert.Equal(0, lookup.Calls);
    }
    [Fact]
    public async Task EnabledLookupIsEvaluatedByTheAdapterAndNeverReportedAsUnsupported()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, MovieConfig.Replace("seen_movies: strict", "seen_movies: strict, imdb_lookup: true"));
        var lookup = new FakeLookup();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed());
        var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.Equal(1, lookup.Calls);
        Assert.Contains(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString() == "movie-metadata:tmdb-match");
        Assert.DoesNotContain(entry.GetProperty("trace").EnumerateArray(), trace => trace.GetString()!.Contains("MovieIdMissing"));
        Assert.DoesNotContain(result.GetProperty("unsupportedRules").EnumerateArray(), rule => rule.GetString()!.Contains("imdb_lookup"));
        Assert.DoesNotContain(entry.GetProperty("unsupportedRules").EnumerateArray(), rule => rule.GetString()!.Contains("imdb_lookup"));
    }
    private static TmdbMovieLookup Provider(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_TMDB_READ_TOKEN"] = "PRIVATE_TOKEN" }).Build()) { Handler = () => new Handler(reply) };
    [Theory]
    [InlineData("lookup-no-match")]
    [InlineData("lookup-not-configured")]
    public async Task UnsuccessfulEnrichmentDoesNotEstablishLookupCapability(string status)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, MovieConfig.Replace("seen_movies: strict", "seen_movies: strict, imdb_lookup: true"));
        var lookup = new FakeLookup { Result = new(status) };
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed());
        Assert.Equal(1, lookup.Calls);
        Assert.Contains(result.GetProperty("unsupportedRules").EnumerateArray(), p => p.GetString() == "imdb_lookup:unsupported-plugin-configuration");
        var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.NotEqual("accepted", entry.GetProperty("decision").GetString());
        Assert.Contains(entry.GetProperty("trace").EnumerateArray(), p => p.GetString()!.Contains("MovieIdMissing"));
    }

    [Theory]
    [InlineData("imdb_id", "tt1234567\n")]
    [InlineData("imdb_id", " tt1234567")]
    [InlineData("imdb_id", "tt123 4567")]
    [InlineData("imdb_id", "")]
    [InlineData("imdb_id", "tt123456")]
    [InlineData("imdb_id", "tt12345678901")]
    [InlineData("tmdb_id", "42\n")]
    [InlineData("tmdb_id", " 42")]
    [InlineData("tmdb_id", "4 2")]
    [InlineData("tmdb_id", "")]
    [InlineData("tmdb_id", "1111111111111111111")]
    [InlineData("trakt_movie_id", "42\n")]
    public void MalformedIdentifiersAreExcludedFromMetadataAndPersistedState(string field, string value)
    {
        Assert.False(MovieMetadata.ValidId(field, value));
        var keys = FlexGet.Api.State.NativeStateStore.Keys(new("E1", "Movie", "accepted", "submitted", "fixture"), [field + "=" + value]);
        Assert.DoesNotContain(keys, p => p.Field == field);
    }

    [Theory]
    [InlineData("imdb_id", "tt1234567\n")]
    [InlineData("imdb_id", " tt1234567")]
    [InlineData("tmdb_id", "42\n")]
    [InlineData("tmdb_id", " 42")]
    [InlineData("trakt_movie_id", "42\n")]
    public async Task MalformedFeedIdsCannotBeRepairedByRssExtraction(string field, string value)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, MovieConfig.Replace("seen_movies: strict", "seen_movies: strict, imdb_lookup: false"));
        var lookup = new FakeLookup();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var entry = Assert.Single((await Run(client, Feed($"<{field}>{value}</{field}>"))).GetProperty("entries").EnumerateArray());
        Assert.Equal("rejected", entry.GetProperty("decision").GetString());
        Assert.Equal("state-MovieIdMissing", entry.GetProperty("reason").GetString());
        Assert.Equal(0, lookup.Calls);
    }

    [Fact]
    public async Task ExplicitlyDisabledLookupNeverCallsTheMetadataProvider()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture); File.WriteAllText(fixture.YamlPath, MovieConfig.Replace("seen_movies: strict", "seen_movies: strict, imdb_lookup: false"));
        var lookup = new FakeLookup();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var result = await Run(client, Feed());
        Assert.Equal(0, lookup.Calls); Assert.Equal("lookup-disabled", result.GetProperty("entries")[0].GetProperty("movie").GetProperty("metadata").GetString());
    }
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    [Fact]
    public void TmdbMatchesExactTitleAndYearThenRetrievesExternalIds()
    {
        int calls = 0;
        var provider = Provider(request => {
            calls++; Assert.Equal("api.themoviedb.org", request.RequestUri!.Host); Assert.Equal("https", request.RequestUri.Scheme);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme); Assert.DoesNotContain("PRIVATE_TOKEN", request.RequestUri.AbsoluteUri);
            if (calls == 1) return Json("""{"total_pages":1,"results":[{"id":42,"title":"Fixture Movie","original_title":"Fixture Movie","release_date":"2020-01-01"}]}""");
            Assert.Equal("/3/movie/42/external_ids", request.RequestUri.AbsolutePath);
            return Json("""{"id":42,"imdb_id":"tt1234567"}""");
        });
        var result = provider.Lookup("Fixture Movie", 2020, default);
        Assert.Equal("tt1234567", result.ImdbId); Assert.Equal("42", result.TmdbId); Assert.Equal(2, calls);
    }
    [Theory]
    [InlineData("{\"total_pages\":1,\"results\":[]}", "lookup-no-match")]
    [InlineData("{\"total_pages\":2,\"results\":[]}", "lookup-ambiguous")]
    [InlineData("PRIVATE", "lookup-unavailable")]
    public void UncertainMetadataNeverProducesAnId(string json, string status)
    {
        var result = Provider(_ => Json(json)).Lookup("Fixture Movie", 2020, default);
        Assert.Equal(status, result.Status); Assert.Null(result.ImdbId); Assert.Null(result.TmdbId);
    }
    [Fact]
    public void MissingTokenDoesNotMakeNetworkRequests()
    {
        var provider = new TmdbMovieLookup(new ConfigurationBuilder().Build()) { Handler = () => throw new InvalidOperationException("must not connect") };
        Assert.Equal("lookup-not-configured", provider.Lookup("Fixture Movie", 2020, default).Status);
    }
    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(302)]
    public void ProviderFailuresAndRedirectsNeverReturnIdsOrLeakResponseBodies(int status)
    {
        var result = Provider(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("PRIVATE_TOKEN") }).Lookup("Fixture Movie", 2020, default);
        Assert.Equal("lookup-unavailable", result.Status); Assert.Null(result.ImdbId); Assert.DoesNotContain("PRIVATE", result.ToString());
    }
    [Fact]
    public void MultipleExactMatchesNeverSelectTheFirstResult()
    {
        const string movie = """{"id":42,"title":"Fixture Movie","original_title":"Fixture Movie","release_date":"2020-01-01"}""";
        var result = Provider(_ => Json("{\"total_pages\":1,\"results\":[" + movie + "," + movie.Replace("42", "43") + "]}")).Lookup("Fixture Movie", 2020, default);
        Assert.Equal("lookup-ambiguous", result.Status); Assert.Null(result.TmdbId);
    }
    [Fact]
    public void CancellationPropagatesInsteadOfBecomingAMovieRejection()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var provider = Provider(request => { cancellation.Token.ThrowIfCancellationRequested(); return Json("{}"); });
        Assert.ThrowsAny<OperationCanceledException>(() => provider.Lookup("Fixture Movie", 2020, cancellation.Token));
    }
}

