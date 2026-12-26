using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Trackers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class TaskReadinessTests
    {
        private static async Task<JsonElement> Readiness(HttpClient client)
        {
            var text = await client.GetStringAsync("/api/management/readiness");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static JsonElement Task(JsonElement report, string name) =>
            report.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("name").GetString() == name);

        private static string[] Codes(JsonElement state) =>
            state.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()!).ToArray();

        [Fact]
        public async Task ValidTaskIsReadyForSimulationAndBlockedForSubmissionWhileTransmissionIsDisabled()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var report = await Readiness(client);
            var task = Task(report, "fixture_task");
            Assert.Equal("ready", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.Equal("blocked", task.GetProperty("execution").GetProperty("state").GetString());
            Assert.Contains("execution-disabled", Codes(task.GetProperty("execution")));
            Assert.Contains("transmission-not-configured", Codes(task.GetProperty("execution")));
            // The feed is not fetched while listing tasks.
            Assert.Contains("rss-source-unverified", Codes(task.GetProperty("simulation")));
            var unverified = task.GetProperty("simulation").GetProperty("diagnostics").EnumerateArray()
                .Single(d => d.GetProperty("code").GetString() == "rss-source-unverified");
            Assert.True(unverified.GetProperty("requiresConnectivity").GetBoolean());
            Assert.Equal("info", unverified.GetProperty("severity").GetString());
        }

        [Fact]
        public async Task UnsupportedPluginBlocksSimulationAndExecution()
        {
            using var f = new ApiFixture();
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    exotic_plugin: true\n");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var task = Task(await Readiness(client), "fixture_task");
            Assert.Equal("blocked", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.Equal("blocked", task.GetProperty("execution").GetProperty("state").GetString());
            var diagnostic = task.GetProperty("simulation").GetProperty("diagnostics").EnumerateArray()
                .Single(d => d.GetProperty("code").GetString() == "unsupported-plugin");
            Assert.Equal("exotic_plugin", diagnostic.GetProperty("context").GetString());
            Assert.Equal("blocked", diagnostic.GetProperty("impact").GetString());
            Assert.False(string.IsNullOrWhiteSpace(diagnostic.GetProperty("explanation").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(diagnostic.GetProperty("action").GetString()));
        }

        [Fact]
        public async Task MissingFilesystemMountMakesTheSimulationUnavailable()
        {
            using var f = new ApiFixture();
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    exists_series: /configured/series\n");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var task = Task(await Readiness(client), "fixture_task");
            Assert.Equal("unavailable", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.Contains("filesystem-mount-missing", Codes(task.GetProperty("simulation")));
            // A missing mount never becomes an empty verified history.
            Assert.DoesNotContain("filesystem-mount-unverified", Codes(task.GetProperty("simulation")));
        }

        [Fact]
        public async Task MappedFilesystemIsReportedAsUnverifiedUntilASimulationScansIt()
        {
            using var f = new ApiFixture();
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    exists_series: /configured/series\n");
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", "{\"/configured/series\":\"/app/media/series\"}"));
            using var client = await SeriesEndpointTests.Login(factory);
            var task = Task(await Readiness(client), "fixture_task");
            Assert.Equal("ready", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.Contains("filesystem-mount-unverified", Codes(task.GetProperty("simulation")));
            var diagnostic = task.GetProperty("simulation").GetProperty("diagnostics").EnumerateArray()
                .Single(d => d.GetProperty("code").GetString() == "filesystem-mount-unverified");
            Assert.True(diagnostic.GetProperty("requiresConnectivity").GetBoolean());
        }

        [Fact]
        public async Task PrivateFeedAddressIsRejectedWithoutContactingIt()
        {
            using var f = new ApiFixture();
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'http://127.0.0.1/private-feed'\n");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var task = Task(await Readiness(client), "fixture_task");
            Assert.Equal("blocked", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.Contains("rss-source-not-allowed", Codes(task.GetProperty("simulation")));
        }

        [Fact]
        public async Task TransmissionOptionProblemsAreReportedWithTheirExistingCodes()
        {
            using var f = new ApiFixture();
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    transmission: {host: other.invalid, port: 9091}\n");
            using var factory = f.CreateFactory().WithWebHostBuilder(b =>
            {
                b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            });
            using var client = await SeriesEndpointTests.Login(factory);
            var task = Task(await Readiness(client), "fixture_task");
            Assert.Equal("ready", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.Equal("blocked", task.GetProperty("execution").GetProperty("state").GetString());
            Assert.Contains("transmission-origin-not-approved", Codes(task.GetProperty("execution")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NotificationRequirementIsReportedOnceAndNeverBlocksTheSimulation(bool mappingStyle)
        {
            using var f = new ApiFixture();
            var transmission = mappingStyle ? "transmission: {host: 127.0.0.1, port: 9091}" : "transmission: true";
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    " + transmission + "\n    notify: true\n");
            using var factory = f.CreateFactory().WithWebHostBuilder(b =>
            {
                b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            });
            using var client = await SeriesEndpointTests.Login(factory);
            var task = Task(await Readiness(client), "fixture_task");
            // A notification requirement never blocks the simulation.
            Assert.Equal("ready", task.GetProperty("simulation").GetProperty("state").GetString());
            Assert.DoesNotContain("notification-configuration-invalid", Codes(task.GetProperty("simulation")));
            // The execution is not blocked either: a notification is a secondary effect.
            Assert.Equal("ready", task.GetProperty("execution").GetProperty("state").GetString());
            var notifications = task.GetProperty("execution").GetProperty("diagnostics").EnumerateArray()
                .Where(d => d.GetProperty("code").GetString() == "notification-configuration-invalid").ToArray();
            Assert.Single(notifications);
            Assert.Equal("notify", notifications[0].GetProperty("context").GetString());
            Assert.Equal("warning", notifications[0].GetProperty("severity").GetString());
            Assert.Equal("none", notifications[0].GetProperty("impact").GetString());
        }

        [Fact]
        public async Task InvalidConfigurationIsReportedAsUnavailableInsteadOfReady()
        {
            using var f = new ApiFixture();
            File.WriteAllText(f.YamlPath, "tasks: [PRIVATE_SECRET");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var report = await Readiness(client);
            Assert.Empty(report.GetProperty("tasks").EnumerateArray());
            Assert.Equal("unavailable", report.GetProperty("server").GetProperty("state").GetString());
            Assert.Contains("configuration-unavailable", Codes(report.GetProperty("server")));
        }

        [Fact]
        public async Task ReadinessRequiresAuthenticationAndExposesNoSecrets()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            using var factory = f.CreateFactory();
            using var anonymous = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/management/readiness")).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            var text = await client.GetStringAsync("/api/management/readiness");
            Assert.DoesNotContain("PRIVATE_FEED_TOKEN", text);
            Assert.DoesNotContain("fixture-secret-marker", text);
            Assert.DoesNotContain("passkey", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(f.DirectoryPath, text);
            Assert.DoesNotContain("fixture-admin", text);
        }

        [Fact]
        public async Task ReadinessFollowsConfigurationUpdates()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal("ready", Task(await Readiness(client), "fixture_task").GetProperty("simulation").GetProperty("state").GetString());
            File.WriteAllText(f.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    exotic_plugin: true\n");
            Assert.Equal("blocked", Task(await Readiness(client), "fixture_task").GetProperty("simulation").GetProperty("state").GetString());
        }

        [Fact]
        public async Task UnreadableTrackerCredentialsAreReportedAtServerLevel()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_AUTH_DB"] = Path.Combine(f.DirectoryPath, "auth.sqlite") }).Build();
            using var factory = f.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<PrivateTrackerStore>();
                    services.AddSingleton(new PrivateTrackerStore(config, new EphemeralDataProtectionProvider()));
                });
            });
            // The stored passkey is written with the server keys and read with different ones.
            var writer = new PrivateTrackerStore(config, factory.Services.GetRequiredService<IDataProtectionProvider>());
            writer.Save(new PrivateTrackerInput(null, "tracker.invalid", true, "passkey", "SECRET-PASSKEY"));
            using var client = await SeriesEndpointTests.Login(factory);
            var report = await Readiness(client);
            Assert.Contains("private-tracker-credentials-unavailable", Codes(report.GetProperty("server")));
            Assert.DoesNotContain("SECRET-PASSKEY", report.GetRawText());
        }
    }
}