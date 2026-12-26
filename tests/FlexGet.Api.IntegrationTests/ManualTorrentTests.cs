using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed partial class ManualTorrentTests
    {
        private sealed class Clock : TimeProvider
        {
            public DateTimeOffset Now = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }
        private sealed class Acquire : ITorrentAcquirer
        {
            public int Calls; public Action? Before; public string? LastUrl; public string Name = "Wardens.S02E04.1080p.WEB-DL.mkv";
            ITorrentPayload ITorrentAcquirer.Acquire(string url, CancellationToken cancellation)
            {
                Calls++; LastUrl = url; Before?.Invoke(); cancellation.ThrowIfCancellationRequested();
                return url.StartsWith("magnet:", StringComparison.Ordinal) ? TorrentMetainfo.Magnet(url) : TorrentMetainfo.Parse(TransmissionTests.Metainfo(Name));
            }
        }
        private static WebApplicationFactory<Program> Factory(ApiFixture f, ControlledExecutionTests.Rpc rpc, ITorrentAcquirer acquire, bool enabled = true, TimeProvider? time = null) => f.CreateFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", enabled ? "true" : "false");
            b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            b.UseSetting("FLEXGET_TRANSMISSION_SERIES_DIR", "/volume1/video/Series");
            b.UseSetting("FLEXGET_TRANSMISSION_MOVIES_DIR", "/volume1/video/Movies");
            b.UseSetting("FLEXGET_TRANSMISSION_OTHER_DIR", "/volume1/video/Other");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton(acquire); s.RemoveAll<ITransmissionClient>(); s.AddSingleton(rpc.Client);
                if (time is not null) { s.RemoveAll<TimeProvider>(); s.AddSingleton(time); }
            });
        });
        private static async Task<JsonElement> Inspect(HttpClient client, string url = "https://fixture.invalid/wrong.movie.1999.torrent?passkey=PRIVATE")
        {
            using var response = await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url });
            string text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text); return JsonDocument.Parse(text).RootElement.Clone();
        }
        private static async Task<JsonElement> Select(HttpClient client, JsonElement plan, string kind)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/manual/selection", new { planId = plan.GetProperty("id").GetString(), kind });
            string text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text); return JsonDocument.Parse(text).RootElement.Clone();
        }
        private static async Task<JsonElement> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            string text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text); return JsonDocument.Parse(text).RootElement.Clone();
        }
        [Fact]
        public async Task AManualAddRecordsAnIntentWithoutAnyReleaseIdentity()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(f, rpc, new Acquire()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);

            var receipt = await Confirm(client, await Inspect(client));

            var ledger = (ExecutionHistoryStore)factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var owner = (await Owner(factory));
            var intent = Assert.Single(ledger.SubmissionIntents(owner));
            Assert.Equal((receipt.GetProperty("id").GetString(), "manual", "handed-off", "added"),
                (intent.ExecutionId, intent.Kind, intent.State, intent.Provenance));
            // The classifier recognizes this file name, but nothing verified it.
            Assert.Equal((null, null, null, null, null, null),
                (intent.ConfiguredSeries, intent.CanonicalSeries, intent.Episode, intent.Quality, intent.ProperCount, intent.TitleDigest));
            Assert.NotNull(intent.Hash);
        }

        private static async Task<string> Owner(WebApplicationFactory<Program> factory)
        {
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.AspNetCore.Identity.IdentityUser>>();
            return (await users.FindByNameAsync("fixture-admin"))!.Id;
        }
        private const string SimulationTorrentUrl = "https://fixture.invalid/torrent?passkey=PRIVATE_SIMULATION";
        private static string SimulationFeed(string title = "Show S01E01 1080p", string url = SimulationTorrentUrl) =>
            $"<rss version='2.0'><channel><title>Fixture</title><item><title>{title}</title><link>{url}</link></item></channel></rss>";
        [Theory]
        [InlineData("accepted")]
        [InlineData("rejected")]
        [InlineData("skipped")]
        [InlineData("provisional")]
        public async Task EverySimulationDecisionCanBeExplicitlyInspectedAndManuallyConfirmed(string state)
        {
            using var f = new ApiFixture();
            RssSimulationTests.Seed(f, state == "rejected" ? "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p',0,1);" : null);
            if (state == "provisional") File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss:", "unsupported_plugin: true, rss:"));
            await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire { Name = "Show.S01E01.1080p.mkv" };
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var simulationResponse = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = SimulationFeed(state == "skipped" ? "Other S01E01 1080p" : "Show S01E01 1080p"), showTitles = true });
            Assert.Equal(HttpStatusCode.OK, simulationResponse.StatusCode); var simulation = await simulationResponse.Content.ReadFromJsonAsync<JsonElement>();
            var entry = simulation.GetProperty("entries")[0];
            Assert.Equal(state is "skipped" or "provisional" ? "undecided" : state, entry.GetProperty("decision").GetString());
            Assert.True(entry.GetProperty("downloadAvailable").GetBoolean()); Assert.DoesNotContain("PRIVATE_SIMULATION", simulation.GetRawText()); Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
            using var inspectResponse = await client.PostAsJsonAsync("/api/execution/manual/inspect-simulation", new { simulationId = simulation.GetProperty("simulationId").GetString(), entryId = "E1" });
            Assert.Equal(HttpStatusCode.OK, inspectResponse.StatusCode); var plan = await inspectResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(SimulationTorrentUrl, acquire.LastUrl); Assert.Equal(1, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds); Assert.DoesNotContain("PRIVATE_SIMULATION", plan.GetRawText());
            var receipt = await Confirm(client, plan); Assert.Equal("manual", receipt.GetProperty("origin").GetString()); Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds);
            await Confirm(client, plan); Assert.Equal(1, rpc.Adds);
        }
        [Fact]
        public async Task SimulationDownloadReferencesRequireOwnershipAndRejectClientUrlSubstitution()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var simulations = factory.Services.GetRequiredService<RssSimulations>();
            var other = simulations.Run("other-owner", new("fixture_task", SimulationFeed(), ShowTitles: true), default);
            var path = "/api/execution/manual/inspect-simulation";
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, new { simulationId = other.SimulationId, entryId = "E1" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { simulationId = other.SimulationId, entryId = "E1", url = SimulationTorrentUrl })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { simulationId = "invalid", entryId = "E1" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, new { simulationId = "sim-" + new string('a', 32), entryId = "E100" })).StatusCode);
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { simulationId = other.SimulationId, entryId = "E1" })).StatusCode);
            Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
        }
        [Fact]
        public async Task EvictedSimulationEntriesCannotBeDownloaded()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            string? firstId = null;
            for (int i = 0; i <= 10; i++)
            {
                using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = SimulationFeed(url: "https://fixture.invalid/torrent" + i) });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode); var report = await response.Content.ReadFromJsonAsync<JsonElement>(); firstId ??= report.GetProperty("simulationId").GetString();
            }
            using var expired = await client.PostAsJsonAsync("/api/execution/manual/inspect-simulation", new { simulationId = firstId, entryId = "E1" });
            Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode); Assert.Contains("simulation-entry-unavailable", await expired.Content.ReadAsStringAsync()); Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Adds);
        }
        private static ByteArrayContent FileContent(byte[] bytes, string contentType = "application/x-bittorrent")
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new(contentType);
            return content;
        }
        private sealed class StreamingContent(byte[] bytes) : HttpContent
        {
            protected override bool TryComputeLength(out long length) { length = 0; return false; }
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        }
        [Theory]
        [InlineData("Wardens.S02E04.1080p.mkv", "SeriesEpisode", "/volume1/video/Series/Wardens/S2")]
        [InlineData("The.Matrix.1999.2160p.mkv", "Movie", "/volume1/video/Movies")]
        public async Task UploadedMetainfoUsesTheSameReviewConfirmationAndDuplicateProtection(string name, string kind, string destination)
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire { Name = name };
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath)); var bytes = TransmissionTests.Metainfo(name);
            using var response = await client.PostAsync("/api/execution/manual/inspect-file", FileContent(bytes));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); var plan = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(kind, plan.GetProperty("classification").GetProperty("kind").GetString()); Assert.Equal(destination, plan.GetProperty("destination").GetString());
            Assert.Equal("metainfo", plan.GetProperty("payloadKind").GetString()); Assert.Equal(0, acquire.Calls); Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            var receipt = await Confirm(client, plan); Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Contains(TorrentMetainfo.Parse(bytes).Hash, rpc.Hashes); Assert.Equal(new[] { destination }, rpc.Directories); Assert.Equal(0, acquire.Calls);
            await Confirm(client, plan); Assert.Equal(1, rpc.Adds);
            var duplicate = await Confirm(client, await Inspect(client));
            Assert.Equal("native-receipt-present", duplicate.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds);
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }
        [Theory]
        [InlineData(0, 400, "manual-file-empty")]
        [InlineData(1048576, 422, "torrent-metainfo-invalid")]
        [InlineData(1048577, 413, "manual-file-size-limit")]
        public async Task UploadRejectsEmptyInvalidAndOversizedBytes(int size, int status, string code)
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsync("/api/execution/manual/inspect-file", FileContent(new byte[size]));
            Assert.Equal(status, (int)response.StatusCode); Assert.Contains(code, await response.Content.ReadAsStringAsync());
            Assert.Equal(0, rpc.Adds); Assert.Equal(0, acquire.Calls);
        }
        [Fact]
        public async Task UploadBoundsStreamsWithoutContentLengthAndRejectsWrongContentType()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(f, rpc, new Acquire()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var stream = new StreamingContent(new byte[1048577]); stream.Headers.ContentType = new("application/x-bittorrent");
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/api/execution/manual/inspect-file", stream)).StatusCode);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync("/api/execution/manual/inspect-file", FileContent(TransmissionTests.Metainfo(), "text/plain"))).StatusCode);
            Assert.Equal(0, rpc.Adds);
        }
        [Fact]
        public async Task UploadRequiresAuthenticationCsrfAndExplicitEnabledConfirmation()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(f, rpc, new Acquire(), enabled: false); using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/execution/manual/inspect-file", FileContent(TransmissionTests.Metainfo()))).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/execution/manual/inspect-file", FileContent(TransmissionTests.Metainfo()))).StatusCode);
            await RssSimulationTests.Token(client);
            using var response = await client.PostAsync("/api/execution/manual/inspect-file", FileContent(TransmissionTests.Metainfo(), "application/octet-stream"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); var plan = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(plan.GetProperty("enabled").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true })).StatusCode);
            Assert.Equal(0, rpc.Reads); Assert.Equal(0, rpc.Adds);
        }
        [Theory]
        [InlineData("Wardens.S02E04.1080p.WEB-DL.mkv", "SeriesEpisode", "/volume1/video/Series/Wardens/S2")]
        [InlineData("Northern.Harbor.S01E01.1080p.WEB-DL.mkv", "SeriesEpisode", "/volume1/video/Series/Northern Harbor/S1")]
        [InlineData("The.Lamplighter.S02.1080p.WEB-DL.mkv", "SeriesSeasonPack", "/volume1/video/Series/The Lamplighter/S2")]
        [InlineData("The.Matrix.1999.2160p.BluRay.mkv", "Movie", "/volume1/video/Movies")]
        public async Task MetadataDeterminesDestinationAndConfirmationUsesRpc16(string name, string kind, string directory)
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire { Name = name };
            var legacy = SHA256.HashData(File.ReadAllBytes(f.DatabasePath)); var yaml = File.ReadAllBytes(f.YamlPath);
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Inspect(client); Assert.Equal(kind, plan.GetProperty("classification").GetProperty("kind").GetString()); Assert.Equal(directory, plan.GetProperty("destination").GetString());
            Assert.Equal(1, acquire.Calls); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Reads); Assert.DoesNotContain("PRIVATE", plan.GetRawText());
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            var result = await Confirm(client, plan); Assert.Equal("manual", result.GetProperty("origin").GetString()); Assert.Equal("submitted", result.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(kind, result.GetProperty("entries")[0].GetProperty("manual").GetProperty("selectedKind").GetString()); Assert.Equal(new[] { directory }, rpc.Directories);
            Assert.Equal(1, acquire.Calls); Assert.Equal(1, rpc.Adds); Assert.DoesNotContain("PRIVATE", result.GetRawText());
            await Confirm(client, plan); Assert.Equal(1, rpc.Adds); Assert.Equal(legacy, SHA256.HashData(File.ReadAllBytes(f.DatabasePath))); Assert.Equal(yaml, File.ReadAllBytes(f.YamlPath));
        }
        [Fact]
        public async Task UnknownRequiresSelectionAndCorrectionsReplaceTheServerPlan()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire { Name = "unidentified.data" };
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var unknown = await Inspect(client); Assert.True(unknown.GetProperty("requiresCategoryChoice").GetBoolean()); Assert.Equal(JsonValueKind.Null, unknown.GetProperty("destination").ValueKind);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = unknown.GetProperty("id").GetString(), confirm = true })).StatusCode);
            var corrected = await Select(client, unknown, "Movie"); Assert.Equal("/volume1/video/Movies", corrected.GetProperty("destination").GetString()); Assert.NotEqual(unknown.GetProperty("id").GetString(), corrected.GetProperty("id").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = unknown.GetProperty("id").GetString(), confirm = true })).StatusCode);
            var record = await Confirm(client, corrected); var metadata = record.GetProperty("entries")[0].GetProperty("manual");
            Assert.Equal("Unknown", metadata.GetProperty("detectedKind").GetString()); Assert.Equal("Movie", metadata.GetProperty("selectedKind").GetString()); Assert.True(metadata.GetProperty("userSelected").GetBoolean());
            var known = await Inspect(client); var other = await Select(client, known, "Unknown"); Assert.Equal("/volume1/video/Other", other.GetProperty("destination").GetString());
        }
        [Fact]
        public async Task IncorrectAutomaticClassificationCanBeOverriddenWithoutChangingADuplicate()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            await Confirm(client, await Inspect(client));
            var corrected = await Select(client, await Inspect(client), "Movie"); var result = await Confirm(client, corrected);
            Assert.Equal("native-receipt-present", result.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds); Assert.Equal(0, rpc.Labels); Assert.Single(rpc.Directories);
        }
        [Fact]
        public async Task MagnetsWithAndWithoutNamesAreExplicitlyClassifiedAndConfirmed()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(f, rpc, new Acquire()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            string magnet = "magnet:?xt=urn:btih:" + new string('a', 40);
            var named = await Inspect(client, magnet + "&dn=The.Matrix.1999.2160p.BluRay&tr=https%3A%2F%2Ffixture.invalid%2FPRIVATE");
            Assert.Equal("low", named.GetProperty("classification").GetProperty("confidence").GetString()); Assert.DoesNotContain("PRIVATE", named.GetRawText()); Assert.Equal(0, rpc.Adds);
            var result = await Confirm(client, named); Assert.Equal("submitted", result.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Contains(new string('a', 40), rpc.Hashes);
            var unnamed = await Inspect(client, magnet); Assert.True(unnamed.GetProperty("requiresCategoryChoice").GetBoolean());
        }
        [Fact]
        public async Task DisabledExecutionStillAllowsInspectionButRequiresCsrfAndClosedInputs()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire();
            using var factory = Factory(f, rpc, acquire, false); using var anonymous = factory.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/execution/manual/destinations")).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://fixture.invalid/torrent" })).StatusCode); await RssSimulationTests.Token(client);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://fixture.invalid/torrent", path = "/arbitrary" })).StatusCode);
            var plan = await Inspect(client); Assert.False(plan.GetProperty("enabled").GetBoolean());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = false })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true })).StatusCode); Assert.Equal(0, rpc.Adds); Assert.Equal(0, rpc.Reads);
        }
        [Fact]
        public async Task ConfigurationChangesAndExpiredPlansCannotRedirectASubmission()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var clock = new Clock();
            using var factory = Factory(f, rpc, new Acquire(), time: clock); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Inspect(client); clock.Now = clock.Now.AddMinutes(11);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true })).StatusCode);
            plan = await Inspect(client); factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_TRANSMISSION_SERIES_DIR"] = "/changed";
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true })).StatusCode); Assert.Equal(0, rpc.Adds);
        }
        [Fact]
        public async Task InspectionAndTaskPlanningShareConcurrencyAndPlansAreOwnerBound()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
            var acquire = new Acquire { Before = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(15))); } };
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var first = client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://fixture.invalid/PRIVATE" });
            try
            {
                Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))));
                Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" })).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://fixture.invalid/PRIVATE" })).StatusCode);
            }
            finally { release.Set(); }
            using var response = await first; response.EnsureSuccessStatusCode(); Assert.Equal(1, acquire.Calls);
            acquire.Before = null; var service = factory.Services.GetRequiredService<ManualTorrentCoordinator>(); var plan = service.Inspect("owner-one", "https://fixture.invalid/PRIVATE", default);
            Assert.Equal(404, (await Assert.ThrowsAsync<ExecutionProblem>(() => service.Confirm("owner-two", plan.Id, default))).Status); Assert.Equal(0, rpc.Adds);
        }
        [Fact]
        public async Task PrivateAcquisitionTargetsAreRejectedBeforeOpeningTransport()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Loopback }), () => throw new InvalidOperationException("Transport must not open"));
            using var factory = Factory(f, rpc, new TorrentAcquirer(transport)); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "http://127.0.0.1/PRIVATE" }); Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            string body = await response.Content.ReadAsStringAsync(); Assert.Contains("torrent-address-not-allowed", body); Assert.DoesNotContain("PRIVATE", body); Assert.DoesNotContain("127.0.0.1", body);
        }
        [Fact]
        public async Task ReceiptsSurviveRestartAndUncertainManualAddsUseExistingReadOnlyReconciliation()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); rpc.FailAfterAdd = true; string id;
            using (var factory = Factory(f, rpc, new Acquire()))
            using (var client = await SeriesEndpointTests.Login(factory))
            {
                await RssSimulationTests.Token(client); var plan = await Inspect(client); id = plan.GetProperty("id").GetString()!;
                var result = await Confirm(client, plan); Assert.Equal("reconciliation-required", result.GetProperty("entries")[0].GetProperty("status").GetString());
            }
            using var restarted = Factory(f, rpc, new Acquire()); using var signedIn = await SeriesEndpointTests.Login(restarted); await RssSimulationTests.Token(signedIn);
            using var response = await signedIn.PostAsync("/api/execution/history/" + id + "/reconcile", null); response.EnsureSuccessStatusCode();
            var record = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement; Assert.Equal("already-present", record.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal("SeriesEpisode", record.GetProperty("entries")[0].GetProperty("manual").GetProperty("selectedKind").GetString());
            var duplicate = await Confirm(signedIn, await Inspect(signedIn)); Assert.Equal("native-receipt-present", duplicate.GetProperty("entries")[0].GetProperty("status").GetString()); Assert.Equal(1, rpc.Adds);
        }
        [Theory]
        [InlineData("relative/Series")]
        [InlineData("/series/../private")]
        [InlineData("/series/./private")]
        [InlineData("/series/{{title}}")]
        [InlineData("//server/share")]
        public void InvalidDeploymentPathsAreRejected(string path)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_TRANSMISSION_SERIES_DIR"] = path }).Build();
            Assert.Equal("manual-destination-invalid", Assert.Throws<ExecutionProblem>(() => ManualDestinations.Read(config)).Message);
        }
        [Fact]
        public async Task MissingDestinationsAndInjectedSelectionPathsCannotAuthorizeSubmission()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); var acquire = new Acquire();
            using var factory = Factory(f, rpc, acquire); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_TRANSMISSION_SERIES_DIR"] = "";
            var plan = await Inspect(client); Assert.Equal(JsonValueKind.Null, plan.GetProperty("destination").ValueKind);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/manual/selection", new { planId = plan.GetProperty("id").GetString(), kind = "Movie", path = "/arbitrary" })).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true })).StatusCode);
            Assert.Equal(0, rpc.Adds); Assert.Equal(1, acquire.Calls);
        }

        [Fact]
        public async Task ReconciliationCannotSilentlySwitchRpcPathsOnTheSameHost()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); rpc.FailAfterAdd = true;
            using var factory = Factory(f, rpc, new Acquire()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Inspect(client); await Confirm(client, plan); int reads = rpc.Reads;
            factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_TRANSMISSION_RPC_URL"] = "http://127.0.0.1:9091/other/rpc";
            using var response = await client.PostAsync("/api/execution/history/" + plan.GetProperty("id").GetString() + "/reconcile", null);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode); Assert.Contains("transmission-target-changed", await response.Content.ReadAsStringAsync()); Assert.Equal(reads, rpc.Reads); Assert.Equal(1, rpc.Adds);
        }

    }
}
