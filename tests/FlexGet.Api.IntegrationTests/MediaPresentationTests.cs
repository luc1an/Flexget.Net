using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class MediaPresentationTests
{
    private sealed class FakeMovieLookup(MovieLookupResult result) : IMovieMetadataLookup
    {
        public int Calls;
        public MovieLookupResult Lookup(string title, int year, CancellationToken cancellation) { Calls++; return result; }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Task.FromResult(reply(request));
    }
    private static IConfiguration Config => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_TMDB_READ_TOKEN"] = "SYNTHETIC_TOKEN" }).Build();
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Theory]
    [InlineData("tmdb-match", "/SyntheticPoster.jpg", true)]
    [InlineData("tmdb-match", null, false)]
    [InlineData("lookup-ambiguous", "/SyntheticPoster.jpg", false)]
    [InlineData("lookup-unavailable", null, false)]
    public async Task OriginalReleaseTitlesAndDecisionsSurviveOptionalMovieArtwork(string status, string? poster, bool expectedArtwork)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, "tasks: {fixture_task: {rss: 'https://synthetic.invalid/feed?passkey=SECRET', seen: false, retry_failed: false, seen_movies: strict}}");
        var identified = status == "tmdb-match";
        var lookup = new FakeMovieLookup(new(status, identified ? "tt1234567" : null, identified ? "42" : null, poster));
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IMovieMetadataLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        const string release = "Synthetic.Movie.2026.1080p.WEBRip.x264";
        var feed = "<rss version='2.0'><channel><title>Synthetic</title>" + string.Concat(Enumerable.Range(0, 2).Select(i => $"<item><title>{release}</title><link>https://synthetic.invalid/torrent?passkey=SECRET&amp;id={i}</link></item>")) + "</channel></rss>";
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = feed, showTitles = true });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain("SECRET", body); Assert.DoesNotContain("SYNTHETIC_TOKEN", body);
        var entries = JsonDocument.Parse(body).RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(1, lookup.Calls);
        Assert.All(entries, entry =>
        {
            Assert.Equal(release, entry.GetProperty("title").GetString());
            Assert.Equal(expectedArtwork ? "https://image.tmdb.org/t/p/w92/SyntheticPoster.jpg" : null, entry.GetProperty("artworkUrl").GetString());
            if (!identified) Assert.Equal(JsonValueKind.Null, entry.GetProperty("movie").GetProperty("title").ValueKind);
        });
        // Artwork does not enter the decision contract: the expected strict ID outcome is unchanged.
        Assert.Equal(identified ? "undecided" : "rejected", entries[0].GetProperty("decision").GetString());
    }

    [Theory]
    [InlineData("/SyntheticPoster.jpg", "/SyntheticPoster.jpg")]
    [InlineData("https://private.invalid/secret", null)]
    [InlineData("/../private.jpg", null)]
    [InlineData(null, null)]
    public void SeriesArtworkUsesUniqueExactIdentityAndCachesResults(string? path, string? expected)
    {
        int calls = 0;
        var provider = new TmdbSeriesArtwork(Config)
        {
            Handler = () => new Handler(request =>
            {
                calls++; Assert.Equal("api.themoviedb.org", request.RequestUri!.Host);
                Assert.DoesNotContain("SYNTHETIC_TOKEN", request.RequestUri.AbsoluteUri);
                return Json(JsonSerializer.Serialize(new { total_pages = 1, results = new[] { new { id = 42, name = "Synthetic Series", original_name = "Synthetic Series", poster_path = path } } }));
            })
        };
        Assert.Equal(expected, provider.Lookup("Synthetic Series", default));
        Assert.Equal(expected, provider.Lookup("Synthetic Series", default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("{\"total_pages\":1,\"results\":[]}")]
    [InlineData("{\"total_pages\":2,\"results\":[]}")]
    [InlineData("{\"total_pages\":1,\"results\":[{\"id\":1,\"name\":\"Synthetic Series\",\"poster_path\":\"/one.jpg\"},{\"id\":2,\"name\":\"Synthetic Series\",\"poster_path\":\"/two.jpg\"}]}")]
    [InlineData("SYNTHETIC_SECRET_RESPONSE")]
    public void MissingAmbiguousOrUnavailableSeriesMetadataReturnsPlaceholder(string body)
    {
        var provider = new TmdbSeriesArtwork(Config) { Handler = () => new Handler(_ => Json(body)) };
        Assert.Null(provider.Lookup("Synthetic Series", default));
    }

    private sealed class SeriesLookup(string? path) : ISeriesArtworkLookup
    {
        public int Calls;
        public string? Lookup(string name, CancellationToken cancellation) { Calls++; Assert.Equal("Show", name); return path; }
    }

    [Theory]
    [InlineData("/SyntheticPoster.jpg")]
    [InlineData(null)]
    public async Task SeriesListAndIdentifiedSimulationGroupsShareArtworkProjection(string? path)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        var lookup = new SeriesLookup(path);
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISeriesArtworkLookup>(lookup)));
        using var client = await SeriesEndpointTests.Login(factory);
        var list = await client.GetFromJsonAsync<JsonElement>("/api/series");
        Assert.Equal(MediaArtwork.Url(path, 185), list.EnumerateArray().First().GetProperty("artwork_url").GetString());
        await RssSimulationTests.Token(client);
        const string feed = "<rss version='2.0'><channel><title>Synthetic</title><item><title>Show.S01E01.1080p</title><link>https://synthetic.invalid/one</link></item></channel></rss>";
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = feed, showTitles = true });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var entry = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0];
        Assert.Equal(MediaArtwork.Url(path), entry.GetProperty("artworkUrl").GetString());
        Assert.Equal(2, lookup.Calls);
    }

    [Theory]
    [InlineData(42, "/SyntheticMovie.jpg")]
    [InlineData(43, null)]
    public void MovieArtworkMustBelongToTheVerifiedIdAndIsCached(int responseId, string? expected)
    {
        int calls = 0;
        var provider = new TmdbSeriesArtwork(Config)
        {
            Handler = () => new Handler(request =>
            {
                calls++;
                Assert.Equal("/3/movie/42", request.RequestUri!.AbsolutePath);
                return Json(JsonSerializer.Serialize(new { id = responseId, poster_path = "/SyntheticMovie.jpg" }));
            })
        };
        Assert.Equal(expected, provider.Movie("42", default));
        Assert.Equal(expected, provider.Movie("42", default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void NoCredentialsNoNetworkAndSensitiveReleaseFragmentsAreWithheld()
    {
        var provider = new TmdbSeriesArtwork(new ConfigurationBuilder().Build()) { Handler = () => throw new Exception("Unexpected network") };
        Assert.Null(provider.Lookup("Synthetic Series", default));
        Assert.Equal("Synthetic.Movie.2026 [URL withheld] token=[withheld]", RssSimulations.ReleaseTitle("Synthetic.Movie.2026 https://secret.invalid/?passkey=SECRET token=SECRET"));
    }
}
