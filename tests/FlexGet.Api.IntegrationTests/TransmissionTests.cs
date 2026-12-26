using System.Net;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class TransmissionTests
    {
        internal static byte[] Metainfo(string name = "Show.S01E01.1080p.mkv") => Encoding.UTF8.GetBytes("d4:infod6:lengthi1e4:name" + Encoding.UTF8.GetByteCount(name) + ":" + name + "12:piece lengthi16384e6:pieces20:01234567890123456789ee");
        [Fact]
        public void TorrentHashUsesOriginalInfoBytesAndKeepsFileList()
        {
            var bytes = Metainfo(); var payload = TorrentMetainfo.Parse(bytes);
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(bytes.AsSpan(7, bytes.Length - 8))), payload.Hash);
            Assert.Equal(new[] { "Show.S01E01.1080p.mkv" }, payload.Files); Assert.Equal(bytes, payload.Metainfo);
            Assert.DoesNotContain("Show", payload.ToString());
        }
        [Theory]
        [InlineData("<html>PRIVATE</html>")]
        [InlineData("d4:infodee")]
        [InlineData("d4:infod6:lengthi01eee")]
        [InlineData("d4:infoi1e4:infoi2ee")]
        public void InvalidMetainfoIsSanitized(string text) => Assert.Equal("torrent-metainfo-invalid", Assert.Throws<ExecutionProblem>(() => TorrentMetainfo.Parse(Encoding.UTF8.GetBytes(text))).Message);
        [Theory]
        [InlineData("../unsafe.mkv")]
        [InlineData("C:\\PRIVATE")]
        public void TorrentPathsCannotTraverse(string name) => Assert.Throws<ExecutionProblem>(() => TorrentMetainfo.Parse(Metainfo(name)));
        [Fact]
        public void MagnetHexAndBase32AreValidated()
        {
            Assert.Equal(new string('0', 40), TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('A', 32)).Hash);
            Assert.Null(TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('a', 40)).Metainfo);
            Assert.Throws<ExecutionProblem>(() => TorrentMetainfo.Magnet("magnet:?xt=urn:btmh:PRIVATE"));
            Assert.Throws<ExecutionProblem>(() => TorrentMetainfo.Magnet("magnet:?xt=urn:btih:PRIVATE"));
        }
        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
        { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => reply(request, cancellation); }
        private static HttpResponseMessage Json(object args) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { result = "success", arguments = args })) };
        private static TransmissionSettings Settings => new(new("http://127.0.0.1:9091/transmission/rpc"), "fixture", "PRIVATE_PASSWORD", 1, "/series", false, ["tv"]);

        [Theory]
        [InlineData(16, false)]
        [InlineData(16, true)]
        [InlineData(17, false)]
        public async Task RpcNegotiatesSessionAndAuthenticatesWithoutMutatingDuplicates(int version, bool duplicate)
        {
            var payload = TorrentMetainfo.Parse(Metainfo()); var methods = new List<string>(); int negotiated = 0;
            var client = new TransmissionClient(() => new Handler(async (r, token) =>
            {
                Assert.Equal("Basic", r.Headers.Authorization?.Scheme);
                Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:PRIVATE_PASSWORD")), r.Headers.Authorization?.Parameter);
                if (!r.Headers.Contains("X-Transmission-Session-Id")) { negotiated++; var conflict = new HttpResponseMessage(HttpStatusCode.Conflict); conflict.Headers.Add("X-Transmission-Session-Id", "fixture-session"); return conflict; }
                var body = JsonDocument.Parse(await r.Content!.ReadAsStringAsync()).RootElement; string method = body.GetProperty("method").GetString()!; methods.Add(method);
                if (method == "session-get") return Json(new Dictionary<string, object> { ["rpc-version"] = version, ["rpc-version-minimum"] = version, ["start-added-torrents"] = true });
                if (method == "torrent-set") { Assert.Equal(16, version); Assert.False(duplicate); return Json(new { }); }
                Assert.Equal("torrent-add", method);
                var args = body.GetProperty("arguments"); Assert.Equal(Convert.ToBase64String(payload.Metainfo!), args.GetProperty("metainfo").GetString());
                Assert.Equal("/series", args.GetProperty("download-dir").GetString()); Assert.False(args.GetProperty("paused").GetBoolean());
                Assert.Equal(version >= 17, args.TryGetProperty("labels", out _));
                return Json(new Dictionary<string, object> { [duplicate ? "torrent-duplicate" : "torrent-added"] = new { id = 42, hashString = payload.Hash } });
            }));
            var session = await client.Verify(Settings, default); var result = await client.Add(Settings, payload, session, default);
            Assert.Equal(duplicate, result.Duplicate); Assert.Equal(42, result.Id); Assert.Equal(2 + (version == 16 && !duplicate ? 1 : 0), negotiated);
            Assert.Equal(version == 16 && !duplicate, methods.Contains("torrent-set"));
        }
        [Fact]
        public async Task MagnetIsSentAsFilenameAndNewerProtocolIsRejected()
        {
            string magnet = "magnet:?xt=urn:btih:" + new string('a', 40); var payload = TorrentMetainfo.Magnet(magnet);
            var client = new TransmissionClient(() => new Handler(async (r, token) =>
            {
                var body = JsonDocument.Parse(await r.Content!.ReadAsStringAsync()).RootElement;
                Assert.Equal(magnet, body.GetProperty("arguments").GetProperty("filename").GetString());
                Assert.False(body.GetProperty("arguments").TryGetProperty("metainfo", out _));
                return Json(new Dictionary<string, object> { ["torrent-added"] = new { id = 1, hashString = payload.Hash } });
            }));
            await client.Add(Settings with { Labels = [] }, payload, new(16, true), default);
            client = new TransmissionClient(() => new Handler((_, _) => Task.FromResult(Json(new Dictionary<string, object> { ["rpc-version"] = 18 }))));
            Assert.Equal("transmission-version-unsupported", (await Assert.ThrowsAsync<ExecutionProblem>(() => client.Verify(Settings, default))).Message);
        }
        [Theory]
        [InlineData(401, "transmission-authentication-failed")]
        [InlineData(403, "transmission-access-denied")]
        [InlineData(302, "transmission-http-failed")]
        [InlineData(500, "transmission-http-failed")]
        public async Task ErrorsNeverEchoBodiesOrFollowRedirects(int code, string expected)
        {
            int calls = 0; var client = new TransmissionClient(() => new Handler((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("PRIVATE") }); }));
            Assert.Equal(expected, (await Assert.ThrowsAsync<ExecutionProblem>(() => client.Verify(Settings, default))).Message); Assert.Equal(1, calls);
        }
        [Fact]
        public async Task RpcTimeoutAndCancellationAreBounded()
        {
            var client = new TransmissionClient(() => new Handler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Json(new { }); }));
            Assert.Equal("transmission-timeout", (await Assert.ThrowsAsync<ExecutionProblem>(() => client.Verify(Settings, default))).Message);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Verify(Settings, cancelled.Token));
        }
        [Fact]
        public void AcquisitionUsesPublicOnlyFeedTransportAndSanitizesDenials()
        {
            var acquirer = new TorrentAcquirer(new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Loopback }), () => throw new InvalidOperationException()));
            Assert.Equal("torrent-address-not-allowed", Assert.Throws<ExecutionProblem>(() => acquirer.Acquire("http://127.0.0.1/PRIVATE", default)).Message);
        }
        [Fact]
        public void LedgerReservationsAreDurableAndExclusive()
        {
            using var f = new ApiFixture(); var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_AUTH_DB"] = Path.Combine(f.DirectoryPath, "auth.sqlite") }).Build();
            using var first = new ExecutionHistoryStore(config); string identity = first.Identity("PRIVATE_URL");
            Assert.True(first.Reserve([identity], "execution", "E1", new string('a', 40), "endpoint"));
            Assert.False(first.Reserve([identity, "another"], "other", "E1", new string('a', 40), "endpoint"));
            Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(config));
            using var readOnly = new ExecutionHistoryStore(config, readOnly: true); Assert.Equal(identity, readOnly.Identity("PRIVATE_URL")); Assert.True(readOnly.HasIdentity(identity)); Assert.False(readOnly.HasIdentity("another"));
            first.Save("owner", new("execution", "T1", "src-test", "execute", "running", DateTimeOffset.UtcNow, null, [new("E1", "Entry", "accepted", "submitting", "in-flight", new string('a', 40))]));
            first.Dispose();
            using var second = new ExecutionHistoryStore(config); Assert.Equal("reconciliation-required", second.Get("owner", "execution")!.Entries[0].Status); Assert.Null(second.Get("other-owner", "execution"));
        }
        [Fact]
        public void TorrentAcquisitionFollowsValidatedRedirectsAndRequestsBinaryMetainfo()
        {
            int calls = 0;
            var transport = new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), () => new Handler((request, token) =>
            {
                calls++; Assert.Contains(request.Headers.Accept, h => h.MediaType == "application/x-bittorrent"); Assert.Null(request.Headers.Authorization);
                if (calls == 1) { var redirect = new HttpResponseMessage(HttpStatusCode.Found); redirect.Headers.Location = new("/final", UriKind.Relative); return Task.FromResult(redirect); }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Metainfo()) });
            }));
            Assert.Equal(TorrentMetainfo.Parse(Metainfo()).Hash, new TorrentAcquirer(transport).Acquire("https://fixture.invalid/feed?PRIVATE", default).Hash); Assert.Equal(2, calls);
        }
        [Fact]
        public void AcquisitionRejectsPrivateRedirectsAndOversizedBodies()
        {
            int calls = 0;
            var transport = new ConfiguredRssFetcher((host, _) => Task.FromResult(new[] { host == "private.invalid" ? IPAddress.Loopback : IPAddress.Parse("8.8.8.8") }), () => new Handler((request, token) =>
            {
                calls++; var response = new HttpResponseMessage(HttpStatusCode.Found); response.Headers.Location = new("https://private.invalid/PRIVATE"); return Task.FromResult(response);
            }));
            Assert.Equal("torrent-address-not-allowed", Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(transport).Acquire("https://fixture.invalid/PRIVATE", default)).Message); Assert.Equal(1, calls);
            transport = new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), () => new Handler((request, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1048577]) })));
            Assert.Equal("torrent-size-limit", Assert.Throws<ExecutionProblem>(() => new TorrentAcquirer(transport).Acquire("https://fixture.invalid/PRIVATE", default)).Message);
        }
        [Theory]
        [InlineData("{\"rpc-version\":\"PRIVATE\"}")]
        [InlineData("{\"rpc-version\":16,\"start-added-torrents\":42}")]
        public async Task MalformedTypedRpcFieldsUseSanitizedCategories(string arguments)
        {
            var client = new TransmissionClient(() => new Handler((r, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"result\":\"success\",\"arguments\":" + arguments + "}") })));
            var error = await Assert.ThrowsAsync<ExecutionProblem>(() => client.Verify(Settings, default)); Assert.DoesNotContain("PRIVATE", error.Message);
        }

    }

}
