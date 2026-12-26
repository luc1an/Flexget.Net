using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A configuration that changes while an execution runs. The existing source generation and
    /// fingerprint protections decide whether a Transmission add may still happen, and the
    /// documented reservation semantics decide what the failed execution leaves behind.
    /// </summary>
    public sealed class ExecutionConfigurationRaceTests
    {
        private const string EpisodeXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item></channel></rss>";
        private const string Configuration = "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}";

        private sealed class Feed : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(EpisodeXml);
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public int Calls; public Action? Before;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                Before?.Invoke();
                cancellation.ThrowIfCancellationRequested();
                return TorrentMetainfo.Parse(TransmissionTests.Metainfo());
            }
        }

        private static WebApplicationFactory<Program> Factory(ApiFixture fixture, ControlledExecutionTests.Rpc rpc, Acquirer acquire) =>
            fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(new Feed());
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

        private static async Task<JsonElement> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        /// <summary>The source generation of the configuration that is current now.</summary>
        private static async Task<string> CurrentGeneration(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("sourceGeneration").GetString()!;
        }

        [Fact]
        public async Task AConfigurationChangeDuringTheAcquisitionPreventsTheTransmissionAdd()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
            var acquire = new Acquirer { Before = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(15))); } };
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var generation = plan.GetProperty("sourceGeneration").GetString();
            var confirm = client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            try
            {
                Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(15))));
                // The task gains a notification requirement while the execution runs.
                File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("transmission: true", "transmission: true, notify: true"));
                release.Set();
                using var response = await confirm;
                response.EnsureSuccessStatusCode();
                var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                var entry = receipt.GetProperty("entries")[0];
                Assert.Equal("failed", entry.GetProperty("status").GetString());
                Assert.Equal("execution-sources-changed", entry.GetProperty("reason").GetString());
                Assert.Equal(0, rpc.Adds);
                // The source generation of the authorized plan is stale.
                Assert.NotEqual(generation, await CurrentGeneration(client));
            }
            finally { release.Set(); }
        }

        [Fact]
        public async Task AConfigurationChangeAfterTheReservationReleasesTheUnusedReservation()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            // The configuration changes between the reservation and the Transmission add.
            rpc.OnFind = () => File.AppendAllText(f.YamlPath, "\n# changed during the execution\n");
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            var entry = receipt.GetProperty("entries")[0];
            Assert.Equal("failed", entry.GetProperty("status").GetString());
            Assert.Equal("execution-evidence-changed", entry.GetProperty("reason").GetString());
            Assert.Equal(0, rpc.Adds);
            // The unused reservation of a failed pre-add attempt is released.
            var next = await Plan(client);
            Assert.Equal("eligible", next.GetProperty("entries")[0].GetProperty("status").GetString());
        }

        [Fact]
        public async Task AnUncertainOutcomeRetainsItsReservationWhenTheConfigurationChanges()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); File.WriteAllText(f.YamlPath, Configuration);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            rpc.FailAfterAdd = true;
            // The configuration changes while the Transmission add is in flight and its result is lost.
            rpc.OnAdd = () => File.AppendAllText(f.YamlPath, "\n# changed during the execution\n");
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            var entry = receipt.GetProperty("entries")[0];
            Assert.Equal("reconciliation-required", entry.GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            // An uncertain outcome keeps its reservation and is never retried automatically.
            var next = await Plan(client);
            Assert.Equal("native-receipt-present", next.GetProperty("entries")[0].GetProperty("status").GetString());
            using var reconciled = await client.PostAsync("/api/execution/history/" + receipt.GetProperty("id").GetString() + "/reconcile", null);
            reconciled.EnsureSuccessStatusCode();
            Assert.Equal("already-present", JsonDocument.Parse(await reconciled.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
        }
    }
}
