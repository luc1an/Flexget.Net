using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Simulation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ConfiguredRssTests
    {
        private const string Xml = "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 720p</title><link>https://fixture.invalid/PRIVATE_ENTRY_URL</link></item></channel></rss>";
        private sealed class Feed : IConfiguredRssFetcher
        {
            public int Calls;
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation)
            {
                Calls++; Assert.Equal("https://fixture.invalid/feed?PRIVATE_TOKEN", uri.AbsoluteUri);
                Assert.Equal("fixture-user", username); Assert.Equal("PRIVATE_PASSWORD", password);
                return Encoding.UTF8.GetBytes(Xml);
            }
        }
        private static object Input(string xml = "", string task = "fixture_task") => new { task, rssXml = xml, fetchConfiguredRss = true, showTitles = true, simulationTime = "2026-10-27T12:00:00Z" };
        private static void Seed(ApiFixture f)
        {
            RssSimulationTests.Seed(f);
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: {url: 'https://fixture.invalid/feed?PRIVATE_TOKEN', username: fixture-user, password: PRIVATE_PASSWORD}"));
        }

        [Fact]
        public async Task ExplicitConfiguredFeedUsesExpandedServerConfigurationAndReadOnlySimulation()
        {
            using var f = new ApiFixture(); Seed(f); var feed = new Feed();
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath)); var yaml = File.ReadAllBytes(f.YamlPath);
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.ConfigureServices(s => { s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(feed); }));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsJsonAsync("/api/simulation/run", Input()); response.EnsureSuccessStatusCode();
            string text = await response.Content.ReadAsStringAsync(); using var json = JsonDocument.Parse(text);
            Assert.Equal(1, feed.Calls); Assert.Equal("configured", json.RootElement.GetProperty("inputSource").GetString());
            Assert.Equal("Show S01E01 720p", json.RootElement.GetProperty("entries")[0].GetProperty("title").GetString());
            Assert.Equal("accepted", json.RootElement.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.False(json.RootElement.GetProperty("effectsEnabled").GetBoolean()); Assert.DoesNotContain("PRIVATE", text);
            Assert.Contains("rss:explicit-configured-feed-fetch", text); Assert.DoesNotContain("rss:captured-bytes-only", text);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath))); Assert.Equal(yaml, File.ReadAllBytes(f.YamlPath));
            using var captured = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Xml, showTitles = true, simulationTime = "2026-10-27T12:00:00Z" });
            captured.EnsureSuccessStatusCode(); using var c = JsonDocument.Parse(await captured.Content.ReadAsStringAsync());
            Assert.Equal(1, feed.Calls); Assert.NotEqual(json.RootElement.GetProperty("simulationId").GetString(), c.RootElement.GetProperty("simulationId").GetString());
        }

        [Fact]
        public async Task AuthorizationCsrfTaskAndInputValidationPrecedeAnyFetch()
        {
            using var f = new ApiFixture(); Seed(f); var feed = new Feed();
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.ConfigureServices(s => { s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(feed); }));
            using var anonymous = factory.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/simulation/run", Input())).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/simulation/run", Input())).StatusCode);
            await RssSimulationTests.Token(client);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/simulation/run", Input(Xml))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/simulation/run", Input(task: "missing"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/simulation/run", Input(task: "_hidden_task"))).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true, url = "https://private.invalid/PRIVATE" })).StatusCode);
            File.WriteAllText(f.YamlPath, "tasks: {fixture_task: {seen: false, retry_failed: false}}");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/simulation/run", Input())).StatusCode);
            Assert.Equal(0, feed.Calls);
        }

        [Fact]
        public async Task ProductionTransportBlocksConfiguredLoopbackWithoutLeakingSecrets()
        {
            using var f = new ApiFixture(); Seed(f);
            File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("https://fixture.invalid/feed?PRIVATE_TOKEN", "http://127.0.0.1/PRIVATE_TOKEN"));
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsJsonAsync("/api/simulation/run", Input());
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(); Assert.Contains("configured-rss-address-not-allowed", body); Assert.DoesNotContain("PRIVATE", body);
            var logs = await client.GetStringAsync("/api/management/logs?component=Simulation"); Assert.DoesNotContain("PRIVATE", logs); Assert.DoesNotContain("127.0.0.1", logs);
        }

        [Fact]
        public async Task CancellationInterruptsDnsBeforeOpeningTransport()
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            var f = new ConfiguredRssFetcher(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return []; }, () => throw new InvalidOperationException("Transport must not run"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => f.Fetch(new("https://fixture.invalid/PRIVATE"), null, null, cancellation.Token)));
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("10.0.0.1")]
        [InlineData("100.64.0.1")]
        [InlineData("169.254.169.254")]
        [InlineData("172.16.0.1")]
        [InlineData("192.168.1.20")]
        [InlineData("192.0.2.1")]
        [InlineData("198.18.0.1")]
        [InlineData("198.51.100.1")]
        [InlineData("203.0.113.1")]
        [InlineData("224.0.0.1")]
        [InlineData("::1")]
        [InlineData("::ffff:127.0.0.1")]
        [InlineData("fc00::1")]
        [InlineData("fe80::1")]
        [InlineData("2001:db8::1")]
        [InlineData("2002:7f00:1::1")]
        public void PrivateReservedAndMixedDnsAnswersNeverReachTransport(string address)
        {
            var f = new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse(address) }), () => throw new InvalidOperationException("Transport must not be constructed"));
            Assert.Equal("configured-rss-address-not-allowed", Assert.Throws<SimulationProblem>(() => f.Fetch(new("https://fixture.invalid/PRIVATE"), null, null, CancellationToken.None)).Message);
        }

        [Theory]
        [InlineData("ftp://fixture.invalid/PRIVATE")]
        [InlineData("https://fixture.invalid:8443/PRIVATE")]
        [InlineData("https://user:PRIVATE@fixture.invalid/")]
        [InlineData("file:///PRIVATE")]
        [InlineData("https://fixture.invalid/#PRIVATE")]
        public void InvalidUrlsNeverResolveOrSend(string url)
        {
            var f = new ConfiguredRssFetcher((_, _) => throw new InvalidOperationException("DNS must not run"), null);
            Assert.Equal("configured-rss-url-not-supported", Assert.Throws<SimulationProblem>(() => f.Fetch(new(url), null, null, CancellationToken.None)).Message);
        }

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply(request));
        }
        private static ConfiguredRssFetcher Fetcher(Func<HttpRequestMessage, HttpResponseMessage> reply) => new((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("2606:4700::1111") }), () => new Handler(reply));

        [Theory]
        [InlineData("http")]
        [InlineData("https")]
        public void PublicFeedUsesGetConfiguredProtocolAuthenticationAndBoundedBytes(string scheme)
        {
            int calls = 0;
            var f = Fetcher(r =>
            {
                calls++; Assert.Equal(HttpMethod.Get, r.Method); Assert.Equal("Basic", r.Headers.Authorization?.Scheme);
                Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:PRIVATE")), r.Headers.Authorization?.Parameter);
                Assert.Equal(HttpVersion.Version11, r.Version);
                return new(HttpStatusCode.OK) { Content = new StringContent(Xml) };
            });
            Assert.Equal(Encoding.UTF8.GetBytes(Xml), f.Fetch(new(scheme + "://fixture.invalid/?PRIVATE_TOKEN"), "fixture", "PRIVATE", CancellationToken.None)); Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData(304, "configured-rss-redirect-not-supported")]
        [InlineData(401, "configured-rss-request-failed")]
        [InlineData(500, "configured-rss-request-failed")]
        public void UpstreamErrorsAndRedirectsExposeOnlyFixedCodes(int status, string expected)
        {
            int calls = 0;
            var f = Fetcher(_ => { calls++; var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("PRIVATE") }; r.Headers.Location = new("http://127.0.0.1/PRIVATE"); return r; });
            Assert.Equal(expected, Assert.Throws<SimulationProblem>(() => f.Fetch(new("https://fixture.invalid/?PRIVATE"), null, null, CancellationToken.None)).Message);
            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        [InlineData(307)]
        [InlineData(308)]
        public void RelativeRedirectsPreserveAuthentication(int status)
        {
            int calls = 0;
            var f = Fetcher(r =>
            {
                Assert.NotNull(r.Headers.Authorization);
                if (++calls == 1) { var response = new HttpResponseMessage((HttpStatusCode)status); response.Headers.Location = new("/final", UriKind.Relative); return response; }
                Assert.Equal("/final", r.RequestUri!.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = new StringContent(Xml) };
            });
            Assert.Equal(Encoding.UTF8.GetBytes(Xml), f.Fetch(new("https://fixture.invalid/feed"), "user", "secret", CancellationToken.None));
            Assert.Equal(2, calls);
        }

        [Fact]
        public void HttpToHttpsRedirectIsFollowedWithoutForwardingAuthentication()
        {
            int calls = 0;
            var f = Fetcher(r =>
            {
                if (++calls == 1)
                {
                    Assert.Equal("http", r.RequestUri!.Scheme);
                    var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                    response.Headers.Location = new("https://fixture.invalid/final"); return response;
                }
                Assert.Equal("https", r.RequestUri!.Scheme); Assert.Null(r.Headers.Authorization);
                return new(HttpStatusCode.OK) { Content = new StringContent(Xml) };
            });
            Assert.Equal(Encoding.UTF8.GetBytes(Xml), f.Fetch(new("http://fixture.invalid/feed"), "user", "secret", CancellationToken.None));
            Assert.Equal(2, calls);
        }

        [Fact]
        public void CrossOriginRedirectsPermanentlyStripAuthentication()
        {
            int calls = 0;
            var f = Fetcher(r =>
            {
                calls++;
                if (calls == 1) Assert.NotNull(r.Headers.Authorization); else Assert.Null(r.Headers.Authorization);
                if (calls == 3) return new(HttpStatusCode.OK) { Content = new StringContent(Xml) };
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new(calls == 1 ? "https://other.invalid/feed" : "https://fixture.invalid/final");
                return response;
            });
            Assert.Equal(Encoding.UTF8.GetBytes(Xml), f.Fetch(new("https://fixture.invalid/feed"), "user", "secret", CancellationToken.None));
            Assert.Equal(3, calls);
        }

        [Theory]
        [InlineData("http://fixture.invalid/feed", "configured-rss-redirect-not-supported")]
        [InlineData("https://127.0.0.1/feed", "configured-rss-address-not-allowed")]
        [InlineData("https://fixture.invalid:8443/feed", "configured-rss-url-not-supported")]
        public void RedirectDestinationsAreValidatedBeforeTransport(string target, string expected)
        {
            int calls = 0;
            var f = new ConfiguredRssFetcher((host, _) => Task.FromResult(new[] { IPAddress.Parse(host == "127.0.0.1" ? host : "8.8.8.8") }), () => new Handler(_ =>
            {
                calls++; var response = new HttpResponseMessage(HttpStatusCode.Found); response.Headers.Location = new(target); return response;
            }));
            Assert.Equal(expected, Assert.Throws<SimulationProblem>(() => f.Fetch(new("https://fixture.invalid/feed"), null, null, CancellationToken.None)).Message);
            Assert.Equal(1, calls);
        }

        [Fact]
        public void RedirectLoopsAreBounded()
        {
            int calls = 0;
            var f = Fetcher(_ => { calls++; var response = new HttpResponseMessage(HttpStatusCode.Found); response.Headers.Location = new("/loop", UriKind.Relative); return response; });
            Assert.Equal("configured-rss-redirect-not-supported", Assert.Throws<SimulationProblem>(() => f.Fetch(new("https://fixture.invalid/feed"), null, null, CancellationToken.None)).Message);
            Assert.Equal(6, calls);
        }

        private sealed class NonSeekable(byte[] data) : MemoryStream(data)
        { public override bool CanSeek => false; }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DeclaredAndStreamingResponseLimitsAreEnforced(bool streaming)
        {
            var over = FlexGet.Rss.RssLimits.FeedBytes + 1;
            var f = Fetcher(_ => new(HttpStatusCode.OK) { Content = streaming ? new StreamContent(new NonSeekable(new byte[over])) : new ByteArrayContent(new byte[over]) });
            Assert.Equal("configured-rss-size-limit", Assert.Throws<SimulationProblem>(() => f.Fetch(new("https://fixture.invalid/"), null, null, CancellationToken.None)).Message);
        }

        [Fact]
        public void CancellationAndNetworkErrorsDoNotExposeRequestSecrets()
        {
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => Fetcher(_ => throw new InvalidOperationException()).Fetch(new("https://fixture.invalid/PRIVATE"), null, null, cancellation.Token));
            var f = Fetcher(_ => throw new HttpRequestException("PRIVATE_URL_AND_PASSWORD"));
            Assert.Equal("configured-rss-request-failed", Assert.Throws<SimulationProblem>(() => f.Fetch(new("https://fixture.invalid/PRIVATE"), null, null, CancellationToken.None)).Message);
        }
    }
}
