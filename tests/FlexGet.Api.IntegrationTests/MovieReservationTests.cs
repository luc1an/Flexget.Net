using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class MovieReservationTests
{
    private const string Config = """
        tasks:
          fixture_task:
            rss: https://fixture.invalid/feed
            transmission: true
            seen: false
            retry_failed: false
            seen_movies: strict
            crossmatch:
              from: [{imdb_watchlist: {user_id: ur1234567, list: watchlist, type: movies}}]
              fields: [imdb_id]
              action: accept
        """;
    private const string Xml = "<rss version='2.0'><channel><item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/movie</link><imdb_id>tt1234567</imdb_id><tmdb_id>42</tmdb_id></item></channel></rss>";
    private sealed class Watchlist : IImdbWatchlistSource
    {
        public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
            new(new HashSet<string> { "tt1234567" });
    }
    private static string MovieKey(IExecutionHistoryStore history, TransmissionSubmissionService submissions, IConfiguration configuration, string field, string value) =>
        history.Identity(submissions.Endpoint(TransmissionSettings.Read(configuration)) + ":movie:" + field + ":" + value);

    [Fact]
    public async Task OldTmdbOnlyUncertainReservationBlocksDualIdCandidateAfterRestart()
    {
        using var fixture = new ApiFixture(); NativeStateTests.Seed(fixture, Config);
        var legacy = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); rpc.FailAfterAdd = true;
        string owner, receiptId = "exec-" + new string('a', 32), tmdbKey;
        using (var first = NativeStateTests.Factory(fixture, rpc, new(Xml), new("Different.Movie.mkv"), new Watchlist()))
        {
            using var client = await SeriesEndpointTests.Login(first);
            owner = await NativeStateTests.OwnerId(first);
            var history = first.Services.GetRequiredService<IExecutionHistoryStore>();
            var submissions = first.Services.GetRequiredService<TransmissionSubmissionService>();
            var configuration = first.Services.GetRequiredService<IConfiguration>();
            var payload = TorrentMetainfo.Parse(TransmissionTests.Metainfo("Older.Movie.mkv"));
            var record = new ExecutionRecord(receiptId, "fixture_task", "fixture", "execute", "running", DateTimeOffset.UtcNow, null,
                [new("E1", "Older release", "accepted", "eligible", "fixture", payload.Hash)]);
            history.Save(owner, record);
            history.SaveStateKeys(owner, receiptId, "E1", ["tmdb_id=42"]);
            tmdbKey = MovieKey(history, submissions, configuration, "tmdb_id", "42");
            var result = submissions.Submit(owner, record, 0, payload, TransmissionSettings.Read(configuration), [tmdbKey], () => { }, default);
            Assert.Equal("reconciliation-required", result.Status);
            Assert.True(history.HasIdentity(tmdbKey));
            Assert.Empty(first.Services.GetRequiredService<NativeStateStore>().Read(owner).Seen);
        }
        using var restarted = NativeStateTests.Factory(fixture, rpc, new(Xml), new("Different.Movie.mkv"), new Watchlist());
        using var next = await SeriesEndpointTests.Login(restarted); await RssSimulationTests.Token(next);
        var ledger = restarted.Services.GetRequiredService<IExecutionHistoryStore>();
        Assert.Equal("reconciliation-required", ledger.Get(owner, receiptId)!.Status);
        var plan = await NativeStateTests.Plan(next);
        Assert.Equal("native-receipt-present", plan.GetProperty("entries")[0].GetProperty("status").GetString());
        await NativeStateTests.Confirm(next, plan);
        Assert.Equal(1, rpc.Adds);
        using var response = await next.PostAsync("/api/execution/history/" + receiptId + "/reconcile", null);
        response.EnsureSuccessStatusCode();
        Assert.True(ledger.HasIdentity(tmdbKey));
        Assert.Contains(restarted.Services.GetRequiredService<NativeStateStore>().Read(owner).Seen, r => r.Field == "tmdb_id" && r.Value == "42");
        Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }

    [Fact]
    public async Task DualIdUncertainSubmissionRetainsEveryKeyThroughRestartReconciliationAndReplay()
    {
        using var fixture = new ApiFixture(); NativeStateTests.Seed(fixture, Config);
        var legacy = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); rpc.FailAfterAdd = true;
        string owner, receiptId, hash;
        using (var first = NativeStateTests.Factory(fixture, rpc, new(Xml), new("Fixture.Movie.mkv"), new Watchlist()))
        {
            using var client = await SeriesEndpointTests.Login(first); await RssSimulationTests.Token(client);
            owner = await NativeStateTests.OwnerId(first);
            var receipt = await NativeStateTests.Confirm(client, await NativeStateTests.Plan(client));
            receiptId = receipt.GetProperty("id").GetString()!;
            hash = receipt.GetProperty("entries")[0].GetProperty("infoHash").GetString()!;
            Assert.Equal("reconciliation-required", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Empty(first.Services.GetRequiredService<NativeStateStore>().Read(owner).Seen);
            AssertMovieKeys(first, owner, receiptId);
        }
        using var restarted = NativeStateTests.Factory(fixture, rpc, new(Xml), new("Other.Hash.mkv"), new Watchlist());
        using var next = await SeriesEndpointTests.Login(restarted); await RssSimulationTests.Token(next);
        AssertMovieKeys(restarted, owner, receiptId);
        var plan = await NativeStateTests.Plan(next);
        Assert.Equal("native-receipt-present", plan.GetProperty("entries")[0].GetProperty("status").GetString());
        rpc.Hashes.Clear();
        using (var absent = await next.PostAsync("/api/execution/history/" + receiptId + "/reconcile", null))
        {
            absent.EnsureSuccessStatusCode();
            Assert.Equal("reconciliation-required", JsonDocument.Parse(await absent.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
            AssertMovieKeys(restarted, owner, receiptId);
            Assert.Empty(restarted.Services.GetRequiredService<NativeStateStore>().Read(owner).Seen);
        }
        rpc.Hashes.Add(hash);
        for (int i = 0; i < 2; i++)
        {
            using var response = await next.PostAsync("/api/execution/history/" + receiptId + "/reconcile", null);
            response.EnsureSuccessStatusCode();
            var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("already-present", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
        }
        var state = restarted.Services.GetRequiredService<NativeStateStore>();
        Assert.Equal(2, state.Read(owner).Seen.Count(r => r.Field != "title"));
        state.Clear(owner); // Simulate receipt persistence succeeding before native state persistence.
        var ledger = restarted.Services.GetRequiredService<IExecutionHistoryStore>();
        Assert.Equal(1, state.Replay(owner, ledger.List(owner), (execution, entry) => ledger.StateKeys(owner, execution, entry)));
        Assert.Equal(0, state.Replay(owner, ledger.List(owner), (execution, entry) => ledger.StateKeys(owner, execution, entry)));
        Assert.Equal(2, state.Read(owner).Seen.Count(r => r.Field != "title"));
        AssertMovieKeys(restarted, owner, receiptId);
        Assert.Equal(1, rpc.Adds);
        Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }

    private static void AssertMovieKeys(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string owner, string receiptId)
    {
        var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        var submission = factory.Services.GetRequiredService<TransmissionSubmissionService>();
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        Assert.True(history.HasIdentity(MovieKey(history, submission, configuration, "tmdb_id", "42")));
        Assert.True(history.HasIdentity(MovieKey(history, submission, configuration, "imdb_id", "tt1234567")));
        Assert.Equal(new[] { "imdb_id=tt1234567", "tmdb_id=42" }, history.StateKeys(owner, receiptId, "E1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedAndAlreadyPresentReceiptsLearnEveryIdentifier(bool alreadyPresent)
    {
        using var fixture = new ApiFixture(); NativeStateTests.Seed(fixture, Config);
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        if (alreadyPresent) rpc.Hashes.Add(TorrentMetainfo.Parse(TransmissionTests.Metainfo("Fixture.Movie.mkv")).Hash);
        using var factory = NativeStateTests.Factory(fixture, rpc, new(Xml), new("Fixture.Movie.mkv"), new Watchlist());
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var receipt = await NativeStateTests.Confirm(client, await NativeStateTests.Plan(client));
        Assert.Equal(alreadyPresent ? "already-present" : "submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
        var owner = await NativeStateTests.OwnerId(factory);
        AssertMovieKeys(factory, owner, receipt.GetProperty("id").GetString()!);
        Assert.Equal(2, factory.Services.GetRequiredService<NativeStateStore>().Read(owner).Seen.Count(r => r.Field != "title"));
        var next = await NativeStateTests.Plan(client);
        Assert.Equal("rejected", next.GetProperty("entries")[0].GetProperty("decision").GetString());
        Assert.Equal(alreadyPresent ? 0 : 1, rpc.Adds);
    }

    [Fact]
    public async Task ADefiniteAddFailureReleasesAllMovieAndHashKeys()
    {
        using var fixture = new ApiFixture(); NativeStateTests.Seed(fixture, Config);
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); rpc.RejectNextAdd = true;
        using var factory = NativeStateTests.Factory(fixture, rpc, new(Xml), new("Fixture.Movie.mkv"), new Watchlist());
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var receipt = await NativeStateTests.Confirm(client, await NativeStateTests.Plan(client));
        Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
        var ledger = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        var submissions = factory.Services.GetRequiredService<TransmissionSubmissionService>();
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        Assert.False(ledger.HasIdentity(MovieKey(ledger, submissions, configuration, "tmdb_id", "42")));
        Assert.False(ledger.HasIdentity(MovieKey(ledger, submissions, configuration, "imdb_id", "tt1234567")));
        Assert.False(ledger.HasIdentity(submissions.HashIdentity(TransmissionSettings.Read(configuration), receipt.GetProperty("entries")[0].GetProperty("infoHash").GetString()!)));
        var retry = await NativeStateTests.Plan(client);
        Assert.Equal("eligible", retry.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal("submitted", (await NativeStateTests.Confirm(client, retry)).GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal(2, rpc.Adds);
    }

    [Fact]
    public void AConflictingKeyRollsBackTheEntireReservationAndReleaseIsOwnerScoped()
    {
        using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory();
        var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        Assert.True(history.Reserve(["existing"], "first", "E1", "old-hash", "endpoint"));
        Assert.False(history.Reserve(["new-imdb", "existing", "new-hash"], "second", "E2", "hash", "endpoint"));
        Assert.False(history.HasIdentity("new-imdb")); Assert.False(history.HasIdentity("new-hash"));
        history.Release(["existing"], "second", "E2");
        Assert.True(history.HasIdentity("existing"));
        Assert.True(history.Reserve(["new-imdb", "new-tmdb", "new-hash"], "second", "E2", "hash", "endpoint"));
        history.Release(["new-imdb", "new-tmdb", "new-hash"], "second", "E2");
        Assert.False(history.HasIdentity("new-imdb")); Assert.False(history.HasIdentity("new-tmdb")); Assert.False(history.HasIdentity("new-hash"));
    }
}
