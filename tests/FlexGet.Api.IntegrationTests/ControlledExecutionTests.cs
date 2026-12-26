using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ControlledExecutionTests
    {
        private sealed class Feed : IConfiguredRssFetcher
        {
            public bool SecondEpisode;
            public string Title = "Show S01E01 1080p";
            public string Link = "https://fixture.invalid/PRIVATE_TORRENT";
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes("<rss version='2.0'><channel><title>Fixture</title><item><title>" + Title + "</title><link>" + Link.Replace("&", "&amp;") + "</link></item>" + (SecondEpisode ? "<item><title>Show S01E02 1080p</title><link>https://fixture.invalid/second</link></item>" : "") + "</channel></rss>");
        }
        private sealed class FakeAcquirer : ITorrentAcquirer
        {
            public int Calls; public Action? Before; public string Name = "Show.S01E01.1080p.mkv"; public Func<string, ITorrentPayload>? Payload;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation) { Calls++; Before?.Invoke(); cancellation.ThrowIfCancellationRequested(); return Payload is not null ? Payload(url) : url.StartsWith("magnet:") ? TorrentMetainfo.Magnet(url) : TorrentMetainfo.Parse(TransmissionTests.Metainfo(Name)); }
        }
        internal sealed class Rpc : IAsyncDisposable
        {
            public int Adds, Reads, Labels; public bool FailAfterAdd; public bool RejectNextAdd; public Action? OnFind; public Action? OnAdd; public readonly HashSet<string> Hashes = []; public readonly List<string> Directories = [];
            private readonly WebApplication server;
            public ITransmissionClient Client { get; }
            private Rpc(WebApplication app) { server = app; Client = new TransmissionClient(() => app.GetTestServer().CreateHandler()); }
            public static async Task<Rpc> Start()
            {
                var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer(); var app = builder.Build(); var rpc = new Rpc(app);
                app.MapPost("/transmission/rpc", async context =>
                {
                    if (context.Request.Headers["X-Transmission-Session-Id"] != "fixture-session") { context.Response.StatusCode = 409; context.Response.Headers["X-Transmission-Session-Id"] = "fixture-session"; return; }
                    using var json = await JsonDocument.ParseAsync(context.Request.Body); var root = json.RootElement; string method = root.GetProperty("method").GetString()!;
                    object args;
                    if (method == "session-get") { rpc.Reads++; args = new Dictionary<string, object> { ["rpc-version"] = 16, ["rpc-version-minimum"] = 1, ["start-added-torrents"] = true }; }
                    else if (method == "torrent-set") { rpc.Labels++; args = new { }; }
                    else if (method == "torrent-get")
                    {
                        rpc.OnFind?.Invoke();
                        rpc.Reads++; string hash = root.GetProperty("arguments").GetProperty("ids")[0].GetString()!;
                        args = new { torrents = rpc.Hashes.Contains(hash) ? new[] { new { id = 7, hashString = hash } } : [] };
                    }
                    else
                    {
                        Assert.Equal("torrent-add", method); rpc.Adds++;
                        if (rpc.RejectNextAdd)
                        {
                            rpc.RejectNextAdd = false; context.Response.ContentType = "application/json";
                            await JsonSerializer.SerializeAsync(context.Response.Body, new { result = "PRIVATE configured rejection", arguments = new { } }); return;
                        }
                        var input = root.GetProperty("arguments");
                        if (input.TryGetProperty("download-dir", out var directory)) rpc.Directories.Add(directory.GetString()!);
                        string hash = input.TryGetProperty("metainfo", out var data) ? TorrentMetainfo.Parse(Convert.FromBase64String(data.GetString()!)).Hash : TorrentMetainfo.Magnet(input.GetProperty("filename").GetString()!).Hash;
                        bool duplicate = !rpc.Hashes.Add(hash);
                        rpc.OnAdd?.Invoke();
                        if (rpc.FailAfterAdd) throw new HttpRequestException("PRIVATE upstream disconnect after acceptance");
                        args = new Dictionary<string, object> { [duplicate ? "torrent-duplicate" : "torrent-added"] = new { id = 7, hashString = hash } };
                    }
                    context.Response.ContentType = "application/json";
                    await JsonSerializer.SerializeAsync(context.Response.Body, new { result = "success", arguments = args });
                });
                await app.StartAsync(); return rpc;
            }
            public ValueTask DisposeAsync() => server.DisposeAsync();
        }
        private static void Seed(ApiFixture fixture, string extra = "")
        {
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true" + extra));
        }
        /// <summary>A task that requests notifications, with a boolean or a mapping Transmission block.</summary>
        private static void SeedNotification(ApiFixture fixture, bool mappingStyle)
        {
            RssSimulationTests.Seed(fixture);
            var transmission = mappingStyle ? "transmission: {host: 127.0.0.1, port: 9091}" : "transmission: true";
            File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'",
                "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', " + transmission + ", notify: true"));
        }

        private static WebApplicationFactory<Program> Factory(ApiFixture fixture, Rpc rpc, Feed feed, FakeAcquirer acquire, bool enabled = true) => fixture.CreateFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", enabled ? "true" : "false"); b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            b.ConfigureServices(s => { s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(feed); s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(acquire); s.RemoveAll<ITransmissionClient>(); s.AddSingleton(rpc.Client); });
        });
        private static async Task<JsonElement> Plan(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text); return JsonDocument.Parse(text).RootElement.Clone();
        }
        private static async Task<JsonElement> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text); return JsonDocument.Parse(text).RootElement.Clone();
        }
        [Fact]
        public async Task DryRunAndSimulationHaveNoAcquisitionOrRpcEffectsAndExecutionIsIdempotent()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var legacy = SHA256.HashData(File.ReadAllBytes(f.DatabasePath)); var yaml = File.ReadAllBytes(f.YamlPath);
            var plan = await Plan(client); Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            Assert.Contains("\"items\":[]", await client.GetStringAsync("/api/simulation/runs"));
            using var simulation = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true }); simulation.EnsureSuccessStatusCode();
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads);
            var result = await Confirm(client, plan); Assert.Equal("submitted", result.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds);
            var replay = await Confirm(client, plan); Assert.Equal(result.GetRawText(), replay.GetRawText()); Assert.Equal(1, rpc.Adds);
            var next = await Plan(client); Assert.Equal("filtered-out", next.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(f.DatabasePath))); Assert.Equal(yaml, File.ReadAllBytes(f.YamlPath));
            Assert.DoesNotContain("PRIVATE", result.GetRawText()); Assert.Contains("not-implemented-legacy-read-only", result.GetRawText());
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StrictContentIsDeferredDuringPlanningAndActuallyCheckedAfterAcquisition(bool banned)
        {
            using var f = new ApiFixture(); Seed(f, ", content_filter: {strict: true, require: '*.mkv'}"); await using var rpc = await Rpc.Start(); var acquire = new FakeAcquirer { Name = banned ? "Show.S01E01.exe" : "Show.S01E01.mkv" };
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client); Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            var result = await Confirm(client, plan); Assert.Equal(banned ? "filtered-out" : "submitted", result.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(banned ? 0 : 1, rpc.Adds);
        }
        [Fact]
        public async Task MagnetsArePreservedAndStrictMetadataCannotBeInvented()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); var feed = new Feed { Link = "magnet:?xt=urn:btih:" + new string('a', 40) }; var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, feed, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Confirm(client, await Plan(client)); Assert.Equal("submitted", result.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Contains(new string('a', 40), rpc.Hashes);
        }
        [Fact]
        public async Task DisabledUnknownInputsAndConfirmationAreEnforced()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, new(), acquire, false); using var anonymous = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/execution/history")).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" })).StatusCode);
            await RssSimulationTests.Token(client);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task", url = "http://127.0.0.1/PRIVATE" })).StatusCode);
            var plan = await Plan(client);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = false })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true })).StatusCode);
            Assert.Equal(0, rpc.Adds); Assert.Equal(0, acquire.Calls);
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NotificationTasksKeepTheirEligibilityPreviewAndAreNotBlockedByTheNotification(bool mappingStyle)
        {
            using var f = new ApiFixture(); SeedNotification(f, mappingStyle); await using var rpc = await Rpc.Start();
            var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            // The eligibility preview is complete and keeps its decision and its provenance. A
            // notification is a secondary effect: it never blocks the preview.
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            var entry = plan.GetProperty("entries")[0];
            Assert.Equal("accepted", entry.GetProperty("decision").GetString());
            Assert.Equal("eligible", entry.GetProperty("status").GetString());
            Assert.NotEmpty(entry.GetProperty("provenance").EnumerateArray());
            // A preview never acquires, submits or writes a receipt.
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Reads);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            // The confirmation submits the entry; the notification is delivered afterwards.
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, acquire.Calls); Assert.Equal(1, rpc.Adds);
            // The notification of the task is not a usable configuration, so it is reported and
            // never delivered.
            var delivery = Assert.Single(receipt.GetProperty("notifications").EnumerateArray());
            Assert.Equal("unsupported", delivery.GetProperty("status").GetString());
            Assert.Equal("notification-configuration-invalid", delivery.GetProperty("code").GetString());
        }

        [Fact]
        public async Task ANotificationRequirementAddedAfterThePreviewStopsTheSubmission()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start();
            var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("executionBlocker").ValueKind);
            // The task gains a notification requirement after the preview. The configuration of
            // the preview is no longer the configuration of the task, so nothing is submitted.
            File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("transmission: true", "transmission: true, notify: true"));
            var receipt = await Confirm(client, plan);
            Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("execution-sources-changed", receipt.GetProperty("entries")[0].GetProperty("reason").GetString());
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
        }

        [Fact]
        public async Task TheRssSimulationAndTheExecutionPreviewAgreeOnTheDecisionsOfANotificationTask()
        {
            using var f = new ApiFixture(); SeedNotification(f, false); await using var rpc = await Rpc.Start();
            using var factory = Factory(f, rpc, new(), new()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            using var simulation = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            simulation.EnsureSuccessStatusCode();
            var report = JsonDocument.Parse(await simulation.Content.ReadAsStringAsync()).RootElement;
            var decisions = report.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("decision").GetString()).ToArray();
            Assert.NotEmpty(decisions);
            Assert.Equal(decisions, plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("decision").GetString()).ToArray());
        }

        [Fact]
        public async Task ChangedSourceDuringAcquisitionPreventsSubmission()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); var acquire = new FakeAcquirer { Before = () => File.AppendAllText(f.YamlPath, "\n# source changed\n") };
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Confirm(client, await Plan(client)); Assert.Equal("execution-sources-changed", result.GetProperty("entries")[0].GetProperty("reason").GetString()); Assert.Equal(0, rpc.Adds);
        }
        [Fact]
        public async Task UncertainAddRequiresReadOnlyReconciliationWithoutReplay()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); rpc.FailAfterAdd = true;
            using var factory = Factory(f, rpc, new(), new()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client); var result = await Confirm(client, plan);
            Assert.Equal("reconciliation-required", result.GetProperty("entries")[0].GetProperty("status").GetString());
            using var response = await client.PostAsync("/api/execution/history/" + plan.GetProperty("id").GetString() + "/reconcile", null); response.EnsureSuccessStatusCode();
            var reconciled = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("already-present", reconciled.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds);
            Assert.DoesNotContain("PRIVATE", result.GetRawText());
        }
        [Fact]
        public async Task ConcurrentConfirmationCannotAcquireOrSubmitTwice()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start();
            using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
            var acquire = new FakeAcquirer { Before = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(15))); } };
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var first = client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            try
            {
                Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))));
                using var second = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
                Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            }
            finally { release.Set(); }
            using var completed = await first; completed.EnsureSuccessStatusCode(); Assert.Equal(1, acquire.Calls); Assert.Equal(1, rpc.Adds);
        }
        [Fact]
        public async Task SafeAcquisitionFailureAllowsFreshPlanRetryAndKnownDuplicatesAreNotChanged()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start();
            var acquire = new FakeAcquirer { Before = () => throw new ExecutionProblem("torrent-request-failed") };
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var failed = await Confirm(client, await Plan(client)); Assert.Equal("failed", failed.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(0, rpc.Adds);
            acquire.Before = null; rpc.Hashes.Add(TorrentMetainfo.Parse(TransmissionTests.Metainfo(acquire.Name)).Hash);
            var retry = await Confirm(client, await Plan(client)); Assert.Equal("already-present", retry.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Labels); Assert.Equal(2, acquire.Calls);
        }
        [Fact]
        public async Task MissingFilesystemAndChangedPlansCannotAuthorizeAcquisition()
        {
            using var f = new ApiFixture(); Seed(f, ", exists_series: /not-mounted"); await using var rpc = await Rpc.Start(); var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, new(), acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client); Assert.Equal("blocked", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            await Confirm(client, plan); Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true")); plan = await Plan(client); File.AppendAllText(f.YamlPath, "\n# changed after preview\n");
            var changed = await Confirm(client, plan); Assert.Equal("execution-sources-changed", changed.GetProperty("entries")[0].GetProperty("reason").GetString()); Assert.Equal(0, acquire.Calls);
        }
        [Fact]
        public async Task ConnectionTestIsReadOnlyEvenWhenExecutionIsDisabled()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, new(), acquire, false); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsync("/api/execution/connection-test", null); response.EnsureSuccessStatusCode();
            Assert.Contains("\"rpcVersion\":16", await response.Content.ReadAsStringAsync()); Assert.Equal(0, rpc.Adds); Assert.Equal(0, acquire.Calls);
        }

        [Fact]
        public async Task CanonicalEpisodeReceiptsCannotBeBypassedUsingAnAliasOrAnotherOwner()
        {
            using var f = new ApiFixture(); Seed(f); File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("identified_by: ep, upgrade: true", "identified_by: ep, upgrade: true, alternate_name: Alias"));
            await using var rpc = await Rpc.Start(); var feed = new Feed(); var acquire = new FakeAcquirer();
            using var factory = Factory(f, rpc, feed, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var coordinator = factory.Services.GetRequiredService<ITaskExecutionCoordinator>();
            var privatePlan = coordinator.Plan("owner-one", "fixture_task", null, default);
            Assert.Equal(404, (await Assert.ThrowsAsync<ExecutionProblem>(() => coordinator.Execute("owner-two", privatePlan.Id, default))).Status);
            await Confirm(client, await Plan(client)); feed.Title = "Alias S01E01 1080p";
            var alias = await Plan(client); Assert.Equal("filtered-out", alias.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CurrentPassSubmitsValidatedEpisodesDespiteAnotherContentRerun(bool firstBanned)
        {
            using var f = new ApiFixture(); Seed(f, ", content_filter: {strict: true, require: '*.mkv'}"); await using var rpc = await Rpc.Start();
            var feed = new Feed { SecondEpisode = true };
            var acquire = new FakeAcquirer { Payload = url => TorrentMetainfo.Parse(TransmissionTests.Metainfo(url.EndsWith("second", StringComparison.Ordinal) ? "Show.S01E02.mkv" : firstBanned ? "Show.S01E01.exe" : "Show.S01E01.mkv")) };
            using var factory = Factory(f, rpc, feed, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Confirm(client, await Plan(client));
            Assert.Equal(firstBanned ? "filtered-out" : "submitted", result.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("submitted", result.GetProperty("entries")[1].GetProperty("status").GetString()); Assert.Equal(firstBanned ? 1 : 2, rpc.Adds);
        }

        [Fact]
        public async Task ExplicitRpcRejectionCanRetryButNeverEchoesTheRemoteReason()
        {
            using var f = new ApiFixture(); Seed(f); await using var rpc = await Rpc.Start(); rpc.RejectNextAdd = true;
            using var factory = Factory(f, rpc, new(), new()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var failed = await Confirm(client, await Plan(client)); Assert.Equal("failed", failed.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.DoesNotContain("PRIVATE", failed.GetRawText());
            var retry = await Plan(client); Assert.Equal("eligible", retry.GetProperty("entries")[0].GetProperty("status").GetString());
            var result = await Confirm(client, retry); Assert.Equal("submitted", result.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(2, rpc.Adds);
        }

    }
}
