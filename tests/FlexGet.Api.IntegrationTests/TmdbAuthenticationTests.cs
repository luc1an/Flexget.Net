using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class TmdbAuthenticationTests
{
    private const string Token = "SYNTHETIC_READ_TOKEN";
    private const string Key = "SYNTHETIC_API_KEY";
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Task.FromResult(reply(request));
    }
    private static IConfiguration Config(string? token, string? key) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { ["FLEXGET_TMDB_READ_TOKEN"] = token, ["FLEXGET_TMDB_API_KEY"] = key }).Build();
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private const string Tv = """{"page":1,"total_pages":1,"results":[{"id":42,"name":"Synthetic Series","poster_path":"/SeriesPoster.jpg"}]}""";

    [Theory]
    [InlineData(Token, null)]
    [InlineData(null, Key)]
    [InlineData(Token, Key)]
    [InlineData(" ", Key)]
    public void EveryProviderUsesSharedAuthenticationAndGeneratesCredentialFreeArtwork(string? token, string? key)
    {
        var config = Config(token, key);
        int calls = 0;
        HttpResponseMessage Reply(HttpRequestMessage request)
        {
            calls++;
            Assert.Equal("api.themoviedb.org", request.RequestUri!.Host);
            Assert.Equal("https", request.RequestUri.Scheme);
            if (!string.IsNullOrWhiteSpace(token))
            {
                Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
                Assert.Equal(Token, request.Headers.Authorization.Parameter);
                Assert.DoesNotContain("api_key", request.RequestUri.Query);
            }
            else
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Contains("api_key=" + Key, request.RequestUri.Query);
            }
            return request.RequestUri.AbsolutePath switch
            {
                "/3/search/movie" => Json("""{"total_pages":1,"results":[{"id":42,"title":"Synthetic Movie","original_title":"Synthetic Movie","release_date":"2026-01-01","poster_path":"/MoviePoster.jpg"}]}"""),
                "/3/movie/42/external_ids" => Json("""{"id":42,"imdb_id":"tt1234567"}"""),
                "/3/movie/42" => Json("""{"id":42,"poster_path":"/MoviePoster.jpg"}"""),
                _ => Json(Tv)
            };
        }
        var movie = new TmdbMovieLookup(config) { Handler = () => new Handler(Reply) }.Lookup("Synthetic Movie", 2026, default);
        var artwork = new TmdbSeriesArtwork(config) { Handler = () => new Handler(Reply) };
        Assert.Equal("tmdb-match", movie.Status);
        Assert.Equal("https://image.tmdb.org/t/p/w92/MoviePoster.jpg", MediaArtwork.Url(movie.PosterPath));
        Assert.Equal("https://image.tmdb.org/t/p/w92/MoviePoster.jpg", MediaArtwork.Url(artwork.Movie("42", default)));
        Assert.Equal("https://image.tmdb.org/t/p/w185/SeriesPoster.jpg", MediaArtwork.Url(artwork.Lookup("Synthetic Series", default), 185));
        artwork.Lookup("Synthetic Series", default); artwork.Movie("42", default);
        Assert.Equal(4, calls);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(movie));
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(movie));
        Assert.DoesNotContain(Key, TmdbJson.Authentication(config)!.ToString());
    }

    [Theory]
    [InlineData(null, null, "lookup-not-configured")]
    [InlineData("", " ", "lookup-not-configured")]
    [InlineData("bad\nvalue", Key, "lookup-configuration-invalid")]
    [InlineData(null, "bad\rvalue", "lookup-configuration-invalid")]
    public void MissingOrMalformedCredentialsNeverConnectOrFallThrough(string? token, string? key, string expected)
    {
        var config = Config(token, key);
        var movie = new TmdbMovieLookup(config) { Handler = () => throw new Exception("Unexpected network") };
        var artwork = new TmdbSeriesArtwork(config) { Handler = () => throw new Exception("Unexpected network") };
        Assert.Equal(expected, movie.Lookup("Synthetic Movie", 2026, default).Status);
        Assert.Null(artwork.Lookup("Synthetic Series", default)); Assert.Null(artwork.Movie("42", default));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(302)]
    [InlineData(500)]
    public void ProviderErrorsNeverExposeCredentialOrResponseBody(int status)
    {
        var config = Config(null, Key);
        HttpResponseMessage Reply(HttpRequestMessage _) => new((HttpStatusCode)status) { Content = new StringContent(Key + Token) };
        var movie = new TmdbMovieLookup(config) { Handler = () => new Handler(Reply) }.Lookup("Synthetic Movie", 2026, default);
        var artwork = new TmdbSeriesArtwork(config) { Handler = () => new Handler(Reply) };
        Assert.Equal("lookup-unavailable", movie.Status);
        Assert.Null(artwork.Lookup("Synthetic Series", default)); Assert.Null(artwork.Movie("42", default));
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(movie)); Assert.DoesNotContain(Token, JsonSerializer.Serialize(movie));
    }

    [Theory]
    [InlineData(false, "/SeriesPoster.jpg")]
    [InlineData(true, null)]
    public void CompleteBoundedTvPagesMustHaveOnlyOneExactMatch(bool duplicate, string? expected)
    {
        int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config(null, Key))
        {
            Handler = () => new Handler(request =>
            {
                calls++;
                if (calls == 1) return Json(duplicate
                ? """{"page":1,"total_pages":2,"results":[{"id":42,"name":"Synthetic Series","poster_path":"/SeriesPoster.jpg"}]}"""
                : """{"page":1,"total_pages":2,"results":[{"id":7,"name":"Unrelated","original_name":"Unrelated"}]}""");
                Assert.Contains("page=2", request.RequestUri!.Query);
                return Json(duplicate
                    ? """{"page":2,"total_pages":2,"results":[{"id":43,"name":"Synthetic Series","poster_path":"/Other.jpg"}]}"""
                    : """{"page":2,"total_pages":2,"results":[{"id":42,"name":"Synthetic Series","poster_path":"/SeriesPoster.jpg"}]}""");
            })
        };
        Assert.Equal(expected, artwork.Lookup("Synthetic Series", default)); Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(2, 2)]
    public void OversizedOrIncompleteTvPagesNeverGuess(int total, int expectedCalls)
    {
        int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config(null, Key))
        {
            Handler = () => new Handler(_ =>
            {
                calls++;
                if (calls == 2) return new(HttpStatusCode.ServiceUnavailable);
                return Json(JsonSerializer.Serialize(new { page = 1, total_pages = total, results = new[] { new { id = 42, name = "Synthetic Series", poster_path = "/SeriesPoster.jpg" } } }));
            })
        };
        Assert.Null(artwork.Lookup("Synthetic Series", default)); Assert.Equal(expectedCalls, calls);
    }

    [Fact]
    public void QueryCredentialsAreEncodedAndResponseLimitsRemainGraceful()
    {
        var credential = TmdbJson.Authentication(Config(null, "synthetic&extra=1"))!;
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("?api_key=synthetic%26extra%3D1", request.RequestUri!.Query);
            return Json("{}");
        }));
        using var result = TmdbJson.Get(client, credential, "movie/42", default);
        var artwork = new TmdbSeriesArtwork(Config(null, Key))
        {
            Handler = () => new Handler(_ =>
            {
                var response = Json("{}"); response.Content.Headers.ContentLength = 262145; return response;
            })
        };
        Assert.Null(artwork.Lookup("Synthetic Series", default));
        Assert.Null(artwork.Movie("42", default));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    public async Task PublicMovieSimulationNeverExposesApiCredentials(int status)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, "tasks: {fixture_task: {rss: 'https://synthetic.invalid/feed', seen: false, retry_failed: false, seen_movies: strict}}");
        var movie = new TmdbMovieLookup(Config(null, Key))
        {
            Handler = () => new Handler(request =>
            {
                if (status != 200) return new((HttpStatusCode)status) { Content = new StringContent(Key + Token) };
                return request.RequestUri!.AbsolutePath.EndsWith("external_ids", StringComparison.Ordinal)
                    ? Json("""{"id":42,"imdb_id":"tt1234567"}""")
                    : Json("""{"total_pages":1,"results":[{"id":42,"title":"Synthetic Movie","original_title":"Synthetic Movie","release_date":"2026-01-01","poster_path":"/MoviePoster.jpg"}]}""");
            })
        };
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IMovieMetadataLookup>(movie)));
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        using var response = await client.PostAsJsonAsync("/api/simulation/run", new
        {
            task = "fixture_task",
            showTitles = true,
            rssXml = "<rss version='2.0'><channel><title>Synthetic</title><item><title>Synthetic.Movie.2026.1080p</title><link>https://synthetic.invalid/movie</link></item></channel></rss>"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Key, body); Assert.DoesNotContain(Token, body); Assert.DoesNotContain("api_key", body);
        if (status == 200) Assert.Contains("https://image.tmdb.org/t/p/w92/MoviePoster.jpg", body);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    public async Task PublicSeriesResponsesNeverContainApiKeyOrProviderErrors(int status)
    {
        using var fixture = new ApiFixture();
        var artwork = new TmdbSeriesArtwork(Config(null, Key))
        {
            Handler = () => new Handler(_ => status == 200
            ? Json("""{"total_pages":1,"results":[{"id":42,"name":"Fixture Show","poster_path":"/SeriesPoster.jpg"}]}""")
            : new((HttpStatusCode)status) { Content = new StringContent(Key + Token) })
        };
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISeriesArtworkLookup>(artwork)));
        using var client = await SeriesEndpointTests.Login(factory);
        string body = await client.GetStringAsync("/api/series");
        Assert.DoesNotContain(Key, body); Assert.DoesNotContain(Token, body); Assert.DoesNotContain("api_key", body);
        if (status == 200) Assert.Contains("https://image.tmdb.org/t/p/w185/SeriesPoster.jpg", body);
    }
}
