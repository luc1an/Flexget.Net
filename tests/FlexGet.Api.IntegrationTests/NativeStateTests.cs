using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Durable native state: what is remembered, when, and for whom.</summary>
    public sealed class NativeStateTests
    {
        internal const string Owner = "fixture-admin";
        internal const string Episode = "Show S01E01 1080p";
        internal const string EpisodeXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item></channel></rss>";
        private const string MovieXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/m1</link><imdb_id>tt1234567</imdb_id></item></channel></rss>";
        private const string TaskConfiguration = """
            tasks:
              fixture_task:
                rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'
                transmission: true
                quality: 720p+
                series:
                  - Show:
                      identified_by: ep
            """;
        private const string MovieConfiguration = """
            tasks:
              fixture_task:
                rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'
                transmission: true
                quality: 720p+
                seen_movies: strict
                crossmatch:
                  from:
                    - imdb_watchlist:
                        user_id: ur1234567
                        list: watchlist
                        type: movies
                  fields: [imdb_id]
                  action: accept
            """;

        internal sealed class Feed(string xml) : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri feed, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(xml);
        }

        private sealed class Watchlist : IImdbWatchlistSource
        {
            public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
                new(new HashSet<string>(StringComparer.Ordinal) { "tt1234567" });
        }

        internal sealed class FakeAcquirer(string Name = "Show.S01E01.1080p.mkv") : ITorrentAcquirer
        {
            public int Calls;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                return TorrentMetainfo.Parse(TransmissionTests.Metainfo(Name));
            }
        }

        internal static string TaskConfigurationText() => TaskConfiguration;

        internal static void Seed(ApiFixture fixture, string configuration = TaskConfiguration)
        {
            RssSimulationTests.Seed(fixture);
            // The verified legacy schema names the seen field column seen_entry_id.
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS seen_field; CREATE TABLE seen_field(id INTEGER PRIMARY KEY, seen_entry_id INTEGER, field TEXT, value TEXT);";
            command.ExecuteNonQuery();
            File.WriteAllText(fixture.YamlPath, configuration);
        }

        internal static WebApplicationFactory<Program> Factory(ApiFixture fixture, ControlledExecutionTests.Rpc rpc, Feed feed, FakeAcquirer acquire, IImdbWatchlistSource? watchlist = null) =>
            fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(feed);
                    services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(acquire);
                    services.RemoveAll<ITransmissionClient>(); services.AddSingleton(rpc.Client);
                    if (watchlist is not null) { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton(watchlist); }
                });
            });

        internal static async Task<JsonElement> Plan(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        internal static async Task<JsonElement> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static async Task<JsonElement> Simulate(HttpClient client, string xml = EpisodeXml)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, simulationTime = "2026-10-26T12:00:00Z" });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        internal static async Task<string> OwnerId(WebApplicationFactory<Program> factory)
        {
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            return (await users.FindByNameAsync(Owner))!.Id;
        }

        [Fact]
        public async Task ASuccessfulSubmissionIsRememberedByTheNextSimulation()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var legacy = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));

            Assert.Equal("accepted", (await Simulate(client)).GetProperty("entries")[0].GetProperty("decision").GetString());
            var plan = await Plan(client);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);

            var after = await Simulate(client);
            var entry = after.GetProperty("entries")[0];
            Assert.Equal("rejected", entry.GetProperty("decision").GetString());
            Assert.Equal("state-PreviouslySeen", entry.GetProperty("reason").GetString());
            Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }

        [Fact]
        public async Task TheRememberedEpisodeIsNotSubmittedTwice()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            await Confirm(client, await Plan(client));
            Assert.Equal(1, rpc.Adds);
            var next = await Plan(client);
            Assert.NotEqual("eligible", next.GetProperty("entries")[0].GetProperty("status").GetString());
            var confirmed = await Confirm(client, next);
            Assert.Equal(1, rpc.Adds);
            Assert.DoesNotContain("submitted", confirmed.GetProperty("entries")[0].GetProperty("status").GetString());
        }

        [Fact]
        public async Task TheNativeStateSurvivesAnApplicationRestart()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using (var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer()))
            using (var client = await SeriesEndpointTests.Login(factory))
            {
                await RssSimulationTests.Token(client);
                await Confirm(client, await Plan(client));
            }
            // A new host over the same data volume keeps the remembered episode.
            using (var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer()))
            using (var client = await SeriesEndpointTests.Login(factory))
            {
                await RssSimulationTests.Token(client);
                var after = await Simulate(client);
                Assert.Equal("rejected", after.GetProperty("entries")[0].GetProperty("decision").GetString());
                Assert.Equal("state-PreviouslySeen", after.GetProperty("entries")[0].GetProperty("reason").GetString());
            }
        }

        [Fact]
        public async Task ADuplicateMovieIsRecognisedByItsIdentifier()
        {
            using var fixture = new ApiFixture(); Seed(fixture, MovieConfiguration);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer("Fixture.Movie.2020.1080p.mkv");
            using var factory = Factory(fixture, rpc, new Feed(MovieXml), acquire, new Watchlist());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var before = await Simulate(client, MovieXml);
            Assert.Equal("accepted", before.GetProperty("entries")[0].GetProperty("decision").GetString());
            await Confirm(client, await Plan(client));
            var after = await Simulate(client, MovieXml);
            Assert.Equal("rejected", after.GetProperty("entries")[0].GetProperty("decision").GetString());
        }

        [Fact]
        public async Task TheLegacyHistoryStillDecidesWhenTheNativeStateIsEmpty()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO seen_entry(id,feed,added,local) VALUES(1,'feed','2026-10-20 12:00:00',0);" +
                    "INSERT INTO seen_field(id,seen_entry_id,field,value) VALUES(1,1,'title','Show S01E01 1080p');";
                command.ExecuteNonQuery();
            }
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Simulate(client);
            Assert.Equal("rejected", result.GetProperty("entries")[0].GetProperty("decision").GetString());
        }

        [Fact]
        public async Task NativeAndLegacyOverlapDoesNotCreateAnAmbiguousState()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            await Confirm(client, await Plan(client));
            // The same episode also exists in the legacy history.
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO seen_entry(id,feed,added,local) VALUES(1,'feed','2026-10-20 12:00:00',0);" +
                    "INSERT INTO seen_field(id,seen_entry_id,field,value) VALUES(1,1,'title','Show S01E01 1080p');";
                command.ExecuteNonQuery();
            }
            var result = await Simulate(client);
            var entry = result.GetProperty("entries")[0];
            Assert.Equal("rejected", entry.GetProperty("decision").GetString());
            Assert.DoesNotContain("ambiguous", result.GetRawText());
        }

        [Fact]
        public async Task OnlyTheSubmittedEntriesOfAPartialBatchAreRemembered()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer();
            const string batch = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item><item><title>Unrelated Show S02E01 1080p</title><link>https://fixture.invalid/e2</link></item></channel></rss>";
            using var factory = Factory(fixture, rpc, new Feed(batch), acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            var entries = receipt.GetProperty("entries");
            Assert.Equal("submitted", entries[0].GetProperty("status").GetString());
            Assert.Equal("skipped", entries[1].GetProperty("status").GetString());
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            var snapshot = store.Read(owner);
            Assert.Single(snapshot.Seen);
            Assert.Equal("title", snapshot.Seen[0].Field);
            Assert.Equal(Episode, snapshot.Seen[0].Value);
        }

        [Fact]
        public async Task AnUncertainSubmissionIsNeverRememberedAndTheReconciliationCompletesItExactlyOnce()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            rpc.FailAfterAdd = true;
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            Assert.Equal("reconciliation-required", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            // An uncertain outcome is never remembered as accepted.
            Assert.Empty(store.Read(owner).Seen);

            using var response = await client.PostAsync("/api/execution/history/" + plan.GetProperty("id").GetString() + "/reconcile", null);
            response.EnsureSuccessStatusCode();
            var reconciled = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("already-present", reconciled.GetProperty("entries")[0].GetProperty("status").GetString());
            var remembered = store.Read(owner).Seen;
            Assert.Single(remembered);
            Assert.Equal(Episode, remembered[0].Value);

            using var again = await client.PostAsync("/api/execution/history/" + plan.GetProperty("id").GetString() + "/reconcile", null);
            again.EnsureSuccessStatusCode();
            Assert.Single(store.Read(owner).Seen);
        }

        [Fact]
        public async Task AnExplicitFailureIsRememberedAsARetryableFailure()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            rpc.RejectNextAdd = true;
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var snapshot = store.Read(await OwnerId(factory));
            // A rejected add is never remembered as accepted.
            Assert.Empty(snapshot.Seen);
            Assert.Single(snapshot.Failures);
            Assert.Equal(Episode, snapshot.Failures[0].Title);
            Assert.Equal(1, snapshot.Failures[0].Count);
        }

        [Fact]
        public async Task RepeatedStateUpdatesAreIdempotent()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory();
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            var entry = new ExecutionEntry("E1", Episode, "accepted", "submitted", "transmission-confirmed");
            store.Remember(owner, "exec-" + new string('a', 32), "fixture_task", entry);
            store.Remember(owner, "exec-" + new string('a', 32), "fixture_task", entry);
            store.Remember(owner, "exec-" + new string('b', 32), "fixture_task", entry);
            var snapshot = store.Read(owner);
            Assert.Single(snapshot.Seen);
            Assert.Equal(Episode, snapshot.Seen[0].Value);
        }

        [Fact]
        public async Task OwnersDoNotSeeEachOthersState()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory();
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            store.Remember(owner, "exec-" + new string('a', 32), "fixture_task",
                new ExecutionEntry("E1", Episode, "accepted", "submitted", "transmission-confirmed"));
            Assert.Single(store.Read(owner).Seen);
            Assert.Empty(store.Read("another-owner").Seen);
        }

        [Fact]
        public async Task TheNativeStateNeverStoresCredentialsOrUrls()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory();
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            store.Remember(owner, "exec-" + new string('a', 32), "fixture_task",
                new ExecutionEntry("E1", Episode, "accepted", "submitted", "transmission-confirmed"));
            store.RememberFailure(owner, "exec-" + new string('a', 32), "E1", Episode,
                "https://tracker.invalid/download?passkey=PRIVATE_PASSKEY", 60, false);
            var snapshot = store.Read(owner);
            Assert.DoesNotContain("PRIVATE_PASSKEY", JsonSerializer.Serialize(snapshot));
            Assert.DoesNotContain("tracker.invalid", JsonSerializer.Serialize(snapshot));
            // The failure is remembered, but only as a hash of the address.
            Assert.Single(snapshot.Failures);
            Assert.Equal(Episode, snapshot.Failures[0].Title);
            Assert.DoesNotContain("tracker.invalid", snapshot.Failures[0].UrlHash);

            // The whole database file never contains the address either.
            var bytes = File.ReadAllBytes(Path.Combine(fixture.DirectoryPath, "state.sqlite"));
            Assert.DoesNotContain("PRIVATE_PASSKEY", Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain("tracker.invalid", Encoding.UTF8.GetString(bytes));
        }

        [Fact]
        public async Task TheStateSurvivesARestartBetweenTheReceiptAndTheStateUpdate()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());

            // The receipt is durable but the state update never happened: the process died.
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            store.Clear(owner);

            // The next execution replays the receipt and repairs the state exactly once.
            factory.Dispose();
            using var second = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var secondClient = await SeriesEndpointTests.Login(second); await RssSimulationTests.Token(secondClient);
            var replayPlan = await Plan(secondClient);
            var replay = await Confirm(secondClient, replayPlan);
            Assert.Equal(1, rpc.Adds);
            Assert.DoesNotContain("submitted", replay.GetProperty("entries")[0].GetProperty("status").GetString());
            var after = await Simulate(secondClient);
            Assert.Equal("rejected", after.GetProperty("entries")[0].GetProperty("decision").GetString());
            var snapshot = second.Services.GetRequiredService<NativeStateStore>().Read(owner);
            Assert.Single(snapshot.Seen);
            Assert.Equal(Episode, snapshot.Seen[0].Value);
        }

        [Fact]
        public async Task TheStateIsNotSharedBetweenOwners()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            await Confirm(client, await Plan(client));
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            var owner = await OwnerId(factory);
            Assert.Single(store.Read(owner).Seen);
            Assert.Empty(store.Read("another-owner").Seen);
        }

        [Fact]
        public async Task TheLegacyDatabaseStaysByteIdentical()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            await Confirm(client, await Plan(client));
            await Simulate(client);
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }
    }
}
