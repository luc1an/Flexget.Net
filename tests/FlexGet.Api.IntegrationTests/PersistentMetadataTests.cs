using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class PersistentMetadataTests
{
    private sealed class Provider
    {
        public bool Ambiguous, Fail;
        public int Pages = 1;
        public ConcurrentQueue<string> Paths = new();
        public HttpResponseMessage Reply(HttpRequestMessage request)
        {
            Assert.Equal("api.themoviedb.org", request.RequestUri!.Host);
            Assert.DoesNotContain("PRIVATE", request.RequestUri.Query);
            Paths.Enqueue(request.RequestUri.AbsolutePath);
            if (Fail) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("SYNTHETIC_CREDENTIAL PRIVATE") };
            object Item(long id) => new
            {
                id,
                name = id == 43 ? "Alternate Show" : "Fixture Show",
                original_name = "Fixture Show",
                title = id == 43 ? "Alternate Movie" : "Synthetic Movie",
                original_title = "Synthetic Movie",
                first_air_date = "2021-01-01",
                release_date = "2026-01-01",
                overview = "Synthetic overview",
                poster_path = id == 43 ? "/OtherPoster.jpg" : "/SavedPoster.jpg",
                backdrop_path = "/SavedBackdrop.jpg",
                original_language = "en"
            };
            object result;
            if (request.RequestUri.AbsolutePath.Contains("search", StringComparison.Ordinal))
            {
                var items = Ambiguous ? new[] { Item(42), Item(44) } : new[] { Item(42) };
                result = new { page = int.Parse(QueryHelpers.ParseQuery(request.RequestUri.Query)["page"].ToString()), total_pages = Pages, results = items };
            }
            else if (request.RequestUri.AbsolutePath.Contains("/find/", StringComparison.Ordinal))
                result = new { movie_results = Ambiguous ? new[] { Item(42), Item(44) } : new[] { Item(42) } };
            else result = Item(long.Parse(request.RequestUri.Segments[^1]));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
    private sealed class Handler(Provider provider) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => Task.FromResult(provider.Reply(request));
    }
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory(ApiFixture fixture, Provider provider) => fixture.CreateFactory().WithWebHostBuilder(builder =>
        builder.ConfigureTestServices(services => services.AddSingleton<TmdbSeriesArtwork>(sp => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["FLEXGET_TMDB_API_KEY"] = "SYNTHETIC_CREDENTIAL" }).Build(), state: sp.GetRequiredService<NativeStateStore>())
        { Handler = () => new Handler(provider) })));
    private static async Task<JsonElement> Series(HttpClient client) => await client.GetFromJsonAsync<JsonElement>("/api/series/1");
    private static async Task<MetadataAssociation> Get(HttpClient client, string key) => (await client.GetFromJsonAsync<MetadataAssociation>("/api/metadata/" + key))!;
    private static async Task<MetadataAssociation> Select(HttpClient client, string key, long id, long version)
    {
        using var response = await client.PutAsJsonAsync("/api/metadata/" + key, new { tmdbId = id, version });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); return (await response.Content.ReadFromJsonAsync<MetadataAssociation>())!;
    }

    [Fact]
    public async Task CandidatesManualSelectionRestartAndRefreshUsePersistentIds()
    {
        using var fixture = new ApiFixture(); var provider = new Provider { Ambiguous = true };
        var legacy = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)); string key;
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var series = await Series(client); key = series.GetProperty("metadata").GetProperty("key").GetString()!;
            var existing = await Get(client, key); Assert.Null(existing.TmdbId); Assert.Equal("ambiguous_match", existing.Status);
            var candidates = await client.GetFromJsonAsync<TmdbCandidates>("/api/metadata/" + key + "/candidates?query=Fixture%20Show&page=1");
            Assert.Equal(2, candidates!.Items.Length); Assert.Equal("Synthetic overview", candidates.Items[0].Overview);
            Assert.Equal("https://image.tmdb.org/t/p/w185/SavedPoster.jpg", candidates.Items[0].PosterUrl);
            var saved = await Select(client, key, 43, existing.Version); Assert.Equal("manual", saved.Selection); Assert.Equal(43, saved.TmdbId);
            var again = await Series(client); Assert.Equal("https://image.tmdb.org/t/p/w185/OtherPoster.jpg", again.GetProperty("artwork_url").GetString());
            using var scope = factory.Services.CreateScope(); var state = scope.ServiceProvider.GetRequiredService<NativeStateStore>();
            var owner = await NativeStateTests.OwnerId(factory); Assert.Empty(state.Read(owner).Seen); Assert.Empty(state.Read(owner).Failures);
        }
        provider.Paths.Clear();
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var reloaded = await Series(client); Assert.Equal(key, reloaded.GetProperty("metadata").GetProperty("key").GetString());
            Assert.Empty(provider.Paths); var existing = await Get(client, key); Assert.Equal(43, existing.TmdbId);
            using var refreshed = await client.PostAsJsonAsync("/api/metadata/" + key + "/refresh", new { existing.Version });
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode); Assert.Equal("/3/tv/43", Assert.Single(provider.Paths));
            Assert.Equal("manual", (await Get(client, key)).Selection);
        }
        Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }

    [Fact]
    public async Task AutomaticExactMatchDoesNotOverwriteManualAndClearSuppressesRematching()
    {
        using var fixture = new ApiFixture(); var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var series = await Series(client); string key = series.GetProperty("metadata").GetProperty("key").GetString()!;
        var automatic = await Get(client, key); Assert.Equal("automatic", automatic.Selection); Assert.Equal(42, automatic.TmdbId);
        var manual = await Select(client, key, 43, automatic.Version);
        var actual = factory.Services.GetRequiredService<TmdbSeriesArtwork>(); var owner = await NativeStateTests.OwnerId(factory);
        Assert.Equal(43, actual.AutomaticMetadata(owner, key, default).TmdbId);
        using var clearRequest = new HttpRequestMessage(HttpMethod.Delete, "/api/metadata/" + key) { Content = JsonContent.Create(new { manual.Version }) };
        using var clearedResponse = await client.SendAsync(clearRequest); Assert.Equal(HttpStatusCode.OK, clearedResponse.StatusCode);
        var cleared = await Get(client, key); Assert.Null(cleared.TmdbId); Assert.Null(cleared.Information); Assert.Equal("cleared", cleared.Selection);
        int before = provider.Paths.Count; await Series(client); Assert.Equal(before, provider.Paths.Count);
        var changed = await Select(client, key, 42, cleared.Version); Assert.Equal(42, changed.TmdbId); Assert.Equal("manual", changed.Selection);
        using var stale = await client.PutAsJsonAsync("/api/metadata/" + key, new { tmdbId = 43, version = cleared.Version }); Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task TransientFailuresPreserveLastKnownInformationAndBulkWorkIsBounded()
    {
        using var fixture = new ApiFixture(); var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        string key = (await Series(client)).GetProperty("metadata").GetProperty("key").GetString()!;
        var before = await Get(client, key); provider.Fail = true;
        using var failure = await client.PostAsJsonAsync("/api/metadata/" + key + "/refresh", new { before.Version });
        Assert.Equal(HttpStatusCode.OK, failure.StatusCode); var after = await Get(client, key);
        Assert.Equal(before.Information, after.Information); Assert.Equal(before.TmdbId, after.TmdbId); Assert.Equal("provider_error", after.Status);
        string body = await failure.Content.ReadAsStringAsync(); Assert.DoesNotContain("SYNTHETIC_CREDENTIAL", body); Assert.DoesNotContain("PRIVATE", body);
        using var excessive = await client.PostAsJsonAsync("/api/metadata/refresh-missing", new { keys = Enumerable.Repeat(key, 21).ToArray() }); Assert.Equal(HttpStatusCode.BadRequest, excessive.StatusCode);
        using var bulk = await client.PostAsJsonAsync("/api/metadata/refresh-missing", new { keys = new[] { key } });
        Assert.Equal(HttpStatusCode.OK, bulk.StatusCode); Assert.Equal(1, (await bulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task AllOperationsRequireOwnerScopeAuthenticationCsrfAndValidInputs()
    {
        using var fixture = new ApiFixture(); var provider = new Provider { Ambiguous = true }; using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory);
        string key = (await Series(client)).GetProperty("metadata").GetProperty("key").GetString()!;
        using var anonymous = factory.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/metadata/" + key)).StatusCode);
        using var noCsrf = await client.PutAsJsonAsync("/api/metadata/" + key, new { tmdbId = 42, version = 0 }); Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        await RssSimulationTests.Token(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/metadata/invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/metadata/" + key + "/candidates?query=https%3A%2F%2Fprivate.invalid&page=1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/metadata/" + key + "/candidates?query=Show&page=4")).StatusCode);
        using var invalid = await client.PutAsJsonAsync("/api/metadata/" + key, new { tmdbId = -1, version = 0 }); Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var state = factory.Services.GetRequiredService<NativeStateStore>();
        string otherKey = state.RegisterMetadata("other-owner", new("movie", "scope", "imdb_id=tt1234567", "Other Movie", 2026)).Key;
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/metadata/" + otherKey)).StatusCode);
        using var otherPut = await client.PutAsJsonAsync("/api/metadata/" + otherKey, new { tmdbId = 42, version = 0 }); Assert.Equal(HttpStatusCode.NotFound, otherPut.StatusCode);
        using var otherBulk = await client.PostAsJsonAsync("/api/metadata/refresh-missing", new { keys = new[] { key, otherKey } }); Assert.Equal(HttpStatusCode.NotFound, otherBulk.StatusCode);
    }

    [Fact]
    public async Task MovieIdentityIsStableAcrossSimulationRunsAndSelectionsDoNotChangeDecisions()
    {
        using var fixture = new ApiFixture(); RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, "tasks: {fixture_task: {rss: 'https://synthetic.invalid/feed', seen: false, retry_failed: false, seen_movies: strict}}");
        var hash = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)); var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        async Task<JsonElement> Run(string suffix, bool prepend = false)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new
            {
                task = "fixture_task",
                showTitles = true,
                rssXml = "<rss version='2.0'><channel><title>Synthetic</title>" + (prepend ? "<item><title>Other.Movie.2026.1080p</title><link>https://private.invalid/PRIVATE-other</link><tmdb_id>99</tmdb_id></item>" : "") + "<item><title>Synthetic.Movie.2026.1080p</title><link>https://private.invalid/PRIVATE" + suffix + "</link><tmdb_id>42</tmdb_id></item></channel></rss>"
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries").EnumerateArray().Single(entry => entry.GetProperty("title").GetString() == "Synthetic.Movie.2026.1080p").Clone();
        }
        var first = await Run("one"); string key = first.GetProperty("metadata").GetProperty("key").GetString()!;
        var before = await Get(client, key); Assert.Equal("movie", before.Kind); var saved = await Select(client, key, 43, before.Version);
        var second = await Run("two"); Assert.Equal(key, second.GetProperty("metadata").GetProperty("key").GetString());
        Assert.Equal(saved.TmdbId, second.GetProperty("metadata").GetProperty("tmdbId").GetInt64());
        foreach (var field in new[] { "decision", "reason", "trace" }) Assert.Equal(first.GetProperty(field).GetRawText(), second.GetProperty(field).GetRawText());
        var reordered = await Run("three", true); Assert.Equal("E2", reordered.GetProperty("id").GetString());
        Assert.Equal(key, reordered.GetProperty("metadata").GetProperty("key").GetString());
        using var clearMovie = new HttpRequestMessage(HttpMethod.Delete, "/api/metadata/" + key) { Content = JsonContent.Create(new { saved.Version }) };
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(clearMovie)).StatusCode);
        var cleared = await Run("four"); Assert.Equal("cleared", cleared.GetProperty("metadata").GetProperty("selection").GetString()); Assert.Equal(JsonValueKind.Null, cleared.GetProperty("artworkUrl").ValueKind);
        Assert.DoesNotContain("E1", key); Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        Assert.Equal(MetadataTarget.Movie("Synthetic Movie", 2026, new Dictionary<string, string>())!.Key,
            MetadataTarget.Movie("Synthetic.Movie", 2026, new Dictionary<string, string>())!.Key);
    }

    [Fact]
    public async Task BulkResolvesMissingTargetsAndSearchPaginationIsBoundedWithoutPersistingAmbiguity()
    {
        using var fixture = new ApiFixture(); var provider = new Provider { Pages = 8 }; using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        string key = (await Series(client)).GetProperty("metadata").GetProperty("key").GetString()!;
        Assert.Null((await Get(client, key)).TmdbId);
        var page = await client.GetFromJsonAsync<TmdbCandidates>("/api/metadata/" + key + "/candidates?query=Fixture%20Show&page=3");
        Assert.False(page!.HasMore); Assert.Equal(8, page.TotalPages); Assert.Equal(3, page.Page);
        provider.Pages = 1;
        using var bulk = await client.PostAsJsonAsync("/api/metadata/refresh-missing", new { keys = new[] { key } });
        Assert.Equal(HttpStatusCode.OK, bulk.StatusCode);
        var result = await bulk.Content.ReadFromJsonAsync<JsonElement>(); Assert.Equal(1, result.GetProperty("updated").GetInt32());
        Assert.Equal(42, (await Get(client, key)).TmdbId);
    }

    [Fact]
    public void NativeSchemaIsAdditiveAndAStaleAutomaticWriteCannotReplaceManualMetadata()
    {
        using var fixture = new ApiFixture(); var path = Path.Combine(fixture.DirectoryPath, "state.sqlite");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_STATE_DB"] = path }).Build();
        var state = new NativeStateStore(config, TimeProvider.System);
        var target = state.RegisterMetadata("owner", new("tv", "library", "1:QUIVER", "Quiver"));
        var manual = new TmdbMedia(43, "tv", "Quiver", "Quiver", 2012, "https://image.tmdb.org/t/p/w185/Verified.jpg", "Synthetic");
        state.SaveMetadata("owner", target.Key, target.Version, manual, true);
        Assert.Throws<MetadataProblem>(() => state.SaveMetadata("owner", target.Key, target.Version, manual with { Id = 42 }, false));
        var restarted = new NativeStateStore(config, TimeProvider.System);
        Assert.Equal(43, restarted.Metadata("owner", target.Key)!.TmdbId);
        Assert.Null(restarted.Metadata("other", target.Key));
        Assert.Empty(restarted.Read("owner").Seen); Assert.Empty(restarted.Read("owner").Failures);
    }

    [Fact]
    public void MigrationPreservesAnExistingPreMetadataNativeStateDatabase()
    {
        using var fixture = new ApiFixture(); var path = Path.Combine(fixture.DirectoryPath, "old-state.sqlite");
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE native_seen(owner TEXT,field TEXT,value TEXT,task TEXT,added TEXT,updated TEXT,receipt_id TEXT,entry_id TEXT,info_hash TEXT,PRIMARY KEY(owner,field,value));
                INSERT INTO native_seen VALUES('owner','title','Synthetic existing release','fixture','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z','receipt','E1',NULL);
                """;
            command.ExecuteNonQuery();
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_STATE_DB"] = path }).Build();
        var state = new NativeStateStore(configuration, TimeProvider.System);
        Assert.Equal("Synthetic existing release", Assert.Single(state.Read("owner").Seen).Value);
        state.RegisterMetadata("owner", new("tv", "library", "1:SHOW", "Show"));
        var restarted = new NativeStateStore(configuration, TimeProvider.System);
        Assert.Equal("Synthetic existing release", Assert.Single(restarted.Read("owner").Seen).Value);
    }

    [Fact]
    public async Task KnownMovieIdentifiersAreVerifiedWithoutSearchingTitles()
    {
        using var fixture = new ApiFixture(); var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory);
        var owner = await NativeStateTests.OwnerId(factory);
        var state = factory.Services.GetRequiredService<NativeStateStore>();
        var actual = factory.Services.GetRequiredService<TmdbSeriesArtwork>();
        foreach (var field in new[] { "imdb_id", "tmdb_id" })
        {
            var target = MetadataTarget.Movie("Different imported title", null, new Dictionary<string, string> { [field] = field == "imdb_id" ? "tt1234567" : "42" })!;
            var registered = state.RegisterMetadata(owner, target);
            var saved = actual.AutomaticMetadata(owner, registered.Key, default);
            Assert.Equal(42, saved.TmdbId); Assert.Equal("automatic", saved.Selection);
        }
        Assert.Contains("/3/find/tt1234567", provider.Paths);
        Assert.DoesNotContain(provider.Paths, path => path.Contains("search", StringComparison.Ordinal));
        provider.Ambiguous = true;
        var ambiguous = state.RegisterMetadata(owner, MetadataTarget.Movie("Another title", null, new Dictionary<string, string> { ["imdb_id"] = "tt7654321" })!);
        var unresolved = actual.AutomaticMetadata(owner, ambiguous.Key, default);
        Assert.Null(unresolved.TmdbId); Assert.Equal("ambiguous_match", unresolved.Status);
    }

    [Fact]
    public async Task SeriesBackdropUsesOnlyTheOwnedVerifiedIdentityAndKeepsMetadataUnchanged()
    {
        using var fixture = new ApiFixture(); var provider = new Provider();
        using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory);
        using var scope = factory.Services.CreateScope();
        var state = scope.ServiceProvider.GetRequiredService<NativeStateStore>();
        var owner = await NativeStateTests.OwnerId(factory);
        var target = new MetadataTarget("tv", "backdrop-fixture", "1", "Fixture Show");
        var metadata = state.RegisterMetadata(owner, target);
        var route = "/api/metadata/" + metadata.Key + "/backdrop";
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
        Assert.Null((await client.GetFromJsonAsync<JsonElement>(route)).GetProperty("url").GetString());
        Assert.Empty(provider.Paths);
        // Pre-upgrade JSON bodies do not contain a backdrop: fetch that already-known ID only.
        Assert.Null(JsonSerializer.Deserialize<TmdbMedia>("""{"Id":42,"Kind":"tv","Title":"Fixture Show","PosterUrl":null,"Overview":""}""")!.BackdropUrl);
        var saved = state.SaveMetadata(owner, metadata.Key, metadata.Version,
            new TmdbMedia(42, "tv", "Fixture Show", null, 2021, "https://image.tmdb.org/t/p/w185/SavedPoster.jpg", ""), true);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/SavedBackdrop.jpg",
            (await client.GetFromJsonAsync<JsonElement>(route)).GetProperty("url").GetString());
        Assert.Equal("/3/tv/42", Assert.Single(provider.Paths));
        Assert.Equal(saved, state.Metadata(owner, metadata.Key));
        provider.Paths.Clear();
        var cached = state.SaveMetadata(owner, metadata.Key, saved.Version,
            saved.Information! with { BackdropUrl = "https://image.tmdb.org/t/p/w1280/SavedBackdrop.jpg" }, true);
        Assert.NotNull((await client.GetFromJsonAsync<JsonElement>(route)).GetProperty("url").GetString());
        Assert.Empty(provider.Paths);
        state.ClearMetadata(owner, metadata.Key, cached.Version);
        Assert.Null((await client.GetFromJsonAsync<JsonElement>(route)).GetProperty("url").GetString());
        var foreign = state.RegisterMetadata("another-owner", target with { Identity = "2" });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/metadata/" + foreign.Key + "/backdrop")).StatusCode);
        Assert.Empty(provider.Paths);
    }

    [Fact]
    public void SeriesSourcesAreSeparatedAndExplicitLibraryScopeSupportsNewSnapshots()
    {
        using var first = new ApiFixture(); using var second = new ApiFixture();
        var config = new ConfigurationBuilder().Build();
        Assert.NotEqual(SeriesArtworkIdentity.PersistentScope(first.DatabasePath, config), SeriesArtworkIdentity.PersistentScope(second.DatabasePath, config));
        var stable = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_METADATA_SOURCE_SCOPE"] = "synthetic-library" }).Build();
        Assert.Equal(SeriesArtworkIdentity.PersistentScope(first.DatabasePath, stable), SeriesArtworkIdentity.PersistentScope(second.DatabasePath, stable));
        Assert.NotEqual(new MetadataTarget("tv", "library-one", "1:QUIVER", "Quiver").Key, new MetadataTarget("tv", "library-two", "1:QUIVER", "Quiver").Key);
    }
}
