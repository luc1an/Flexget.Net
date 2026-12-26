using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The execution guard for tasks whose loaded history holds an episode downloaded more than
    /// once in one quality, through the real plan and confirm endpoints, the real ledger and a
    /// fake Transmission daemon.
    /// </summary>
    public sealed class RepeatedDownloadExecutionTests
    {
        private const string Setting = "FLEXGET_REPEATED_DOWNLOAD_EXECUTION_ENABLED";
        private const string Withheld = "repeated-download-history-withheld";
        private const string Proper = "Show S01E01 720p PROPER REPACK";

        // S01E01 downloaded in 720p as original and as proper 1.
        private const string Repeated = """
            INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep');
            INSERT INTO episode_releases VALUES(1,1,'720p',0,1),(2,1,'720p',1,1);
            """;
        private const string Single = """
            INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep');
            INSERT INTO episode_releases VALUES(1,1,'720p',0,1);
            """;

        private sealed class Feed(params string[] titles) : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) =>
                Encoding.UTF8.GetBytes("<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(titles.Select((title, i) =>
                    $"<item><title>{title}</title><link>magnet:?xt=urn:btih:{new string((char)('a' + i), 40)}</link></item>")) + "</channel></rss>");
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public int Calls;
            public Action? Before;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                Before?.Invoke();
                return TorrentMetainfo.Magnet(url);
            }
        }

        private sealed class Harness : IAsyncDisposable
        {
            public readonly ApiFixture Fixture = new();
            public readonly Acquirer Acquirer = new();
            public ControlledExecutionTests.Rpc Rpc = null!;
            private WebApplicationFactory<Program> factory = null!;
            private HttpClient client = null!;

            public static async Task<Harness> Start(string history, string? setting = null, string? yaml = null, params string[] titles)
            {
                var harness = new Harness();
                RssSimulationTests.Seed(harness.Fixture, history);
                File.WriteAllText(harness.Fixture.YamlPath, (yaml ?? RssSimulationTests.Configuration)
                    .Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true"));
                harness.Rpc = await ControlledExecutionTests.Rpc.Start();
                var feed = new Feed(titles.Length == 0 ? [Proper] : titles);
                harness.factory = harness.Fixture.CreateFactory().WithWebHostBuilder(b =>
                {
                    b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                    b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                    if (setting is not null) b.UseSetting(Setting, setting);
                    b.ConfigureServices(s =>
                    {
                        s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(feed);
                        s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(harness.Acquirer);
                        s.RemoveAll<ITransmissionClient>(); s.AddSingleton(harness.Rpc.Client);
                    });
                });
                harness.client = await SeriesEndpointTests.Login(harness.factory);
                await RssSimulationTests.Token(harness.client);
                return harness;
            }

            /// <summary>Changes the setting of the running application.</summary>
            public void Authorize(bool enabled) =>
                factory.Services.GetRequiredService<IConfiguration>()[Setting] = enabled ? "true" : "false";

            private async Task<JsonElement> Post(string path, object body)
            {
                using var response = await client.PostAsJsonAsync(path, body);
                var text = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode, text);
                return JsonDocument.Parse(text).RootElement.Clone();
            }

            public Task<JsonElement> Simulate() => Post("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            public Task<JsonElement> Plan(object? body = null) => Post("/api/execution/plan", body ?? new { task = "fixture_task" });
            public async Task<System.Net.HttpStatusCode> PlanStatus(object body)
            {
                using var response = await client.PostAsJsonAsync("/api/execution/plan", body);
                return response.StatusCode;
            }
            public Task<JsonElement> Confirm(JsonElement plan) => Post("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });

            public long RememberedFailures()
            {
                using var db = new SqliteConnection($"Data Source={Path.Combine(Fixture.DirectoryPath, "state.sqlite")};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM native_failures";
                return (long)command.ExecuteScalar()!;
            }

            public async ValueTask DisposeAsync()
            {
                client.Dispose();
                factory.Dispose();
                await Rpc.DisposeAsync();
                Fixture.Dispose();
            }
        }

        private static (string Decision, string Status, string Reason) Entry(JsonElement record, int index = 0)
        {
            var entry = record.GetProperty("entries")[index];
            return (entry.GetProperty("decision").GetString()!, entry.GetProperty("status").GetString()!, entry.GetProperty("reason").GetString()!);
        }

        private static string[] Trace(JsonElement record, string property = "provenance", int index = 0) =>
            record.GetProperty("entries")[index].GetProperty(property).EnumerateArray().Select(item => item.GetString()!).ToArray();

        [Fact]
        public async Task OneDownloadedReleaseIsSubmittedAsBefore()
        {
            await using var h = await Harness.Start(Single);

            var plan = await h.Plan();
            var result = await h.Confirm(plan);

            Assert.Equal(("accepted", "eligible"), (Entry(plan).Decision, Entry(plan).Status));
            Assert.Equal("submitted", Entry(result).Status);
            Assert.Equal(1, h.Rpc.Adds);
            Assert.DoesNotContain(Trace(result), line => line.Contains("repeated-download"));
        }

        [Fact]
        public async Task ARepeatedHistoryIsPreviewedAsAcceptedAndWithheldFromExecution()
        {
            await using var h = await Harness.Start(Repeated);

            var simulation = await h.Simulate();
            var plan = await h.Plan();
            var result = await h.Confirm(plan);

            // The preview keeps the decision Python would make, and says what it rests on.
            Assert.Equal("accepted", simulation.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.Contains("legacy-history:repeated-downloads-in-task", Trace(simulation, "trace"));
            foreach (var record in new[] { plan, result })
            {
                Assert.Equal(("accepted", "blocked", Withheld), Entry(record));
                Assert.Contains("execution-policy:repeated-download-history:withheld", Trace(record));
            }
            Assert.Equal("partial", result.GetProperty("status").GetString());
            Assert.Equal((0, 0, 0), (h.Acquirer.Calls, h.Rpc.Reads, h.Rpc.Adds));
            Assert.Equal(0, h.RememberedFailures());
            // Nothing was reserved: a later plan withholds it again instead of finding a receipt.
            var again = await h.Plan();
            Assert.Equal(("accepted", "blocked", Withheld), Entry(again));
            await h.Confirm(again);
            Assert.Equal(0, h.Rpc.Adds);
        }

        [Fact]
        public async Task AWithheldEntryIsSubmittedOnceAuthorizedAndItsReceiptStillProtectsIt()
        {
            await using var h = await Harness.Start(Repeated);
            var withheld = await h.Plan();
            await h.Confirm(withheld);

            h.Authorize(true);
            // The earlier plan is spent: confirming it again returns its receipt.
            Assert.Equal(("accepted", "blocked", Withheld), Entry(await h.Confirm(withheld)));
            var plan = await h.Plan();
            var result = await h.Confirm(plan);

            Assert.Equal("eligible", Entry(plan).Status);
            Assert.Equal("submitted", Entry(result).Status);
            Assert.Contains("execution-policy:repeated-download-history:authorized", Trace(result));
            Assert.Equal(1, h.Rpc.Adds);
            // The receipt reports itself, whatever the setting says now.
            foreach (var enabled in new[] { true, false })
            {
                h.Authorize(enabled);
                Assert.Equal("filtered-out", Entry(await h.Plan()).Status);
            }
            Assert.Equal(1, h.Rpc.Adds);
        }

        [Fact]
        public async Task AuthorizationConfiguredAtStartupApplies()
        {
            await using var h = await Harness.Start(Repeated, "true");

            Assert.Equal("submitted", Entry(await h.Confirm(await h.Plan())).Status);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("false")]
        [InlineData("True")]
        [InlineData("TRUE")]
        [InlineData("1")]
        [InlineData("yes")]
        [InlineData(" true")]
        public async Task OnlyTheExactValueEnablesIt(string? value)
        {
            await using var h = await Harness.Start(Repeated, value);

            Assert.Equal(("accepted", "blocked", Withheld), Entry(await h.Confirm(await h.Plan())));
            Assert.Equal(0, h.Rpc.Adds);
        }

        [Fact]
        public async Task NoRequestOptionEnablesIt()
        {
            await using var h = await Harness.Start(Repeated);
            await h.Simulate();

            // The plan endpoint refuses fields it does not know.
            var status = await h.PlanStatus(new
            {
                task = "fixture_task", FLEXGET_REPEATED_DOWNLOAD_EXECUTION_ENABLED = "true", allowRepeatedDownloads = true
            });
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, status);
            var plan = await h.Plan();

            Assert.Equal(("accepted", "blocked", Withheld), Entry(plan));
        }

        private const string TwoSeries =
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}, {Other: {identified_by: ep}}]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'}}";
        private const string OtherSeries = "INSERT INTO series(id,name,name_lower,identified_by) VALUES(2,'Other','other','ep');";

        private static (string Status, string Reason)[] Outcomes(JsonElement record) =>
            record.GetProperty("entries").EnumerateArray()
                .Select(entry => (entry.GetProperty("status").GetString()!, entry.GetProperty("reason").GetString()!)).ToArray();

        /// <summary>An affected episode or series takes the unrelated one of the same task with it.</summary>
        [Theory]
        [InlineData("episode", "Show S01E02 720p")]
        [InlineData("series", "Other S01E01 720p")]
        public async Task AnUnrelatedEntryOfAnAffectedTaskIsWithheldToo(string unrelated, string title)
        {
            await using var h = await Harness.Start(Repeated + OtherSeries, yaml: unrelated == "series" ? TwoSeries : null, titles: [Proper, title]);

            var simulation = await h.Simulate();
            var plan = await h.Plan();
            var result = await h.Confirm(plan);

            Assert.All(simulation.GetProperty("entries").EnumerateArray(), entry =>
                Assert.Equal("accepted", entry.GetProperty("decision").GetString()));
            foreach (var record in new[] { plan, result })
            {
                Assert.Equal(("accepted", "blocked", Withheld), Entry(record, 0));
                Assert.Equal(("accepted", "blocked", Withheld), Entry(record, 1));
                Assert.Contains("execution-policy:repeated-download-history:withheld", Trace(record, index: 1));
            }
            Assert.Equal((0, 0, 0), (h.Acquirer.Calls, h.Rpc.Reads, h.Rpc.Adds));
            Assert.Equal(0, h.RememberedFailures());

            h.Authorize(true);
            // Nothing was reserved, so both are eligible, submitted once and then protected.
            var authorized = await h.Plan();
            Assert.Equal(["eligible", "eligible"], Outcomes(authorized).Select(o => o.Status));
            Assert.Equal(["submitted", "submitted"], Outcomes(await h.Confirm(authorized)).Select(o => o.Status));
            Assert.Equal(["filtered-out", "filtered-out"], Outcomes(await h.Plan()).Select(o => o.Status));
            Assert.Equal(2, h.Rpc.Adds);
        }

        /// <summary>
        /// Which tasks are withheld. The expectations are what a plan of the evaluator before the
        /// release order correction (commit 05f1e5f9) did with the same inputs.
        /// </summary>
        [Theory]
        [InlineData("repeated-episode-not-in-the-feed", true)]
        [InlineData("only-entry-of-the-series-rejected-by-history", true)]
        [InlineData("series-filtered-by-task-quality", true)]
        [InlineData("series-filtered-by-series-quality", true)]
        [InlineData("single-series", true)]
        [InlineData("affected-series-not-in-the-feed", false)]
        [InlineData("affected-series-not-configured", false)]
        [InlineData("two-different-qualities", false)]
        [InlineData("second-release-not-downloaded", false)]
        public async Task TheWithheldTasksAreThoseThatCouldNotBeEvaluatedBefore(string scenario, bool withheld)
        {
            var history = Repeated;
            string yaml = TwoSeries;
            string[] titles = ["Show S01E02 720p", "Other S01E01 720p"];
            switch (scenario)
            {
                case "only-entry-of-the-series-rejected-by-history":
                    titles = ["Show S01E01 720p", "Other S01E01 720p"];
                    break;
                case "series-filtered-by-task-quality":
                    yaml = yaml.Replace("retry_failed: false, ", "retry_failed: false, quality: 1080p, ");
                    titles = ["Show S01E02 720p", "Other S01E01 1080p"];
                    break;
                case "series-filtered-by-series-quality":
                    yaml = yaml.Replace("{Show: {identified_by: ep}}", "{Show: {identified_by: ep, quality: 1080p}}");
                    break;
                case "single-series":
                    yaml = RssSimulationTests.Configuration;
                    titles = ["Show S01E02 720p"];
                    break;
                case "affected-series-not-in-the-feed":
                    titles = ["Other S01E01 720p"];
                    break;
                case "affected-series-not-configured":
                    history = Repeated.Replace("VALUES(1,1,'S01E01'", "VALUES(1,3,'S01E01'") +
                        "INSERT INTO series(id,name,name_lower,identified_by) VALUES(3,'Third','third','ep');";
                    titles = ["Other S01E01 720p"];
                    break;
                case "two-different-qualities":
                    history = Repeated.Replace("(2,1,'720p',1,1)", "(2,1,'1080p',0,1)");
                    break;
                case "second-release-not-downloaded":
                    history = Repeated.Replace("(2,1,'720p',1,1)", "(2,1,'720p',1,0)");
                    break;
            }
            await using var h = await Harness.Start(history + OtherSeries, yaml: yaml, titles: titles);

            var result = await h.Confirm(await h.Plan());

            var outcomes = Outcomes(result);
            // The entry of the unaffected or unrelated episode comes last.
            if (withheld)
            {
                Assert.Equal(("blocked", Withheld), outcomes[^1]);
                Assert.DoesNotContain(outcomes, o => o.Status is "submitted" or "eligible");
                Assert.Equal((0, 0), (h.Acquirer.Calls, h.Rpc.Adds));
                Assert.Equal(0, h.RememberedFailures());
            }
            else
            {
                Assert.Equal("submitted", outcomes[^1].Status);
                Assert.DoesNotContain(outcomes, o => o.Reason == Withheld);
                Assert.Equal(outcomes.Count(o => o.Status == "submitted"), h.Rpc.Adds);
            }
        }

        [Fact]
        public async Task AnotherTaskWithoutTheConditionIsUnaffected()
        {
            const string yaml = "templates: {base: {seen: false, retry_failed: false}}\n" +
                "tasks:\n" +
                "  affected_task: {template: base, series: [{Show: {identified_by: ep}}, {Other: {identified_by: ep}}], rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'}\n" +
                "  fixture_task: {template: base, series: [{Other: {identified_by: ep}}], rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'}";
            await using var h = await Harness.Start(Repeated + OtherSeries, yaml: yaml, titles: [Proper, "Other S01E01 720p"]);

            var affected = await h.Confirm(await h.Plan(new { task = "affected_task" }));
            var unaffected = await h.Confirm(await h.Plan());

            Assert.Equal([Withheld, Withheld], Outcomes(affected).Select(o => o.Reason));
            Assert.Equal(["skipped", "submitted"], Outcomes(unaffected).Select(o => o.Status));
            Assert.DoesNotContain(Trace(unaffected, index: 1), line => line.Contains("repeated-download"));
            Assert.Equal(1, h.Rpc.Adds);
        }

        [Theory]
        [InlineData("false")]
        [InlineData("true")]
        public async Task ARejectedEntryStaysRejected(string setting)
        {
            await using var h = await Harness.Start(Repeated, setting, titles: "Show S01E01 720p");

            var result = await h.Confirm(await h.Plan());

            Assert.Equal(("rejected", "filtered-out"), (Entry(result).Decision, Entry(result).Status));
            Assert.NotEqual(Withheld, Entry(result).Reason);
            Assert.Equal(0, h.Rpc.Adds);
        }

        /// <summary>
        /// The setting is withdrawn after an eligible plan: before the torrent is acquired,
        /// during the acquisition, and after the reservation, just before the add.
        /// </summary>
        [Theory]
        [InlineData("before-confirmation")]
        [InlineData("during-acquisition")]
        [InlineData("after-reservation")]
        public async Task WithdrawingTheSettingStopsAnEligibleEntry(string moment)
        {
            await using var h = await Harness.Start(Repeated, "true");
            var plan = await h.Plan();
            Assert.Equal("eligible", Entry(plan).Status);
            if (moment == "before-confirmation") h.Authorize(false);
            if (moment == "during-acquisition") h.Acquirer.Before = () => h.Authorize(false);
            // Transmission is asked for the torrent after the reservation and before the add.
            if (moment == "after-reservation") h.Rpc.OnFind = () => h.Authorize(false);

            var result = await h.Confirm(plan);

            Assert.Equal(("accepted", "blocked", Withheld), Entry(result));
            Assert.Equal(0, h.Rpc.Adds);
            Assert.Equal(moment == "before-confirmation" ? 0 : 1, h.Acquirer.Calls);
            Assert.Equal(0, h.RememberedFailures());
            // Any reservation was released, so an authorized retry submits.
            h.Acquirer.Before = null;
            h.Rpc.OnFind = null;
            h.Authorize(true);
            Assert.Equal("submitted", Entry(await h.Confirm(await h.Plan())).Status);
            Assert.Equal(1, h.Rpc.Adds);
        }
    }
}
