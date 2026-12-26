using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A movie task keeps its complete eligibility result in the execution preview: the accepted,
    /// rejected and blocked decisions, their reasons, their provenance and their order. A required
    /// notification is a secondary effect and never touches the eligibility result.
    /// </summary>
    public sealed class MovieEligibilityTests
    {
        private const string Valid = "Fixture.Movie.2020.1080p";

        /// <summary>A movie task whose only accepting rule is a public IMDb watchlist.</summary>
        private static string Configuration(bool notify = false, bool lookup = false) =>
            "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    transmission: true\n    seen: false\n    retry_failed: false\n    seen_movies: strict\n" +
            (lookup ? "    imdb_lookup: true\n" : "") + (notify ? "    notify: true\n" : "") +
            "    crossmatch:\n      from:\n        - imdb_watchlist:\n            user_id: ur1234567\n            list: watchlist\n            type: movies\n      fields: [imdb_id]\n      action: accept\n";

        private static string Item(string title, string? imdb = null, string extra = "") =>
            "<item><title>" + title + "</title><link>https://fixture.invalid/" + title.GetHashCode() + "</link>" +
            (imdb is null ? "" : "<imdb_id>" + imdb + "</imdb_id>") + extra + "</item>";

        private static string Document(params string[] items) =>
            "<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(items) + "</channel></rss>";

        private sealed class Feed : IConfiguredRssFetcher
        {
            private readonly string xml;
            public Feed(string xml) => this.xml = xml;
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(xml);
        }

        private sealed class Watchlist(params string[] ids) : IImdbWatchlistSource
        {
            public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
                new(new HashSet<string>(ids, StringComparer.Ordinal));
        }

        private sealed class Metadata : IMovieMetadataLookup
        {
            public int Calls; public string Status = "lookup-not-configured";
            public MovieLookupResult Lookup(string title, int year, CancellationToken cancellation) { Calls++; return new(Status); }
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public int Calls;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                cancellation.ThrowIfCancellationRequested();
                return TorrentMetainfo.Parse(TransmissionTests.Metainfo("Fixture.Movie.2020.1080p.mkv"));
            }
        }

        private static WebApplicationFactory<Program> Factory(ApiFixture fixture, ControlledExecutionTests.Rpc rpc, Feed feed, Watchlist watchlist, Acquirer acquire, Metadata lookup) =>
            fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(feed);
                    services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(watchlist);
                    services.RemoveAll<IMovieMetadataLookup>(); services.AddSingleton<IMovieMetadataLookup>(lookup);
                    services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(acquire);
                    services.RemoveAll<ITransmissionClient>(); services.AddSingleton(rpc.Client);
                });
            });

        private static async Task<JsonElement> Plan(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        /// <summary>The decisions of the same task in the existing RSS simulation.</summary>
        private static async Task<JsonElement> Simulate(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        [Fact]
        public async Task AValidMovieIdentityKeepsItsEligibilityResult()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration(notify: true));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer(); var lookup = new Metadata();
            using var factory = Factory(f, rpc, new Feed(Document(Item(Valid, "tt1234567"))), new Watchlist("tt1234567"), acquire, lookup);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var entry = plan.GetProperty("entries")[0];
            // The release is eligible, its decision and its provenance are complete.
            Assert.Equal("accepted", entry.GetProperty("decision").GetString());
            Assert.Equal("eligible", entry.GetProperty("status").GetString());
            Assert.False(string.IsNullOrEmpty(entry.GetProperty("reason").GetString()));
            Assert.NotEmpty(entry.GetProperty("provenance").EnumerateArray());
            Assert.Contains(entry.GetProperty("provenance").EnumerateArray(), trace => trace.GetString()!.Contains("seen_movies"));
            // A notification is a secondary effect: it never blocks the execution.
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            // The preview agrees with the existing RSS simulation.
            var simulation = await Simulate(client);
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("decision").GetString(), entry.GetProperty("decision").GetString());
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("reason").GetString(), entry.GetProperty("reason").GetString());
            // The confirmation submits the release.
            using var confirmed = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            confirmed.EnsureSuccessStatusCode();
            Assert.Equal("submitted", JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
        }

        [Fact]
        public async Task AMissingMovieIdentityIsRejectedWithItsReason()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration());
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer(); var lookup = new Metadata();
            using var factory = Factory(f, rpc, new Feed(Document(Item(Valid))), new Watchlist("tt1234567"), acquire, lookup);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var entry = plan.GetProperty("entries")[0];
            // A missing identity is a strict rejection, never an invented identifier.
            Assert.Equal("rejected", entry.GetProperty("decision").GetString());
            Assert.Equal("state-MovieIdMissing", entry.GetProperty("reason").GetString());
            Assert.Equal("filtered-out", entry.GetProperty("status").GetString());
            Assert.Contains(entry.GetProperty("provenance").EnumerateArray(), trace => trace.GetString()!.Contains("state-MovieIdMissing"));
            Assert.DoesNotContain("tt1234567", plan.GetRawText());
            var simulation = await Simulate(client);
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("decision").GetString(), entry.GetProperty("decision").GetString());
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("reason").GetString(), entry.GetProperty("reason").GetString());
        }

        [Fact]
        public async Task AConflictingMovieIdentityIsBlockedWithItsReason()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration(notify: true));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer(); var lookup = new Metadata();
            string conflict = "<description>https://www.imdb.com/title/tt7654321/</description>";
            using var factory = Factory(f, rpc, new Feed(Document(Item(Valid, "tt1234567", conflict))), new Watchlist("tt1234567"), acquire, lookup);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var entry = plan.GetProperty("entries")[0];
            // Conflicting identifiers are never resolved by guessing.
            Assert.Equal("undecided", entry.GetProperty("decision").GetString());
            Assert.Equal("blocked", entry.GetProperty("status").GetString());
            Assert.Equal("movie-metadata:conflicting-movie-identifiers", entry.GetProperty("reason").GetString());
            Assert.Contains(entry.GetProperty("provenance").EnumerateArray(), trace => trace.GetString() == "movie-metadata:id-conflict");
            // The notification requirement is not a guard of the execution.
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            var simulation = await Simulate(client);
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("decision").GetString(), entry.GetProperty("decision").GetString());
        }

        [Fact]
        public async Task APreviouslySeenMovieIsRejectedWithItsReason()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration());
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.DatabasePath};Pooling=False"))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO seen_entry VALUES(1,'fixture_task','2026-01-01 00:00:00',0); INSERT INTO seen_field VALUES(1,1,'imdb_id','tt1234567');";
                command.ExecuteNonQuery();
            }
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer(); var lookup = new Metadata();
            using var factory = Factory(f, rpc, new Feed(Document(Item(Valid, "tt1234567"))), new Watchlist("tt1234567"), acquire, lookup);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var entry = plan.GetProperty("entries")[0];
            Assert.Equal("rejected", entry.GetProperty("decision").GetString());
            Assert.Equal("state-PreviouslySeen", entry.GetProperty("reason").GetString());
            Assert.Equal("filtered-out", entry.GetProperty("status").GetString());
            Assert.Contains(entry.GetProperty("provenance").EnumerateArray(), trace => trace.GetString()!.Contains("state-PreviouslySeen"));
            var simulation = await Simulate(client);
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("decision").GetString(), entry.GetProperty("decision").GetString());
        }

        [Fact]
        public async Task AnUnsupportedDecisionPluginKeepsItsBlockedResult()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration(notify: true, lookup: true));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer(); var lookup = new Metadata { Status = "lookup-no-match" };
            // Without a usable identifier the lookup capability stays unsupported.
            using var factory = Factory(f, rpc, new Feed(Document(Item(Valid))), new Watchlist("tt1234567"), acquire, lookup);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var entry = plan.GetProperty("entries")[0];
            // The unsupported decision plugin keeps the candidate blocked with its own reason.
            Assert.Equal("undecided", entry.GetProperty("decision").GetString());
            Assert.Equal("blocked", entry.GetProperty("status").GetString());
            Assert.Equal("imdb_lookup:unsupported-plugin-configuration", entry.GetProperty("reason").GetString());
            Assert.Contains(entry.GetProperty("provenance").EnumerateArray(), trace => trace.GetString()!.Contains("imdb_lookup:unsupported-plugin-configuration"));
            // The notification requirement is not a guard of the execution.
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            var simulation = await Simulate(client);
            Assert.Equal(simulation.GetProperty("entries")[0].GetProperty("decision").GetString(), entry.GetProperty("decision").GetString());
        }

        [Fact]
        public async Task TheCandidateOrderOfAMovieTaskIsPreserved()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration());
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer(); var lookup = new Metadata();
            string xml = Document(Item("Fixture.Movie.2020.1080p", "tt1234567"), Item("Another.Movie.2019.720p", "tt2222222"), Item("Third.Movie.2021.1080p", "tt3333333"));
            using var factory = Factory(f, rpc, new Feed(xml), new Watchlist("tt1234567", "tt3333333"), acquire, lookup);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var entries = plan.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(3, entries.Length);
            Assert.Equal(new[] { "E1", "E2", "E3" }, entries.Select(entry => entry.GetProperty("id").GetString()!).ToArray());
            Assert.Equal(new[] { "Fixture.Movie.2020.1080p", "Another.Movie.2019.720p", "Third.Movie.2021.1080p" }, entries.Select(entry => entry.GetProperty("title").GetString()!).ToArray());
            // The watchlist accepts the first and the third candidate only.
            Assert.Equal(new[] { "accepted", "undecided", "accepted" }, entries.Select(entry => entry.GetProperty("decision").GetString()!).ToArray());
            var simulation = await Simulate(client);
            Assert.Equal(simulation.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("decision").GetString()).ToArray(),
                entries.Select(entry => entry.GetProperty("decision").GetString()).ToArray());
        }

    }
}
