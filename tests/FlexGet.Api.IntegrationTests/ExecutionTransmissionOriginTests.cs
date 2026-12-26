using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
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
    /// A task whose Transmission origin is not the operator-approved origin keeps its complete
    /// eligibility preview, reports the origin as an execution blocker and is rejected before any
    /// durable execution state exists. The origin of the task never replaces the approved
    /// origin, and the preview never contacts it.
    /// </summary>
    public sealed class ExecutionTransmissionOriginTests
    {
        private const string EpisodeXml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item></channel></rss>";
        private const string ApprovedRpcUrl = "http://127.0.0.1:9091/transmission/rpc";
        private const string ApprovedHost = "127.0.0.1";
        private const string ForeignHost = "other.invalid";

        /// <summary>An eligible series task with its own Transmission options.</summary>
        private static string Task(string transmission, string extra = "") =>
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', " + transmission + extra + "}}";

        /// <summary>A task that inherits the Transmission options of its template.</summary>
        private static string InheritedTask(string host) =>
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}], transmission: {host: " + host + ", port: 9091}}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'}}";

        private static string Transmission(string host) => "transmission: {host: " + host + ", port: 9091}";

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
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", ApprovedRpcUrl);
                builder.UseSetting("FLEXGET_TRANSMISSION_SERIES_DIR", "/volume1/video/Series");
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

        /// <summary>The stable error code of a preview that cannot be built at all.</summary>
        private static async Task<(HttpStatusCode Status, string Code)> PlanError(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, JsonDocument.Parse(text).RootElement.GetProperty("error").GetString()!);
        }

        [Theory]
        [InlineData("transmission: true")]
        [InlineData("transmission: {host: 127.0.0.1, port: 9091}")]
        public async Task AnApprovedTaskOriginHasNoExecutionBlocker(string transmission)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(transmission));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
        }

        [Fact]
        public async Task AnUnapprovedTaskOriginKeepsTheEligibilityPreviewAndReportsABlocker()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ForeignHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal("transmission-origin-not-approved", plan.GetProperty("executionBlocker").GetString());
            // The accepted decision, its reason and its provenance stay complete.
            var entry = plan.GetProperty("entries")[0];
            Assert.Equal("accepted", entry.GetProperty("decision").GetString());
            Assert.Equal("eligible", entry.GetProperty("status").GetString());
            Assert.False(string.IsNullOrEmpty(entry.GetProperty("reason").GetString()));
            Assert.NotEmpty(entry.GetProperty("provenance").EnumerateArray());
            // The preview never contacts a Transmission origin and never acquires a torrent.
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
            // The rejected origin is never named in the response.
            Assert.DoesNotContain(ForeignHost, plan.GetRawText());
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
        }

        [Fact]
        public async Task AnInheritedTemplateOriginIsReportedAsABlocker()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, InheritedTask(ForeignHost));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal("transmission-origin-not-approved", plan.GetProperty("executionBlocker").GetString());
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
        }


        [Fact]
        public async Task AnUnapprovedTaskOriginRejectsTheConfirmationBeforeAnyDurableWrite()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ForeignHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var (status, code) = await Confirm(client, plan);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("transmission-origin-not-approved", code);
            // No receipt, no reservation, no acquisition and no Transmission submission.
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
        }

        [Fact]
        public async Task AnOriginThatIsCorrectedAfterThePreviewStillBlocksTheOldPlan()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ForeignHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal("transmission-origin-not-approved", plan.GetProperty("executionBlocker").GetString());
            // The configuration is corrected after the preview.
            File.WriteAllText(f.YamlPath, Task(Transmission(ApprovedHost)));
            var (status, code) = await Confirm(client, plan);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("transmission-origin-not-approved", code);
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            // Only a new preview authorizes the submission.
            var next = await Plan(client);
            Assert.Equal(JsonValueKind.Null, next.GetProperty("executionBlocker").ValueKind);
            using var confirmed = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = next.GetProperty("id").GetString(), confirm = true });
            confirmed.EnsureSuccessStatusCode();
            Assert.Equal("submitted", JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
        }


        [Fact]
        public async Task AnOriginThatChangesToAnUnapprovedOneAfterThePreviewRejectsTheConfirmation()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ApprovedHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            // The task changes to an origin that the server does not approve.
            File.WriteAllText(f.YamlPath, Task(Transmission(ForeignHost)));
            var (status, code) = await Confirm(client, plan);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("transmission-origin-not-approved", code);
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
        }

        [Fact]
        public async Task AnUnapprovedOriginIsBlockedAndANotificationRequirementIsNot()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ForeignHost), ", notify: true"));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            // The origin is reported first: the task could not reach the approved daemon at all.
            Assert.Equal("transmission-origin-not-approved", plan.GetProperty("executionBlocker").GetString());
            var (status, code) = await Confirm(client, plan);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("transmission-origin-not-approved", code);
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            // With an approved origin the notification is not a guard: the execution runs.
            File.WriteAllText(f.YamlPath, Task(Transmission(ApprovedHost), ", notify: true"));
            var notified = await Plan(client);
            Assert.Equal(JsonValueKind.Null, notified.GetProperty("executionBlocker").ValueKind);
            using var confirmed = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = notified.GetProperty("id").GetString(), confirm = true });
            confirmed.EnsureSuccessStatusCode();
            var receipt = JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
        }

        [Fact]
        public async Task TheManualSubmissionPathIsUnaffectedByAnUnapprovedTaskOrigin()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ForeignHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // The manual path uses the server configuration only, never the task configuration.
            using var inspect = await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://fixture.invalid/show.s01e01.torrent" });
            Assert.Equal(HttpStatusCode.OK, inspect.StatusCode);
            var manual = JsonDocument.Parse(await inspect.Content.ReadAsStringAsync()).RootElement.Clone();
            using var confirmed = await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = manual.GetProperty("id").GetString(), confirm = true });
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            var receipt = JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("manual", receipt.GetProperty("origin").GetString());
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
        }

        /// <summary>
        /// The confirmation guard validates the Transmission configuration completely. A
        /// configuration that cannot be used is rejected with its own stable error code, before
        /// the execution ledger, the native state, a reservation, an acquisition or a
        /// Transmission request exists.
        /// </summary>
        [Theory]
        [InlineData("transmission: false", "transmission-task-disabled")]
        [InlineData("transmission: {host: 127.0.0.1, port: 9091, action: purge}", "transmission-action-unsupported")]
        [InlineData("transmission: {host: 127.0.0.1, port: 9091, unsupported_option: true}", "transmission-options-unsupported")]
        [InlineData("transmission: {host: 127.0.0.1, port: 70000}", "transmission-connection-invalid")]
        [InlineData("transmission: {host: other.invalid, port: 9091, action: purge}", "transmission-action-unsupported")]
        public async Task AnUnusableTransmissionConfigurationAfterThePreviewRejectsTheConfirmationBeforeAnyDurableWrite(string transmission, string code)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ApprovedHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // The preview is approved and complete.
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            // The current task configuration becomes unusable after the preview.
            File.WriteAllText(f.YamlPath, Task(transmission));
            var (status, error) = await Confirm(client, plan);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            // The stable code of the configuration failure is kept. A specific configuration
            // error is never replaced by the generic origin error.
            Assert.Equal(code, error);
            // No acquisition and no Transmission request.
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
            // No execution receipt.
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            var owner = await NativeStateTests.OwnerId(factory);
            var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            Assert.Empty(history.List(owner));
            // No native state mutation.
            var state = factory.Services.GetRequiredService<NativeStateStore>().Read(owner);
            Assert.Empty(state.Seen); Assert.Empty(state.Failures);
            // No reservation change.
            Assert.Null(history.Endpoint(plan.GetProperty("id").GetString()!, "E1"));
            var configuration = factory.Services.GetRequiredService<IConfiguration>();
            var submissions = factory.Services.GetRequiredService<TransmissionSubmissionService>();
            Assert.False(history.HasIdentity(submissions.HashIdentity(TransmissionSettings.Read(configuration), TorrentMetainfo.Parse(TransmissionTests.Metainfo()).Hash)));
        }

        /// <summary>
        /// The confirmation guard reports the same stable code as the preview for the same
        /// configuration, and a foreign origin never replaces a specific configuration error.
        /// </summary>
        [Theory]
        [InlineData("transmission: false", "transmission-task-disabled")]
        [InlineData("transmission: {host: 127.0.0.1, port: 9091, action: purge}", "transmission-action-unsupported")]
        [InlineData("transmission: {host: 127.0.0.1, port: 9091, unsupported_option: true}", "transmission-options-unsupported")]
        [InlineData("transmission: {host: 127.0.0.1, port: 70000}", "transmission-connection-invalid")]
        [InlineData("transmission: {host: other.invalid, port: 9091, action: purge}", "transmission-action-unsupported")]
        public async Task ThePreviewAndTheConfirmationGuardReportTheSameCodeForTheSameConfiguration(string transmission, string code)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // The preview of an unusable configuration fails with its own stable code.
            File.WriteAllText(f.YamlPath, Task(transmission));
            var (status, error) = await PlanError(client);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal(code, error);
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
        }

        [Fact]
        public async Task AnApprovedTransmissionConfigurationStillExecutesNormally()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, Task(Transmission(ApprovedHost)));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new Acquirer();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            using var confirmed = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await confirmed.Content.ReadAsStringAsync();
            Assert.True(confirmed.IsSuccessStatusCode, text);
            var receipt = JsonDocument.Parse(text).RootElement;
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            // The receipt, the reservation and the native state exist after a normal execution.
            var owner = await NativeStateTests.OwnerId(factory);
            var history = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            Assert.Single(history.List(owner));
            Assert.NotNull(history.Endpoint(receipt.GetProperty("id").GetString()!, "E1"));
            Assert.NotEmpty(factory.Services.GetRequiredService<NativeStateStore>().Read(owner).Seen);
        }
    }
}

