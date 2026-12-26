using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The confirmation validates the current authoritative task configuration before any durable
    /// execution state exists. An unusable configuration fails closed and is never mistaken for
    /// a configuration without notification requirements.
    /// </summary>
    public sealed class ExecutionConfigurationGuardTests
    {
        private const string EpisodeXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item></channel></rss>";
        private const string Templates = "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}]}}";

        /// <summary>An eligible series task that inherits its options from a template.</summary>
        private static string Task(string transmission, string extra = "", string templateExtra = "") =>
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}]" + templateExtra + "}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', " + transmission + extra + "}}";

        private static string Transmission(bool mappingStyle) => mappingStyle ? "transmission: {host: 127.0.0.1, port: 9091}" : "transmission: true";

        private sealed class Feed : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(EpisodeXml);
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public int Calls;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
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

        private static async Task<(HttpStatusCode Status, string Code)> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, JsonDocument.Parse(text).RootElement.GetProperty("error").GetString()!);
        }

        /// <summary>The receipt of a confirmed execution.</summary>
        private static async Task<JsonElement> ConfirmReceipt(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        /// <summary>
        /// Applies the configuration change of a scenario. The scenarios cover every way in which
        /// the current configuration can stop authorizing the previewed task.
        /// </summary>
        private static void Change(ApiFixture fixture, string scenario)
        {
            switch (scenario)
            {
                case "configuration-deleted": File.Delete(fixture.YamlPath); break;
                // A directory in place of the file is unreadable on every supported platform.
                case "configuration-inaccessible": File.Delete(fixture.YamlPath); Directory.CreateDirectory(fixture.YamlPath); break;
                case "configuration-malformed": File.WriteAllText(fixture.YamlPath, "tasks: {fixture_task: {rss: 'https://fixture.invalid/feed'\n"); break;
                case "task-removed": File.WriteAllText(fixture.YamlPath, Templates); break;
                case "task-renamed": File.WriteAllText(fixture.YamlPath, Templates + "\ntasks: {other_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}"); break;
                case "template-removed": File.WriteAllText(fixture.YamlPath, "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}"); break;
                case "template-invalid": File.WriteAllText(fixture.YamlPath, "templates: {base: 'not-a-mapping'}\ntasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}"); break;
                default: throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown configuration scenario.");
            }
        }

        [Theory]
        [InlineData("configuration-deleted", false)]
        [InlineData("configuration-deleted", true)]
        [InlineData("configuration-inaccessible", false)]
        [InlineData("configuration-inaccessible", true)]
        [InlineData("configuration-malformed", false)]
        [InlineData("configuration-malformed", true)]
        [InlineData("task-removed", false)]
        [InlineData("task-removed", true)]
        [InlineData("task-renamed", false)]
        [InlineData("task-renamed", true)]
        [InlineData("template-removed", false)]
        [InlineData("template-removed", true)]
        [InlineData("template-invalid", false)]
        [InlineData("template-invalid", true)]
        public async Task AnUnusableCurrentConfigurationRejectsTheConfirmationBeforeAnyDurableWrite(string scenario, bool mappingStyle)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var legacy = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            // The preview is eligible before the configuration changes.
            var plan = await Plan(client);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            Change(f, scenario);
            var (status, code) = await Confirm(client, plan);
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal("execution-configuration-unavailable", code);
            // Nothing was acquired, submitted, reserved or written.
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Reads);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMissingOrInvalidConfigurationPathRejectsTheConfirmationBeforeAnyDurableWrite(bool mappingStyle)
        {
            foreach (var invalid in new[] { false, true })
            {
                using var f = new ApiFixture(); RssSimulationTests.Seed(f);
                File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle)));
                await using var rpc = await ControlledExecutionTests.Rpc.Start();
                var acquire = new Acquirer();
                using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
                var plan = await Plan(client);
                Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
                // The configured path itself is missing or names a file that does not exist.
                factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_CONFIG_PATH"] =
                    invalid ? Path.Combine(f.DirectoryPath, "absent.yml") : "";
                var (status, code) = await Confirm(client, plan);
                Assert.Equal(HttpStatusCode.Conflict, status);
                Assert.Equal("execution-configuration-unavailable", code);
                Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Reads);
                Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            }
        }

        [Theory]
        [InlineData("task-notification", false)]
        [InlineData("task-notification", true)]
        [InlineData("email-notification", false)]
        [InlineData("email-notification", true)]
        [InlineData("template-notification", false)]
        [InlineData("template-notification", true)]
        public async Task ANewNotificationRequirementStopsTheSubmissionWithoutBlockingTheConfirmation(string scenario, bool mappingStyle)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            switch (scenario)
            {
                // The task itself declares the notification requirement.
                case "task-notification": File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle), ", notify: true")); break;
                // The other supported notification form is a requirement as well.
                case "email-notification": File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle), ", email: true")); break;
                // The inherited template declares the notification requirement.
                case "template-notification": File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle), templateExtra: ", notify: true")); break;
                default: throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown notification scenario.");
            }
            // A notification never blocks a confirmation. The configuration of the preview is no
            // longer the configuration of the task, so nothing is acquired and nothing is
            // submitted.
            var receipt = await ConfirmReceipt(client, plan);
            Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("execution-sources-changed", receipt.GetProperty("entries")[0].GetProperty("reason").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Reads);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARemovedNotificationRequirementStopsTheSubmissionUntilANewPreviewExists(bool mappingStyle)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle), ", notify: true"));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // The preview of a notification task is complete and is not blocked.
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            // The notification requirement is removed after the preview.
            File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle)));
            var receipt = await ConfirmReceipt(client, plan);
            Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("execution-sources-changed", receipt.GetProperty("entries")[0].GetProperty("reason").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            // Only a new preview authorizes the submission.
            var next = await Plan(client);
            Assert.Equal(JsonValueKind.Null, next.GetProperty("executionBlocker").ValueKind);
            using var confirmed = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = next.GetProperty("id").GetString(), confirm = true });
            confirmed.EnsureSuccessStatusCode();
            Assert.Equal("submitted", JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARemovedTemplateNotificationStopsTheSubmissionUntilANewPreviewExists(bool mappingStyle)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle), templateExtra: ", notify: true"));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            // The template loses its notification requirement after the preview.
            File.WriteAllText(f.YamlPath, Task(Transmission(mappingStyle)));
            var receipt = await ConfirmReceipt(client, plan);
            Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("execution-sources-changed", receipt.GetProperty("entries")[0].GetProperty("reason").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            var next = await Plan(client);
            Assert.Equal(JsonValueKind.Null, next.GetProperty("executionBlocker").ValueKind);
        }
    }
}

