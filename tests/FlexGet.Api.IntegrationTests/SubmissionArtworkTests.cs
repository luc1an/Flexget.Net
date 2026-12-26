using System.Net;
using System.Net.Http.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class SubmissionArtworkTests
{
    private const string Id = "exec-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Path = "/api/execution/history/" + Id;
    private static ExecutionRecord Record() => new(Id, "Synthetic task", "src-aaaaaaaaaaaaaaaa", "execute", "completed",
        DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow,
        [new("E1", "Synthetic Show S01E01", "accepted", "submitted", "transmission-confirmed"),
         new("E2", "Synthetic Movie 2026", "accepted", "submitted", "transmission-confirmed")]);

    private sealed class Provider : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("api.themoviedb.org", request.RequestUri!.Host);
            long id = long.Parse(request.RequestUri.Segments[^1]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                id, name = "Synthetic Show", title = "Synthetic Movie", first_air_date = "2021-01-01", release_date = "2026-01-01",
                poster_path = "/SavedPoster.jpg", overview = "Synthetic overview"
            }) });
        }
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory(ApiFixture fixture, Provider provider) =>
        fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<TmdbSeriesArtwork>(sp => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["FLEXGET_TMDB_API_KEY"] = "SYNTHETIC_CREDENTIAL"
            }).Build(), state: sp.GetRequiredService<NativeStateStore>()) { Handler = () => new Forward(provider) })));
    private sealed class Forward(Provider provider) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new HttpMessageInvoker(provider, disposeHandler: false).SendAsync(request, token);
    }

    [Fact]
    public async Task ArtworkPersistsWithoutChangingReceiptsOrSearchingOnReads()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider(); string key;
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var owner = await NativeStateTests.OwnerId(factory);
            var history = factory.Services.GetRequiredService<IExecutionHistoryStore>(); history.Save(owner, Record());
            var before = history.Get(owner, Id)!;
            using var prepared = await client.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind = "tv" });
            Assert.Equal(HttpStatusCode.OK, prepared.StatusCode);
            var target = (await prepared.Content.ReadFromJsonAsync<MetadataAssociation>())!; key = target.Key;
            Assert.Equal(0, provider.Calls);
            using var selected = await client.PutAsJsonAsync("/api/metadata/" + key, new { tmdbId = 42, target.Version });
            Assert.Equal(HttpStatusCode.OK, selected.StatusCode); Assert.Equal(1, provider.Calls);
            var actual = (await client.GetFromJsonAsync<ExecutionRecord>(Path))!;
            Assert.Equal(42, actual.Entries[0].Metadata!.TmdbId);
            Assert.Equal("tv", actual.Entries[0].MetadataKind);
            Assert.Equal("https://image.tmdb.org/t/p/w185/SavedPoster.jpg", actual.Entries[0].Metadata!.PosterUrl);
            Assert.Null(actual.Entries[1].Metadata);
            var list = (await client.GetFromJsonAsync<ExecutionRecord[]>("/api/execution/history"))!;
            Assert.Equal(key, Assert.Single(list).Entries[0].Metadata!.Key);
            Assert.Equal(1, provider.Calls);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before), System.Text.Json.JsonSerializer.Serialize(history.Get(owner, Id)));
            var state = factory.Services.GetRequiredService<NativeStateStore>();
            Assert.Empty(state.Read(owner).Seen); Assert.Empty(state.Read(owner).Failures);
        }
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory);
            var actual = (await client.GetFromJsonAsync<ExecutionRecord>(Path))!;
            Assert.Equal(key, actual.Entries[0].Metadata!.Key); Assert.Equal(42, actual.Entries[0].Metadata!.TmdbId);
            Assert.Equal(1, provider.Calls);
        }
    }

    [Fact]
    public async Task RegistrationRequiresOwnerAuthenticationCsrfAndValidExistingEntry()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory);
        var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        history.Save("someone-else", Record());
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind = "tv" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind = "tv" })).StatusCode);
        await RssSimulationTests.Token(client);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind = "tv" })).StatusCode);
        history.Remove("someone-else", Id);
        history.Save(await NativeStateTests.OwnerId(factory), Record() with { Id = "exec-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" });
        const string ownedPath = "/api/execution/history/exec-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(ownedPath + "/entries/E3/artwork", new { kind = "tv" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(ownedPath + "/entries/E1/artwork", new { kind = "other" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(ownedPath + "/entries/E1/artwork", new { kind = "movie", key = "untrusted" })).StatusCode);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task ClearAndTypeSwitchRetainIndependentAssociationsAndSafetyRecords()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var owner = await NativeStateTests.OwnerId(factory); var history = factory.Services.GetRequiredService<IExecutionHistoryStore>(); history.Save(owner, Record());
        async Task<MetadataAssociation> Prepare(string kind) => (await (await client.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
        var tv = await Prepare("tv");
        var saved = (await (await client.PutAsJsonAsync("/api/metadata/" + tv.Key, new { tmdbId = 42, tv.Version })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
        using var clear = new HttpRequestMessage(HttpMethod.Delete, "/api/metadata/" + tv.Key) { Content = JsonContent.Create(new { saved.Version }) };
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(clear)).StatusCode);
        Assert.Equal("cleared", (await client.GetFromJsonAsync<ExecutionRecord>(Path))!.Entries[0].Metadata!.Selection);
        var movie = await Prepare("movie"); Assert.NotEqual(tv.Key, movie.Key);
        var again = await Prepare("tv"); Assert.Equal(tv.Key, again.Key); Assert.Equal("cleared", again.Selection);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Path)).StatusCode);
        Assert.NotNull(history.Receipt(owner, Id));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind = "tv" })).StatusCode);
    }

    private static ExecutionRecord Episode(char id, string name, int season, int episode) => Record() with
    {
        Id = "exec-" + new string(id, 32),
        Entries = [new("E1", name, "accepted", "submitted", "transmission-confirmed", Manual:
            new("SeriesEpisode", "SeriesEpisode", name, name, season, episode, null, "1080p", "high", "native-series-parser-match", "Series", false, "torrent-metadata"))]
    };

    [Fact]
    public async Task OneMatchCoversPastFutureAndDifferentSeasonEpisodesAndClearIsShared()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var owner = await NativeStateTests.OwnerId(factory); var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        history.Save(owner, Episode('a', "War 2026", 1, 4)); history.Save(owner, Episode('b', "War 2026", 1, 3));
        var target = (await (await client.PostAsJsonAsync(Path + "/entries/E1/artwork", new { kind = "tv" })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
        var selected = (await (await client.PutAsJsonAsync("/api/metadata/" + target.Key, new { tmdbId = 42, target.Version })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
        // A new episode needs no preparation request or provider search to inherit the match.
        history.Save(owner, Episode('c', "war  2026", 2, 1));
        var pack = Episode('d', "War 2026", 3, 1);
        history.Save(owner, pack with { Entries = [pack.Entries[0] with { Manual = pack.Entries[0].Manual! with { SelectedKind = "SeriesSeasonPack", Episode = null } }] });
        var records = (await client.GetFromJsonAsync<ExecutionRecord[]>("/api/execution/history"))!;
        Assert.Equal(4, records.Length);
        Assert.All(records, record => { Assert.Equal(target.Key, record.Entries[0].Metadata!.Key); Assert.Equal(42, record.Entries[0].Metadata!.TmdbId); });
        // The selected receipt may fall outside the recent fifty; a direct history read still inherits.
        for (int index = 0; index < 51; index++) history.Save(owner, Record() with { Id = "exec-" + index.ToString("x32") });
        Assert.Equal(42, (await client.GetFromJsonAsync<ExecutionRecord>("/api/execution/history/" + Episode('b', "War 2026", 1, 3).Id))!.Entries[0].Metadata!.TmdbId);
        using var clear = new HttpRequestMessage(HttpMethod.Delete, "/api/metadata/" + target.Key) { Content = JsonContent.Create(new { selected.Version }) };
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(clear)).StatusCode);
        foreach (char id in new[] { 'a', 'b', 'c', 'd' })
        {
            var cleared = (await client.GetFromJsonAsync<ExecutionRecord>("/api/execution/history/exec-" + new string(id, 32)))!.Entries[0].Metadata!;
            Assert.Equal("cleared", cleared.Selection); Assert.Null(cleared.PosterUrl);
        }
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task ExistingEpisodeArtworkIsAdoptedOnRestartWithoutMixingMoviesRemakesOrOwners()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider(); string key;
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory);
            var owner = await NativeStateTests.OwnerId(factory); var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            history.Save(owner, Episode('a', "War 2026", 1, 4)); history.Save(owner, Episode('b', "War 2026", 1, 3));
            history.Save(owner, Episode('c', "War 1984", 1, 1));
            history.Save(owner, Record() with { Id = "exec-" + new string('d', 32), Entries = [new("E1", "War.2026.S02E01.1080p.WEB", "accepted", "submitted", "transmission-confirmed")] });
            var movie = Episode('e', "War 2026", 1, 1);
            history.Save(owner, movie with { Entries = [movie.Entries[0] with { Manual = movie.Entries[0].Manual! with { SelectedKind = "Movie", Series = null, Year = 2026 } }] });
            history.Save("other-owner", Episode('f', "War 2026", 1, 1));
            var state = factory.Services.GetRequiredService<NativeStateStore>();
            var old = state.RegisterMetadata(owner, new("tv", "submission:" + Id, "E1:tv", "War 2026")); key = old.Key;
            state.SetSubmissionArtwork(owner, Id, "E1", key);
            state.SaveMetadata(owner, key, old.Version, new(42, "tv", "War", null, 2026, "https://image.tmdb.org/t/p/w185/SavedPoster.jpg", "Synthetic"), true);
        }
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            foreach (char id in new[] { 'a', 'b', 'd' })
                Assert.Equal(key, (await client.GetFromJsonAsync<ExecutionRecord>("/api/execution/history/exec-" + new string(id, 32)))!.Entries[0].Metadata!.Key);
            foreach (char id in new[] { 'c', 'e' })
                Assert.Null((await client.GetFromJsonAsync<ExecutionRecord>("/api/execution/history/exec-" + new string(id, 32)))!.Entries[0].Metadata);
            var state = factory.Services.GetRequiredService<NativeStateStore>(); Assert.Empty(state.SubmissionSeriesArtworkForOwner("other-owner"));
            var again = (await (await client.PostAsJsonAsync("/api/execution/history/exec-" + new string('b', 32) + "/entries/E1/artwork", new { kind = "tv" })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
            Assert.Equal(key, again.Key); Assert.Equal(42, again.TmdbId);
            Assert.Equal(0, provider.Calls);
        }
    }

    [Fact]
    public async Task ExplicitMovieArtworkDoesNotInheritATvMatch()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider(); using var factory = Factory(fixture, provider);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var owner = await NativeStateTests.OwnerId(factory); var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        history.Save(owner, Episode('a', "War 2026", 1, 4)); history.Save(owner, Episode('b', "War 2026", 1, 3));
        async Task<MetadataAssociation> Prepare(char id, string kind) => (await (await client.PostAsJsonAsync("/api/execution/history/exec-" + new string(id, 32) + "/entries/E1/artwork", new { kind })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
        var tv = await Prepare('a', "tv"); await client.PutAsJsonAsync("/api/metadata/" + tv.Key, new { tmdbId = 42, tv.Version });
        var movie = await Prepare('b', "movie"); await client.PutAsJsonAsync("/api/metadata/" + movie.Key, new { tmdbId = 43, movie.Version });
        Assert.Equal(43, (await client.GetFromJsonAsync<ExecutionRecord>("/api/execution/history/exec-" + new string('b', 32)))!.Entries[0].Metadata!.TmdbId);
        Assert.Equal(42, (await client.GetFromJsonAsync<ExecutionRecord>(Path))!.Entries[0].Metadata!.TmdbId);
    }

    [Fact]
    public async Task ConflictingLegacyMatchesAreNotGuessedAndAnExplicitNewChoiceResolvesTheSeries()
    {
        using var fixture = new ApiFixture(); using var provider = new Provider();
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory);
            var owner = await NativeStateTests.OwnerId(factory); var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var state = factory.Services.GetRequiredService<NativeStateStore>();
            foreach (var (id, tmdb) in new[] { ('a', 42), ('b', 43) })
            {
                var episode = Episode(id, "War 2026", 1, 1); history.Save(owner, episode);
                var old = state.RegisterMetadata(owner, new("tv", "submission:" + episode.Id, "E1:tv", "War 2026"));
                state.SetSubmissionArtwork(owner, episode.Id, "E1", old.Key);
                state.SaveMetadata(owner, old.Key, 0, new(tmdb, "tv", "War", null, 2026, null, "Synthetic"), true);
            }
            history.Save(owner, Episode('c', "War 2026", 2, 1));
        }
        using (var factory = Factory(fixture, provider))
        {
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            async Task<MetadataReference?> Read(char id) => (await client.GetFromJsonAsync<ExecutionRecord>("/api/execution/history/exec-" + new string(id, 32)))!.Entries[0].Metadata;
            Assert.Equal(42, (await Read('a'))!.TmdbId); Assert.Equal(43, (await Read('b'))!.TmdbId); Assert.Null(await Read('c'));
            var target = (await (await client.PostAsJsonAsync("/api/execution/history/exec-" + new string('c', 32) + "/entries/E1/artwork", new { kind = "tv" })).Content.ReadFromJsonAsync<MetadataAssociation>())!;
            // Merely opening the editor must not discard an older explicit match.
            Assert.Equal(42, (await Read('a'))!.TmdbId);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/metadata/" + target.Key, new { tmdbId = 44, target.Version })).StatusCode);
            foreach (char id in new[] { 'a', 'b', 'c' }) Assert.Equal(44, (await Read(id))!.TmdbId);
        }
    }
}
