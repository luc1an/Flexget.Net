using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.Trackers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class PrivateTrackerTests
    {
        private const string Secret = "PRIVATE-TRACKER-SECRET";
        private static PrivateTrackerStore Store(ApiFixture fixture) => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_AUTH_DB"] = Path.Combine(fixture.DirectoryPath, "auth.sqlite") }).Build(),
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(fixture.DirectoryPath, "tracker-keys"))));
        private static PrivateTrackerInput Input(string host = "tracker.invalid", string? id = null, string? key = Secret, bool enabled = true, string parameter = "passkey") => new(id, host, enabled, parameter, key);

        private sealed class TrackerServer : IDisposable
        {
            private readonly IHost host;
            private readonly TestServer server;
            public List<(string Host, string Query)> Requests { get; } = [];
            public TrackerServer(Func<HttpContext, Task>? respond = null)
            {
                host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().Configure(app => app.Run(async context =>
                {
                    Assert.False(context.Request.Headers.ContainsKey("Referer"));
                    Requests.Add((context.Request.Host.Host, context.Request.QueryString.Value ?? ""));
                    if (respond is not null) await respond(context);
                    else await context.Response.Body.WriteAsync(TransmissionTests.Metainfo());
                }))).Start();
                server = host.GetTestServer();
            }
            public ConfiguredRssFetcher Fetcher(bool publicAddress = true) => new((_, _) => Task.FromResult(new[] { IPAddress.Parse(publicAddress ? "8.8.8.8" : "127.0.0.1") }), () => server.CreateHandler());
            public void Dispose() => host.Dispose();
        }

        [Theory]
        [InlineData("https://tracker.invalid/download")]
        [InlineData("https://tracker.invalid/download?id=2233")]
        [InlineData("https://tracker.invalid/download?id=2233&passkey=PRIVATE-TRACKER-SECRET")]
        public void PreservesQueryAndAddsExactlyOneKey(string original)
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input());
            using var server = new TrackerServer(); var acquirer = new TorrentAcquirer(server.Fetcher(), store);
            acquirer.AcquireManual(original, default);
            var query = QueryHelpers.ParseQuery(Assert.Single(server.Requests).Query);
            Assert.Equal(Secret, query["passkey"].ToString()); Assert.Single(query["passkey"]);
            if (original.Contains("id=")) Assert.Equal("2233", query["id"].ToString());
            Assert.DoesNotContain(Secret, original.Replace("&passkey=" + Secret, ""));
        }

        [Fact]
        public void EncodesNamesValuesAndKeepsOriginalSeparate()
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input(key: "x +&?é", parameter: "auth key&"));
            var original = new Uri("https://tracker.invalid/download?id=2233"); var authorization = store.AuthorizationFor(original)!;
            var authenticated = authorization.Apply(original);
            Assert.Equal("?id=2233", authorization.Original.Query);
            Assert.Contains("auth%20key%26=x%20%2B%26%3F%C3%A9", authenticated.AbsoluteUri);
            Assert.DoesNotContain("x +&?é", authorization.ToString());
        }

        [Theory]
        [InlineData("?passkey=wrong")]
        [InlineData("?passkey=PRIVATE-TRACKER-SECRET&passkey=PRIVATE-TRACKER-SECRET")]
        [InlineData("?PASSKEY=wrong")]
        public void ConflictingOrRepeatedKeysFailBeforeHttp(string query)
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input()); using var server = new TrackerServer();
            var error = Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(server.Fetcher(), store).AcquireManual("https://tracker.invalid/download" + query, default));
            Assert.Equal("tracker-passkey-conflict", error.Message); Assert.DoesNotContain(Secret, error.ToString()); Assert.Empty(server.Requests);
        }

        [Theory]
        [InlineData("tracker.invalid", Secret)]
        [InlineData("second.invalid", "SECOND-SECRET")]
        [InlineData("sub.tracker.invalid", null)]
        [InlineData("unrelated.invalid", null)]
        public void MultipleConfigurationsMatchExactHostsOnly(string hostname, string? expected)
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input()); store.Save(Input("second.invalid", key: "SECOND-SECRET"));
            using var server = new TrackerServer(); new TorrentAcquirer(server.Fetcher(), store).AcquireManual("https://" + hostname + "/download", default);
            var query = QueryHelpers.ParseQuery(Assert.Single(server.Requests).Query);
            Assert.Equal(expected, query.TryGetValue("passkey", out var value) ? value.ToString() : null);
        }

        [Fact]
        public void CredentialedRedirectCannotReachAnotherHostEvenWhenLocationCopiesSecret()
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input());
            using var server = new TrackerServer(context => { context.Response.StatusCode = 302; context.Response.Headers.Location = "https://elsewhere.invalid/?passkey=" + Secret; return Task.CompletedTask; });
            var error = Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(server.Fetcher(), store).AcquireManual("https://tracker.invalid/download", default));
            Assert.Equal("tracker-cross-host-redirect-denied", error.Message); Assert.Single(server.Requests); Assert.DoesNotContain(Secret, error.ToString());
        }

        [Fact]
        public void SameHostRedirectReappliesCredentialButDowngradeRemainsForbidden()
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input());
            int calls = 0;
            using var server = new TrackerServer(async context =>
            {
                if (++calls == 1) { context.Response.StatusCode = 302; context.Response.Headers.Location = "/final?id=7"; }
                else await context.Response.Body.WriteAsync(TransmissionTests.Metainfo());
            });
            new TorrentAcquirer(server.Fetcher(), store).AcquireManual("https://tracker.invalid/download", default);
            Assert.Equal(2, server.Requests.Count); Assert.All(server.Requests, r => Assert.Contains("passkey=" + Secret, r.Query));
            using var downgrade = new TrackerServer(context => { context.Response.StatusCode = 302; context.Response.Headers.Location = "http://tracker.invalid/final"; return Task.CompletedTask; });
            Assert.Equal("torrent-redirect-not-supported", Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(downgrade.Fetcher(), store).AcquireManual("https://tracker.invalid/download", default)).Message);
            Assert.Single(downgrade.Requests);
        }

        [Fact]
        public void RssAcquisitionAndMagnetsStayUnchangedAndSsrfStillFailsClosed()
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input()); using var server = new TrackerServer();
            var acquirer = new TorrentAcquirer(server.Fetcher(), store);
            acquirer.Acquire("https://tracker.invalid/download", default); Assert.Equal("", Assert.Single(server.Requests).Query);
            const string magnet = "magnet:?xt=urn:btih:0123456789012345678901234567890123456789&dn=Show.S01E01";
            Assert.Equal(magnet, acquirer.AcquireManual(magnet, default).Magnet); Assert.Single(server.Requests);
            Assert.Equal("torrent-address-not-allowed", Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(server.Fetcher(false), store).AcquireManual("https://tracker.invalid/download", default)).Message);
            Assert.Single(server.Requests);
        }

        [Fact]
        public void EncryptedPersistenceReplacementRemovalAndDisableNeverReturnKeys()
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); var saved = store.Save(Input());
            Assert.True(saved.HasPasskey); Assert.DoesNotContain(Secret, JsonSerializer.Serialize(store.List()));
            Assert.DoesNotContain(Secret, Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(fixture.DirectoryPath, "private-trackers.sqlite"))));
            var restarted = Store(fixture); Assert.Contains(Secret, restarted.AuthorizationFor(new("https://tracker.invalid/download"))!.Apply(new("https://tracker.invalid/download")).Query);
            restarted.Save(Input(id: saved.Id, key: "REPLACED-KEY")); Assert.DoesNotContain(Secret, restarted.AuthorizationFor(new("https://tracker.invalid/download"))!.Apply(new("https://tracker.invalid/download")).Query);
            restarted.Save(Input(id: saved.Id, key: null, enabled: false)); Assert.Null(restarted.AuthorizationFor(new("https://tracker.invalid/download")));
            var removed = restarted.Save(new(saved.Id, "tracker.invalid", true, RemovePasskey: true)); Assert.False(removed.HasPasskey); Assert.Null(restarted.AuthorizationFor(new("https://tracker.invalid/download")));
            restarted.Delete(saved.Id); Assert.Empty(Store(fixture).List());
        }

        [Fact]
        public void UpstreamFailuresCannotEchoBodyOrAuthenticatedUrl()
        {
            using var fixture = new ApiFixture(); var store = Store(fixture); store.Save(Input());
            using var server = new TrackerServer(async context => { context.Response.StatusCode = 500; await context.Response.WriteAsync(Secret); });
            var error = Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(server.Fetcher(), store).AcquireManual("https://tracker.invalid/download", default));
            Assert.Equal("torrent-request-failed", error.Message); Assert.DoesNotContain(Secret, error.ToString());
        }

        [Theory]
        [InlineData("https://tracker.invalid")]
        [InlineData("*.tracker.invalid")]
        [InlineData("tracker.invalid:443")]
        [InlineData("127.0.0.1")]
        public void SettingsRejectUrlsWildcardsPortsAndIpLiterals(string hostname)
        {
            using var fixture = new ApiFixture();
            Assert.Equal("tracker-host-invalid", Assert.Throws<ExecutionProblem>(() => Store(fixture).Save(Input(hostname))).Message);
        }

        [Fact]
        public void LostProtectionKeysFailSafelyAndAllowSecretReplacement()
        {
            using var fixture = new ApiFixture(); var original = Store(fixture); var saved = original.Save(Input());
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_AUTH_DB"] = Path.Combine(fixture.DirectoryPath, "auth.sqlite") }).Build();
            var changed = new PrivateTrackerStore(config, new EphemeralDataProtectionProvider());
            var error = Assert.Throws<ExecutionProblem>(() => changed.AuthorizationFor(new("https://tracker.invalid/download")));
            Assert.Equal("tracker-secret-unavailable", error.Message); Assert.DoesNotContain(Secret, error.ToString());
            changed.Save(Input(id: saved.Id, key: "NEW-KEY"));
            Assert.Contains("NEW-KEY", changed.AuthorizationFor(new("https://tracker.invalid/download"))!.Apply(new("https://tracker.invalid/download")).Query);
        }

        [Fact]
        public void RuntimeDisablesUrlBearingHttpDiagnosticPropagation()
        {
            Assert.True(AppContext.TryGetSwitch("System.Net.Http.EnableActivityPropagation", out bool enabled));
            Assert.False(enabled);
        }

        [Fact]
        public async Task SettingsAuthorizationAndManualInspectionConfirmationRemainSeparate()
        {
            using var fixture = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var tracker = new TrackerServer();
            using var factory = fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true"); builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc"); builder.UseSetting("FLEXGET_TRANSMISSION_SERIES_DIR", "/downloads/series");
                builder.ConfigureServices(services => { services.RemoveAll<ConfiguredRssFetcher>(); services.AddSingleton(tracker.Fetcher()); services.RemoveAll<ITransmissionClient>(); services.AddSingleton(rpc.Client); });
            });
            using var anonymous = factory.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/execution/trackers")).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/execution/trackers/save", Input())).StatusCode);
            await RssSimulationTests.Token(client);
            using var save = await client.PostAsJsonAsync("/api/execution/trackers/save", Input()); save.EnsureSuccessStatusCode();
            Assert.DoesNotContain(Secret, await save.Content.ReadAsStringAsync()); Assert.Equal("no-store", save.Headers.CacheControl?.ToString());
            using var inspect = await client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://tracker.invalid/download?id=2233" }); inspect.EnsureSuccessStatusCode();
            var plan = await inspect.Content.ReadAsStringAsync(); Assert.DoesNotContain(Secret, plan); string id = JsonDocument.Parse(plan).RootElement.GetProperty("id").GetString()!;
            Assert.Single(tracker.Requests); Assert.Equal(0, rpc.Adds);
            using var confirm = await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = id, confirm = true }); confirm.EnsureSuccessStatusCode();
            Assert.DoesNotContain(Secret, await confirm.Content.ReadAsStringAsync()); Assert.Equal(1, rpc.Adds); Assert.Single(tracker.Requests);
            using var again = await client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = id, confirm = true }); again.EnsureSuccessStatusCode(); Assert.Equal(1, rpc.Adds);
            Assert.DoesNotContain(Secret, await client.GetStringAsync("/api/execution/history"));
            Assert.DoesNotContain(Secret, await client.GetStringAsync("/api/management/logs"));
            var row = JsonDocument.Parse(await save.Content.ReadAsStringAsync()).RootElement;
            using var deleted = await client.PostAsync("/api/execution/trackers/" + row.GetProperty("id").GetString() + "/delete", null); deleted.EnsureSuccessStatusCode();
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/trackers"));
        }
    }
}

