using System.Net;
using System.Security.Cryptography;
using FlexGet.Api.Execution;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class HistoryRemovalTests
{
    private const string Id = "exec-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static ExecutionRecord Record(string status = "completed", string entryStatus = "submitted") =>
        new(Id, "Synthetic task", "src-synthetic", "execute", status, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow,
            [new("E1", "Synthetic.Movie.2026.1080p", "accepted", entryStatus, "synthetic", new string('a', 40))]);
    private sealed class NoRpc : ITransmissionClient
    {
        public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation) => throw new Exception("Unexpected RPC");
        public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation) => throw new Exception("Unexpected RPC");
        public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation) => throw new Exception("Unexpected RPC");
    }

    [Fact]
    public void PhysicalDeletionSurvivesRestartAndRetainsReservationsReceiptsAndStateKeys()
    {
        using var fixture = new ApiFixture();
        var hash = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
        var path = Path.Combine(fixture.DirectoryPath, "native.sqlite");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FLEXGET_EXECUTION_DB"] = path,
            ["FLEXGET_STATE_DB"] = Path.Combine(fixture.DirectoryPath, "state.sqlite"),
            ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath
        }).Build();
        using (var store = new ExecutionHistoryStore(config))
        {
            store.Save("owner", Record());
            store.SaveStateKeys("owner", Id, "E1", ["tmdb_id=42"]);
            Assert.True(store.Reserve(["synthetic-identity"], Id, "E1", new string('a', 40), "synthetic-endpoint"));
            Assert.True(store.DescribeRemoval("owner", store.Get("owner", Id)!).CanRemove);
            store.Remove("owner", Id);
            Assert.Null(store.Get("owner", Id));
            Assert.Empty(store.Query("owner", new(), 1, 20).Items);
            Assert.Equal(404, Assert.Throws<ExecutionProblem>(() => store.Remove("owner", Id)).Status);
        }
        using (var store = new ExecutionHistoryStore(config))
        {
            Assert.Null(store.Get("owner", Id));
            Assert.Empty(store.List("owner"));
            Assert.NotNull(store.Receipt("owner", Id));
            Assert.Null(store.Receipt("other", Id));
            Assert.Single(store.ReplayReceipts("owner"));
            var state = new FlexGet.Api.State.NativeStateStore(config, TimeProvider.System);
            Assert.Equal(1, state.Replay("owner", store.ReplayReceipts("owner"), (execution, entry) => store.StateKeys("owner", execution, entry)));
            Assert.Contains(state.Read("owner").Seen, item => item.Field == "tmdb_id" && item.Value == "42");
            Assert.Equal(0, state.Replay("owner", store.ReplayReceipts("owner"), (execution, entry) => store.StateKeys("owner", execution, entry)));

            Assert.Equal(["tmdb_id=42"], store.StateKeys("owner", Id, "E1")!);
            Assert.True(store.HasIdentity("synthetic-identity"));
            Assert.False(store.Reserve(["synthetic-identity"], "other-execution", "E1", new string('b', 40), "synthetic-endpoint"));
            Assert.Throws<SqliteException>(() => store.Save("owner", Record()));
        }
        using var db = new SqliteConnection($"Data Source={path};Pooling=False"); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM executions";
        Assert.Equal(0L, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT count(*) FROM execution_safety_receipts"; Assert.Equal(1L, cmd.ExecuteScalar());
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
    }

    [Theory]
    [InlineData("running", "submitting")]
    [InlineData("pending", "eligible")]
    [InlineData("reconciliation-required", "reconciliation-required")]
    [InlineData("completed", "acquiring")]
    public void UnresolvedSubmissionsAreProtected(string status, string entryStatus)
    {
        using var fixture = new ApiFixture();
        using var store = new ExecutionHistoryStore(ScheduleLedgerTests.Config(Path.Combine(fixture.DirectoryPath, "native.sqlite")));
        store.Save("owner", Record(status, entryStatus));
        Assert.False(store.DescribeRemoval("owner", store.Get("owner", Id)!).CanRemove);
        Assert.Equal(409, Assert.Throws<ExecutionProblem>(() => store.Remove("owner", Id)).Status);
        Assert.NotNull(store.Get("owner", Id));
    }

    [Fact]
    public async Task ApiRequiresAuthenticationCsrfOwnerAndValidIdAndDoesNotContactTransmission()
    {
        using var fixture = new ApiFixture();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ITransmissionClient>(new NoRpc())));
        using var client = await SeriesEndpointTests.Login(factory);
        using var scope = factory.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin");
        var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        store.Save(user!.Id, Record());
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync("/api/execution/history/" + Id)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync("/api/execution/history/" + Id)).StatusCode);
        await RssSimulationTests.Token(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync("/api/execution/history/invalid")).StatusCode);
        store.Save("someone-else", Record() with { Id = "exec-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" });
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/execution/history/exec-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")).StatusCode);
        var results = await Task.WhenAll(client.DeleteAsync("/api/execution/history/" + Id), client.DeleteAsync("/api/execution/history/" + Id));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.NoContent), r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Conflict }));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/execution/history/" + Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/execution/history/" + Id)).StatusCode);
        store.Save(user.Id, Record("reconciliation-required", "reconciliation-required") with { Id = "exec-cccccccccccccccccccccccccccccccc" });
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync("/api/execution/history/exec-cccccccccccccccccccccccccccccccc")).StatusCode);
    }
}
