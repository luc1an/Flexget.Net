using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class SeriesMetadataArtworkTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Task.FromResult(reply(request));
    }
    private static IConfiguration Config(string? aliases = null, bool bearer = false) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { [bearer ? "FLEXGET_TMDB_READ_TOKEN" : "FLEXGET_TMDB_API_KEY"] = "SYNTHETIC_CREDENTIAL", ["FLEXGET_SERIES_METADATA_ALIASES"] = aliases }).Build();
    private static SeriesArtworkIdentity Identity(string name, params string[] aliases) => new("synthetic-source", 1, name, aliases);
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    private static object Show(long id, string name, string? poster = "/FixturePoster.jpg", string? original = null) =>
        new { id, name, original_name = original ?? name, poster_path = poster, first_air_date = "2021-01-01" };
    private static HttpResponseMessage Search(params object[] shows) => Json(new { page = 1, total_pages = 1, results = shows });

    [Theory]
    [InlineData("Orbit Garden", "Orbit: Garden")]
    [InlineData("Sun Vale", "Sun-Vale")]
    [InlineData("Ann Greys The Silent Key", "Ann Grey's The Silent Key")]
    [InlineData("Nightwatch Risen Again", "Nightwatch: Risen Again")]
    [InlineData("Quiver", "Quiver")]
    [InlineData("Paleline", "Paleline")]
    [InlineData("  ÉCLAIR—ＦＯＯ  ", "éclair: Foo")]
    [InlineData("Ann Greys The Silent Key", "Ann Grey’s The Silent Key")]
    public void DeterministicMetadataNormalizationHandlesAllReportedNames(string imported, string provider)
    {
        var artwork = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => Search(Show(42, provider))) };
        var result = artwork.Resolve(Identity(imported), default);
        Assert.Equal("identity_resolved", result.Status); Assert.Equal(42, result.TmdbId);
        Assert.Equal("https://image.tmdb.org/t/p/w185/FixturePoster.jpg", MediaArtwork.Url(result.PosterPath, 185));
    }

    [Theory]
    [InlineData("Quiver")]
    [InlineData("Paleline")]
    [InlineData("Nightwatch Risen Again")]
    public void MultipleRealIdentitiesRemainAmbiguousEvenIfOnlyOneHasAPoster(string name)
    {
        var title = name == "Nightwatch Risen Again" ? "Nightwatch: Risen Again" : name;
        var artwork = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => Search(Show(42, title), Show(43, title, null))) };
        var result = artwork.Resolve(Identity(name), default);
        Assert.Equal("ambiguous_match", result.Status); Assert.Null(result.TmdbId); Assert.Null(result.PosterPath);
    }

    [Fact]
    public void ImportedAlternateNameCanEstablishIdentityWithoutFuzzyMatching()
    {
        int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config())
        {
            Handler = () => new Handler(request =>
            {
                calls++;
                return request.RequestUri!.Query.Contains("The%20Silent%20Key", StringComparison.Ordinal) && !request.RequestUri.Query.Contains("Ann%20Greys", StringComparison.Ordinal)
                    ? Search(Show(42, "The Silent Key")) : Search();
            })
        };
        Assert.Equal("identity_resolved", artwork.Resolve(Identity("Ann Greys The Silent Key", "The Silent Key"), default).Status);
        Assert.Equal(2, calls);
        Assert.Equal("no_match", artwork.Resolve(Identity("Entirely Different"), default).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitAliasesVerifyIdTitleAndYearAndUseSharedAuthentication(bool bearer)
    {
        const string aliases = """{"Local Imported Name":{"tmdbId":42,"title":"The Silent Key","year":2021}}""";
        var artwork = new TmdbSeriesArtwork(Config(aliases, bearer))
        {
            Handler = () => new Handler(request =>
            {
                Assert.Equal("/3/tv/42", request.RequestUri!.AbsolutePath);
                if (bearer) { Assert.Equal("Bearer", request.Headers.Authorization!.Scheme); Assert.DoesNotContain("api_key", request.RequestUri.Query); }
                else { Assert.Null(request.Headers.Authorization); Assert.Contains("api_key=", request.RequestUri.Query); }
                return Json(Show(42, "The Silent Key"));
            })
        };
        Assert.Equal("identity_resolved", artwork.Resolve(Identity("Local Imported Name"), default).Status);
    }

    [Theory]
    [InlineData(43, "The Silent Key", 2021)]
    [InlineData(42, "Wrong Title", 2021)]
    [InlineData(42, "The Silent Key", 2022)]
    public void IncorrectExplicitAliasesCannotEstablishIdentity(int id, string title, int year)
    {
        var aliases = JsonSerializer.Serialize(new Dictionary<string, object> { ["Imported"] = new { tmdbId = 42, title = "The Silent Key", year = 2021 } });
        var artwork = new TmdbSeriesArtwork(Config(aliases)) { Handler = () => new Handler(_ => Json(new { id, name = title, first_air_date = year + "-01-01", poster_path = "/Wrong.jpg" })) };
        var result = artwork.Resolve(Identity("Imported"), default);
        Assert.Null(result.TmdbId); Assert.Null(result.PosterPath); Assert.Contains(result.Status, new[] { "no_match", "provider_error" });
    }

    [Fact]
    public void OriginalNameMatchesAndMissingPosterRetainsVerifiedId()
    {
        int calls = 0; var clock = new Clock();
        var artwork = new TmdbSeriesArtwork(Config(), clock)
        {
            Handler = () => new Handler(request =>
            {
                calls++;
                return calls == 1 ? Search(Show(42, "Localized", null, "Orbit: Garden")) : Json(Show(42, "Orbit: Garden"));
            })
        };
        Assert.Equal("missing_poster", artwork.Resolve(Identity("Orbit Garden"), default).Status);
        Assert.Equal(42, artwork.Resolve(Identity("Orbit Garden"), default).TmdbId); Assert.Equal(1, calls);
        clock.Now = clock.Now.AddMinutes(6);
        Assert.Equal("cached_identity", artwork.Resolve(Identity("Orbit Garden"), default).Status); Assert.Equal(2, calls);
    }

    [Fact]
    public void IdentityAndPosterTtlsUseDetailsThenSearchAndExplicitInvalidationResolvesAgain()
    {
        int searches = 0, details = 0; var clock = new Clock();
        var artwork = new TmdbSeriesArtwork(Config(), clock)
        {
            Handler = () => new Handler(request =>
            {
                if (request.RequestUri!.AbsolutePath.StartsWith("/3/search/", StringComparison.Ordinal)) { searches++; return Search(Show(42, "Quiver")); }
                details++; Assert.Equal("/3/tv/42", request.RequestUri.AbsolutePath); return Json(Show(42, "Quiver"));
            })
        };
        var identity = Identity("Quiver");
        Assert.Equal("identity_resolved", artwork.Resolve(identity, default).Status);
        Assert.Equal("cached_identity", artwork.Resolve(identity, default).Status); Assert.Equal(1, searches);
        clock.Now = clock.Now.AddMinutes(61);
        Assert.Equal("cached_identity", artwork.Resolve(identity, default).Status); Assert.Equal(1, details);
        clock.Now = clock.Now.AddHours(24);
        Assert.Equal("identity_resolved", artwork.Resolve(identity, default).Status); Assert.Equal(2, searches);
        artwork.Invalidate(identity);
        Assert.Equal("identity_resolved", artwork.Resolve(identity, default).Status); Assert.Equal(3, searches);
    }

    [Fact]
    public void CacheIsScopedToSourceRowAndAliasRevisionAndCanServeCachedRowsPastPageLimit()
    {
        int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => { calls++; return Search(Show(42, "Quiver")); }) };
        var identity = Identity("Quiver");
        artwork.Resolve(identity, default);
        Assert.Equal("cached_identity", artwork.Resolve(identity, default, false).Status);
        artwork.Resolve(identity with { SourceContext = "other-source" }, default);
        artwork.Resolve(identity with { SeriesId = 2 }, default);
        artwork.Resolve(identity with { AlternateNames = ["Known Alternate"] }, default);
        Assert.Equal(4, calls);
        Assert.Equal("timeout", artwork.Resolve(identity with { SeriesId = 3 }, default, false).Status); Assert.Equal(4, calls);
    }

    [Fact]
    public void FailureCacheExpiresAndMissingCredentialsOrUnsafeNamesNeverConnect()
    {
        int calls = 0; var clock = new Clock();
        var artwork = new TmdbSeriesArtwork(Config(), clock) { Handler = () => new Handler(_ => { calls++; return calls == 1 ? new(HttpStatusCode.ServiceUnavailable) : Search(Show(42, "Quiver")); }) };
        Assert.Equal("provider_error", artwork.Resolve(Identity("Quiver"), default).Status);
        Assert.Equal("provider_error", artwork.Resolve(Identity("Quiver"), default).Status); Assert.Equal(1, calls);
        clock.Now = clock.Now.AddMinutes(6);
        Assert.Equal("identity_resolved", artwork.Resolve(Identity("Quiver"), default).Status);
        Assert.Equal("no_match", artwork.Resolve(Identity("https://private.invalid/?passkey=PRIVATE"), default).Status); Assert.Equal(2, calls);
        var absent = new TmdbSeriesArtwork(new ConfigurationBuilder().Build()) { Handler = () => throw new Exception("Unexpected network") };
        Assert.Equal("missing_credentials", absent.Resolve(Identity("Quiver"), default).Status);
    }

    [Fact]
    public void DuplicatePageResultsAreDeduplicatedByTvIdButIncompleteSetsCannotVerifyIdentity()
    {
        int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config())
        {
            Handler = () => new Handler(_ =>
            {
                calls++; return Json(new { page = calls, total_pages = 2, results = new[] { Show(42, "Quiver", calls == 1 ? "/FixturePoster.jpg" : null) } });
            })
        };
        Assert.Equal("identity_resolved", artwork.Resolve(Identity("Quiver"), default).Status); Assert.Equal(2, calls);
        var tooMany = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => Json(new { total_pages = 4, results = new[] { Show(42, "Quiver") } })) };
        Assert.Equal("provider_error", tooMany.Resolve(Identity("Quiver"), default).Status);
    }

    [Fact]
    public void SeriesPageUsesAlreadyCachedArtworkBeyondItsTwentyAcquisitionSlots()
    {
        using var fixture = SeriesFixture.Create(21); int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config())
        {
            Handler = () => new Handler(request =>
            {
                Interlocked.Increment(ref calls);
                var query = request.RequestUri!.Query.Split('&').Single(part => part.TrimStart('?').StartsWith("query=", StringComparison.Ordinal));
                var name = Uri.UnescapeDataString(query[(query.IndexOf('=') + 1)..]);
                return Search(Show(42, name));
            })
        };
        var readerConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath }).Build();
        var reader = new SeriesReader(readerConfig, artwork: artwork);
        Assert.NotNull(reader.Get(21)!.ArtworkUrl);
        var rows = reader.List("all", perPage: 100).Items;
        Assert.Equal("cached_identity", rows.Single(row => row.Id is long id && id == 21).ArtworkStatus);
        Assert.All(rows, row => Assert.NotNull(row.ArtworkUrl)); Assert.Equal(21, calls);
    }

    [Fact]
    public async Task UnrelatedLookupsAreConcurrentAndIdenticalLookupsShareOneRequest()
    {
        using var bothEntered = new CountdownEvent(2);
        var artwork = new TmdbSeriesArtwork(Config())
        {
            Handler = () => new Handler(request =>
            {
                bothEntered.Signal(); Assert.True(bothEntered.Wait(TimeSpan.FromSeconds(2)));
                return Search(Show(42, request.RequestUri!.Query.Contains("Quiver", StringComparison.Ordinal) ? "Quiver" : "Paleline"));
            })
        };
        var results = await Task.WhenAll(Task.Factory.StartNew(() => artwork.Resolve(Identity("Quiver"), default), TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => artwork.Resolve(Identity("Paleline") with { SeriesId = 2 }, default), TaskCreationOptions.LongRunning));
        Assert.All(results, result => Assert.Equal("identity_resolved", result.Status));
        int calls = 0;
        var shared = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => { Interlocked.Increment(ref calls); return Search(Show(42, "Quiver")); }) };
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => shared.Resolve(Identity("Quiver"), default))));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("Nightwatch Risen Again", "Nightwatch: Risen Again", 2025, true)]
    [InlineData("Sun Vale", "The Bright Duke of Sun-Vale", 1990, false)]
    public void ImportedTraktHintRequiresNamedAssociationAndMatchingTitleBeforeTmdbVerification(string name, string cachedTitle, int year, bool useHint)
    {
        using var fixture = SeriesFixture.Create(1, db => SeriesFixture.Execute(db, """
            CREATE TABLE trakt_shows(id INTEGER PRIMARY KEY,title TEXT,year INTEGER,tmdb_id INTEGER);
            CREATE TABLE trakt_show_search_results(search TEXT,series_id INTEGER);
            """));
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE series SET name=@name WHERE id=1; INSERT INTO trakt_shows VALUES(999,@title,@year,42); INSERT INTO trakt_show_search_results VALUES(@name,999)";
            cmd.Parameters.AddWithValue("@name", name); cmd.Parameters.AddWithValue("@title", cachedTitle); cmd.Parameters.AddWithValue("@year", year); cmd.ExecuteNonQuery();
        }
        var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
        var identity = SeriesReader.ArtworkIdentities(fixture.DatabasePath, [(1, name)])[1];
        Assert.Equal(useHint, identity.ImportedMetadata is not null);
        var artwork = new TmdbSeriesArtwork(Config())
        {
            Handler = () => new Handler(request =>
            {
                Assert.Equal(useHint ? "/3/tv/42" : "/3/search/tv", request.RequestUri!.AbsolutePath);
                return useHint ? Json(new { id = 42, name = cachedTitle, first_air_date = year + "-01-01", poster_path = "/Correct.jpg" }) : Search(Show(43, "Sun-Vale"));
            })
        };
        var result = artwork.Resolve(identity, default);
        Assert.Equal("identity_resolved", result.Status); Assert.Equal(useHint ? 42 : 43, result.TmdbId);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }

    private sealed class OptionalArtwork(ISeriesArtworkLookup actual) : ISeriesArtworkLookup
    {
        public bool Enabled;
        public int Calls;
        public string? Lookup(string name, CancellationToken cancellation) => actual.Lookup(name, cancellation);
        public SeriesArtworkResolution Resolve(SeriesArtworkIdentity series, CancellationToken cancellation, bool allowNetwork = true)
        { Calls++; return Enabled ? actual.Resolve(series, cancellation, allowNetwork) : new("missing_credentials"); }
    }

    [Theory]
    [InlineData("identity_resolved")]
    [InlineData("ambiguous_match")]
    [InlineData("provider_error")]
    public async Task ArtworkOutcomesNeverChangeRssDecisionsAndHiddenTitlesDoNotLookup(string expected)
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        var provider = new TmdbSeriesArtwork(Config())
        {
            Handler = () => new Handler(_ => expected switch
            {
                "identity_resolved" => Search(Show(42, "Show")),
                "ambiguous_match" => Search(Show(42, "Show"), Show(43, "Show")),
                _ => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("SYNTHETIC_CREDENTIAL") }
            })
        };
        var optional = new OptionalArtwork(provider);
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISeriesArtworkLookup>(optional)));
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        async Task<JsonElement> Run(bool visible = true)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new
            {
                task = "fixture_task",
                showTitles = visible,
                simulationTime = "2026-11-14T12:00:00Z",
                rssXml = "<rss version='2.0'><channel><title>Synthetic</title><item><title>Show.S01E01.1080p</title><link>https://private.invalid/file?passkey=PRIVATE</link></item></channel></rss>"
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain("SYNTHETIC_CREDENTIAL", body); Assert.DoesNotContain("passkey", body);
            return JsonDocument.Parse(body).RootElement.GetProperty("entries")[0].Clone();
        }
        var absent = await Run(); optional.Enabled = true; var enriched = await Run();
        Assert.Equal(expected, enriched.GetProperty("artworkStatus").GetString());
        foreach (var field in new[] { "decision", "reason", "trace", "seriesIdentification", "subscription", "ranking" })
            Assert.Equal(absent.GetProperty(field).GetRawText(), enriched.GetProperty(field).GetRawText());
        Assert.Equal("accepted", enriched.GetProperty("decision").GetString());
        int calls = optional.Calls; await Run(false); Assert.Equal(calls, optional.Calls);
    }

    [Fact]
    public void TimeoutDiagnosticsAndCancellationAreDistinctAndCacheCapacityIsBounded()
    {
        int calls = 0;
        var timedOut = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => throw new OperationCanceledException()) };
        Assert.Equal("timeout", timedOut.Resolve(Identity("Quiver"), default).Status);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => timedOut.Resolve(Identity("Quiver"), canceled.Token));
        var bounded = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => { calls++; return Search(Show(42, "Quiver")); }) };
        for (int i = 0; i < 513; i++) bounded.Resolve(Identity("Quiver") with { SeriesId = i }, default);
        Assert.Equal(513, calls);
        Assert.Equal("timeout", bounded.Resolve(Identity("Quiver") with { SeriesId = 0 }, default, false).Status);
    }

    [Fact]
    public async Task PublicDiagnosticsAndCacheInvalidationAreAuthenticatedCsrfProtectedAndReadOnly()
    {
        using var fixture = new ApiFixture();
        var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)); int calls = 0;
        var artwork = new TmdbSeriesArtwork(Config()) { Handler = () => new Handler(_ => { calls++; return Search(Show(42, "Fixture Show")); }) };
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISeriesArtworkLookup>(artwork)));
        using var client = await SeriesEndpointTests.Login(factory);
        var first = await client.GetFromJsonAsync<JsonElement>("/api/series/1"); Assert.Equal("identity_resolved", first.GetProperty("artwork_status").GetString());
        string cached = await client.GetStringAsync("/api/series/1"); Assert.Contains("cached_identity", cached); Assert.DoesNotContain("SYNTHETIC_CREDENTIAL", cached); Assert.DoesNotContain("synthetic-source", cached); Assert.Equal(1, calls);
        using var anonymous = factory.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/series/1/artwork/invalidate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/series/1/artwork/invalidate", null)).StatusCode);
        await RssSimulationTests.Token(client); Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/series/1/artwork/invalidate", null)).StatusCode);
        Assert.Equal(1, calls); Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/series/999/artwork/invalidate", null)).StatusCode);
        await client.GetStringAsync("/api/series/1"); Assert.Equal(2, calls);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }
}
