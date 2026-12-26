using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The templated Transmission download directory. The template is rendered per candidate from
    /// the verified series identity, and the rendered path is validated before the reservation.
    /// </summary>
    public sealed class TransmissionDirectoryTests
    {
        private const string TemplatedPath = "/volume2/series/{{series_name}}/S{{series_season}}/";
        private const string EpisodeXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item></channel></rss>";
        private const string MovieXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/m1</link><imdb_id>tt1234567</imdb_id></item></channel></rss>";
        private const string MovieConfiguration = "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'\n    seen: false\n    retry_failed: false\n    seen_movies: strict\n    quality: 720p+\n    crossmatch:\n      from:\n        - imdb_watchlist:\n            user_id: ur1234567\n            list: watchlist\n            type: movies\n      fields: [imdb_id]\n      action: accept\n    transmission:\n      path: '" + TemplatedPath + "'\n";

        private static string Configuration(string path) =>
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}]}}\n" +
            "tasks:\n  fixture_task:\n    template: base\n    rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'\n    transmission:\n      path: '" + path + "'\n";

        private sealed class Feed(string xml) : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(xml);
        }

        private sealed class FakeAcquirer : ITorrentAcquirer
        {
            public int Calls;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                // Every candidate gets its own torrent, so no two entries share a hash.
                return TorrentMetainfo.Parse(TransmissionTests.Metainfo("Show." + Math.Abs(url.GetHashCode()) + ".mkv"));
            }
        }

        private static void Seed(ApiFixture fixture, string path)
        {
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath, Configuration(path));
        }

        private sealed class Watchlist : IImdbWatchlistSource
        {
            public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
                new(new HashSet<string>(StringComparer.Ordinal) { "tt1234567" });
        }

        private static WebApplicationFactory<Program> Factory(ApiFixture fixture, ControlledExecutionTests.Rpc rpc, Feed feed, FakeAcquirer acquire, bool watchlist = false) =>
            fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(feed);
                    services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(acquire);
                    services.RemoveAll<ITransmissionClient>(); services.AddSingleton(rpc.Client);
                    if (watchlist) { services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(new Watchlist()); }
                });
            });

        private static async Task<JsonElement> Plan(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static async Task<JsonElement> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        [Fact]
        public void ALiteralDirectoryIsNotATemplate()
        {
            Assert.Null(TransmissionDirectoryTemplate.Parse("/volume2/series/"));
            Assert.Null(TransmissionDirectoryTemplate.Parse("/movies"));
        }

        [Fact]
        public void TheTemplateRendersTheSeriesNameAndSeason()
        {
            var template = TransmissionDirectoryTemplate.Parse(TemplatedPath)!;
            Assert.NotNull(template);
            Assert.Equal("/volume2/series", template.Root);
            Assert.Equal("/volume2/series/Show/S1", template.Render("Show", 1));
            Assert.Equal("/volume2/series/Show/S12", template.Render("Show", 12));
        }

        [Fact]
        public void AnUnknownPlaceholderIsRejected()
        {
            var problem = Assert.Throws<ExecutionProblem>(() => TransmissionDirectoryTemplate.Parse("/volume2/{{series_title}}/x"));
            Assert.Equal("transmission-directory-unsupported", problem.Message);
        }

        [Fact]
        public void AMissingSeriesNameOrSeasonIsRejected()
        {
            var template = TransmissionDirectoryTemplate.Parse(TemplatedPath)!;
            Assert.Equal("transmission-directory-unresolved", Assert.Throws<ExecutionProblem>(() => template.Render(null, 1)).Message);
            Assert.Equal("transmission-directory-unresolved", Assert.Throws<ExecutionProblem>(() => template.Render("Show", null)).Message);
        }

        [Fact]
        public void ATraversalInTheSeriesNameCannotEscapeTheRoot()
        {
            var template = TransmissionDirectoryTemplate.Parse(TemplatedPath)!;
            // The series name is one directory name, so a separator or a traversal cannot escape.
            Assert.Equal("/volume2/series/.._.._etc/S1", template.Render("../../etc", 1));
            Assert.Equal("transmission-directory-unresolved", Assert.Throws<ExecutionProblem>(() => template.Render("..", 1)).Message);
        }

        [Fact]
        public void ARelativeOrTraversingTemplateIsRejected()
        {
            Assert.Equal("transmission-directory-unsupported", Assert.Throws<ExecutionProblem>(() => TransmissionDirectoryTemplate.Parse("volume2/{{series_name}}")).Message);
            Assert.Equal("transmission-directory-unsupported", Assert.Throws<ExecutionProblem>(() => TransmissionDirectoryTemplate.Parse("/volume2/../etc/{{series_name}}")).Message);
            Assert.Equal("transmission-directory-unsupported", Assert.Throws<ExecutionProblem>(() => TransmissionDirectoryTemplate.Parse("/volume2/{%if x%}{{series_name}}")).Message);
        }

        [Fact]
        public void AnExcessivelyLongSeriesNameIsRejected()
        {
            var template = TransmissionDirectoryTemplate.Parse(TemplatedPath)!;
            Assert.Equal("transmission-directory-unresolved", Assert.Throws<ExecutionProblem>(() => template.Render(new string('a', 256), 1)).Message);
        }

        [Fact]
        public async Task ALiteralDirectoryIsSubmittedUnchanged()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "/volume2/series");
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            await Confirm(client, plan);
            Assert.Equal(new[] { "/volume2/series" }, rpc.Directories);
        }

        [Fact]
        public async Task TheTemplatedDirectoryIsRenderedForTheCandidate()
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(new[] { "/volume2/series/Show/S1" }, rpc.Directories);
        }

        [Fact]
        public async Task EveryCandidateOfABatchGetsItsOwnDirectory()
        {
            const string batch = "<rss version='2.0'><channel><title>Fixture</title>" +
                "<item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item>" +
                "<item><title>Show S02E04 1080p</title><link>https://fixture.invalid/e2</link></item>" +
                "</channel></rss>";
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(batch), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("submitted", receipt.GetProperty("entries")[1].GetProperty("status").GetString());
            Assert.Equal(new[] { "/volume2/series/Show/S1", "/volume2/series/Show/S2" }, rpc.Directories.Order(StringComparer.Ordinal).ToArray());
        }

        [Fact]
        public async Task CanonicalAndAliasCandidatesShareDurableEpisodeProtection()
        {
            const string batch = "<rss version='2.0'><channel><title>Fixture</title>" +
                "<item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item>" +
                "<item><title>Fixture Alias S01E01 1080p</title><link>https://fixture.invalid/e2</link></item></channel></rss>";
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            File.WriteAllText(fixture.YamlPath, Configuration(TemplatedPath).Replace("[{Show: {identified_by: ep}}]", "[Show, Fixture Alias]"));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(batch), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.All(plan.GetProperty("entries").EnumerateArray(), entry => Assert.Equal("eligible", entry.GetProperty("status").GetString()));
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("native-receipt-present", receipt.GetProperty("entries")[1].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            // A later run with the other spelling must also find the reservation.
            Assert.All((await Plan(client)).GetProperty("entries").EnumerateArray(), entry =>
                Assert.Equal("filtered-out", entry.GetProperty("status").GetString()));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AliasDestinationsUseTheConfiguredNameEvenAfterALegacyRename(bool uncertain)
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            File.WriteAllText(fixture.YamlPath, Configuration(TemplatedPath).Replace("[{Show: {identified_by: ep}}]", "[Fixture Alias]"));
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "UPDATE series SET name='Renamed Show', name_lower='renamed show'"; command.ExecuteNonQuery();
            }
            await using var rpc = await ControlledExecutionTests.Rpc.Start(); rpc.FailAfterAdd = uncertain;
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml.Replace("Show S01E01", "Fixture Alias S01E01")), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            Assert.Equal(uncertain ? "reconciliation-required" : "submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(new[] { "/volume2/series/Fixture Alias/S1" }, rpc.Directories);
            if (uncertain)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var reconciled = await client.PostAsync("/api/execution/history/" + receipt.GetProperty("id").GetString() + "/reconcile", null);
                    reconciled.EnsureSuccessStatusCode();
                    var result = JsonDocument.Parse(await reconciled.Content.ReadAsStringAsync()).RootElement;
                    Assert.Equal("already-present", result.GetProperty("entries")[0].GetProperty("status").GetString());
                }
                Assert.Equal(1, rpc.Adds);
                // Reconciled is a confirmed handoff, so acceptance rejects the release itself.
                Assert.Equal("filtered-out", (await Plan(client)).GetProperty("entries")[0].GetProperty("status").GetString());
            }
        }

        [Theory]
        [InlineData("Show")]
        [InlineData("Fixture Alias")]
        public async Task PreCanonicalReservationsAndReceiptsSurviveRestart(string configuredName)
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            File.WriteAllText(fixture.YamlPath, Configuration(TemplatedPath).Replace("[{Show: {identified_by: ep}}]", "[" + configuredName + "]"));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var xml = EpisodeXml.Replace("Show S01E01", configuredName + " S01E01");
            var oldId = "exec-" + Guid.NewGuid().ToString("N");
            const string oldHash = "1234567890123456789012345678901234567890";
            string owner;
            using (var factory = Factory(fixture, rpc, new Feed(xml), new FakeAcquirer()))
            {
                using var client = await SeriesEndpointTests.Login(factory);
                using var scope = factory.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.AspNetCore.Identity.IdentityUser>>();
                owner = (await users.FindByNameAsync("fixture-admin"))!.Id;
                var ledger = factory.Services.GetRequiredService<IExecutionHistoryStore>();
                var endpoint = ledger.Identity("http://127.0.0.1:9091");
                // Seed exactly the pre-correction spelling-only key, with no canonical reservation.
                var oldKey = ledger.Identity(endpoint + ":episode:" + configuredName.ToLowerInvariant() + ":S01E01");
                Assert.True(ledger.Reserve([oldKey], oldId, "E1", oldHash, endpoint));
                ledger.Save(owner, new(oldId, "fixture_task", "old-generation", "execute", "completed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    [new("E1", configuredName + " S01E01 1080p", "accepted", "submitted", "confirmed", InfoHash: oldHash)]));
                ledger.SaveStateKeys(owner, oldId, "E1", []);
            }

            var acquirer = new FakeAcquirer();
            using var restarted = Factory(fixture, rpc, new Feed(xml), acquirer);
            using var restartedClient = await SeriesEndpointTests.Login(restarted); await RssSimulationTests.Token(restartedClient);
            var plan = await Plan(restartedClient);
            Assert.Equal("native-receipt-present", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            await Confirm(restartedClient, plan);
            Assert.Equal(0, acquirer.Calls); Assert.Equal(0, rpc.Adds);
            var persisted = restarted.Services.GetRequiredService<IExecutionHistoryStore>();
            Assert.Equal("submitted", persisted.Get(owner, oldId)!.Entries[0].Status);
            Assert.Equal(oldHash, persisted.Get(owner, oldId)!.Entries[0].InfoHash);
            var native = restarted.Services.GetRequiredService<NativeStateStore>();
            native.Replay(owner, persisted.List(owner), (receipt, entry) => persisted.StateKeys(owner, receipt, entry));
            Assert.Equal(0, native.Replay(owner, persisted.List(owner), (receipt, entry) => persisted.StateKeys(owner, receipt, entry)));
            Assert.Single(native.Read(owner).Seen);
        }

        [Fact]
        public async Task AnUnrenderableTemplateBlocksTheCandidateWithoutSubmitting()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "/volume2/{{series_title}}/x");
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // The template syntax is verified while the settings are read, so the plan itself fails.
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            Assert.False(response.IsSuccessStatusCode);
            Assert.Equal(0, acquire.Calls);
            Assert.Equal(0, rpc.Adds);
            Assert.Empty(rpc.Directories);
        }

        [Fact]
        public async Task AMissingSeriesLeavesTheCandidateWithoutADirectoryAndNoSubmission()
        {
            // A movie candidate has no series identity, so the series template cannot be resolved.
            using var fixture = new ApiFixture();
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath, MovieConfiguration);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer();
            using var factory = Factory(fixture, rpc, new Feed(MovieXml), acquire, watchlist: true);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            // The candidate has no series identity, so its directory cannot be resolved.
            Assert.Equal("blocked", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("transmission-directory-unresolved", plan.GetProperty("entries")[0].GetProperty("reason").GetString());
            var receipt = await Confirm(client, plan);
            // The candidate is not submitted, no torrent was acquired and nothing was sent to
            // Transmission. The unusable destination reserves nothing.
            Assert.Equal("blocked", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("transmission-directory-unresolved", receipt.GetProperty("entries")[0].GetProperty("reason").GetString());
            Assert.Equal(0, acquire.Calls);
            Assert.Equal(0, rpc.Adds);
            Assert.Empty(rpc.Directories);
        }

        [Fact]
        public async Task ASuccessfulSubmissionStillUpdatesTheNativeState()
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            await Confirm(client, await Plan(client));
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.AspNetCore.Identity.IdentityUser>>();
            var owner = (await users.FindByNameAsync("fixture-admin"))!.Id;
            var snapshot = store.Read(owner);
            Assert.Single(snapshot.Seen);
            Assert.Equal("Show S01E01 1080p", snapshot.Seen[0].Value);
        }

        [Fact]
        public async Task AnUncertainSubmissionStillNeedsItsReconciliation()
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            rpc.FailAfterAdd = true;
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            Assert.Equal("reconciliation-required", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            // The directory was still resolved and sent with the uncertain add.
            Assert.Equal(new[] { "/volume2/series/Show/S1" }, rpc.Directories);
            var store = factory.Services.GetRequiredService<NativeStateStore>();
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.AspNetCore.Identity.IdentityUser>>();
            var owner = (await users.FindByNameAsync("fixture-admin"))!.Id;
            Assert.Empty(store.Read(owner).Seen);
        }

        [Fact]
        public async Task TheConfiguredTemplateNeverLeaksIntoTheApi()
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(fixture, rpc, new Feed(EpisodeXml), new FakeAcquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            await Confirm(client, plan);
            var text = await client.GetStringAsync("/api/management/history");
            Assert.DoesNotContain("PRIVATE_FEED_TOKEN", text);
            Assert.DoesNotContain("{{series_name}}", text);
        }

        [Fact]
        public async Task TheReadinessReportAcceptsASupportedTemplate()
        {
            using var fixture = new ApiFixture(); Seed(fixture, TemplatedPath);
            using var factory = fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            });
            using var client = await SeriesEndpointTests.Login(factory);
            var report = JsonDocument.Parse(await client.GetStringAsync("/api/management/readiness")).RootElement;
            var task = report.GetProperty("tasks")[0];
            var execution = task.GetProperty("execution");
            var codes = execution.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToArray();
            Assert.DoesNotContain("transmission-directory-unsupported", codes);
            // A syntactically valid template is reported as such, not as a resolved destination.
            Assert.Contains("transmission-directory-template", codes);
        }
    }
}
