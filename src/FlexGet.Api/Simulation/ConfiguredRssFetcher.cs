using FlexGet.Api.Trackers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace FlexGet.Api.Simulation
{
    public interface IConfiguredRssFetcher
    {
        byte[] Fetch(Uri feed, string? username, string? password, CancellationToken cancellation);
    }

    /// <summary>One explicit configured HTTP(S) feed GET; bounded redirects; no proxy, cookies or URL logging.</summary>
    public sealed class ConfiguredRssFetcher : IConfiguredRssFetcher
    {
        internal const int MaximumBytes = 1048576;
        private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve;
        private readonly Func<HttpMessageHandler>? testHandler;
        public ConfiguredRssFetcher() : this((host, token) => Dns.GetHostAddressesAsync(host, token), null) { }
        internal ConfiguredRssFetcher(Func<string, CancellationToken, Task<IPAddress[]>> resolver, Func<HttpMessageHandler>? handler)
        { resolve = resolver; testHandler = handler; }

        public byte[] Fetch(Uri feed, string? username, string? password, CancellationToken cancellation) =>
            FetchResource(feed, username, password, "application/rss+xml, application/atom+xml, application/xml, text/xml", cancellation,
                maximum: FlexGet.Rss.RssLimits.FeedBytes);
        internal byte[] FetchTorrent(Uri uri, CancellationToken cancellation, TrackerAuthorization? authorization = null) =>
            FetchResource(uri, null, null, "application/x-bittorrent, application/octet-stream, */*", cancellation, authorization);
        /// <summary>What the IMDb reads ask of a page, and only of an IMDb page.</summary>
        internal const string ImdbAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
        internal static string ImdbUserAgent => "FlexGet.NET/" + BuildInformation.Current.ApplicationVersion;

        /// <summary>
        /// One IMDb page. Ordinary content negotiation, an honest product user agent and HTTP/2
        /// offered with HTTP/1.1 as the fallback: nothing imitates a browser. Every response is
        /// described to <paramref name="observe"/> and classified (<see cref="ImdbResponses"/>)
        /// before its status is handled; an error response whose headers do not already say what
        /// it is has the bounded start of its body inspected for a challenge page. Every request,
        /// redirects included, first passes <paramref name="beforeRequest"/>, which paces them. The
        /// network rules are those of every other request.
        /// </summary>
        internal byte[] FetchImdbPage(Uri uri, string language, CancellationToken cancellation, Action<ImdbResponseFacts>? observe = null,
            Action<CancellationToken>? beforeRequest = null) =>
            FetchResource(uri, null, null, ImdbAccept, cancellation, requiredHost: "www.imdb.com", language: AcceptLanguage(language), imdb: (response, token) =>
            {
                var facts = ImdbResponses.Facts(response, DateTimeOffset.UtcNow);
                if (ImdbResponses.NeedsBody(facts)) facts = facts with { ChallengeMarker = ImdbResponses.InspectErrorBody(response, token) };
                observe?.Invoke(facts);
                if (ImdbResponses.Classify(facts) is { } code) throw new SimulationProblem(facts.Status == 429 ? 429 : 502, code);
            }, beforeRequest: beforeRequest);

        /// <summary>The configured language, then its primary language at a lower weight: en-us gives "en-us, en;q=0.9".</summary>
        internal static string AcceptLanguage(string language) =>
            language.Length > 2 && language[2] == '-' ? language + ", " + language[..2] + ";q=0.9" : language;

        private byte[] FetchResource(Uri feed, string? username, string? password, string accept, CancellationToken cancellation, TrackerAuthorization? authorization = null, string? requiredHost = null, string? language = null, int maximum = MaximumBytes, Action<HttpResponseMessage, CancellationToken>? imdb = null,
            Action<CancellationToken>? beforeRequest = null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(10)); cancellation = deadline.Token;
            try
            {
                bool sendCredentials = true;
                for (int redirects = 0; ; redirects++)
                {
                    if (requiredHost is not null && (feed.Scheme != "https" || feed.IdnHost != requiredHost))
                        throw new SimulationProblem(422, "imdb-watchlist-redirect-denied");
                    if (!feed.IsAbsoluteUri || feed.Scheme is not ("http" or "https") || feed.Port != (feed.Scheme == "https" ? 443 : 80) || feed.UserInfo.Length != 0 || feed.Fragment.Length != 0 || feed.AbsoluteUri.Length > 8192)
                        throw new SimulationProblem(422, "configured-rss-url-not-supported");
                    var requestUri = authorization?.Apply(feed) ?? feed;
                    beforeRequest?.Invoke(cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    var addresses = resolve(feed.IdnHost, cancellation).GetAwaiter().GetResult();
                    if (addresses.Length is 0 or > 16 || addresses.Any(a => !IsPublicAddress(a)))
                        throw new SimulationProblem(422, "configured-rss-address-not-allowed");
                    using var handler = testHandler?.Invoke() ?? new SocketsHttpHandler
                    {
                        AllowAutoRedirect = false,
                        UseProxy = false,
                        UseCookies = false,
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                        ConnectTimeout = TimeSpan.FromSeconds(3),
                        MaxResponseHeadersLength = 32,
                        MaxConnectionsPerServer = 1,
                        // Connect only to the addresses validated above, preventing DNS rebinding.
                        ConnectCallback = async (context, token) =>
                        {
                            if (!string.Equals(context.DnsEndPoint.Host, feed.IdnHost, StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port != feed.Port)
                                throw new HttpRequestException("Feed connection denied");
                            foreach (var address in addresses)
                            {
                                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                                try { await socket.ConnectAsync(new IPEndPoint(address, feed.Port), token); return new NetworkStream(socket, ownsSocket: true); }
                                catch (SocketException) { socket.Dispose(); }
                                catch { socket.Dispose(); throw; }
                            }
                            throw new HttpRequestException("Feed connection unavailable");
                        }
                    };
                    // A direct client avoids HttpClientFactory's automatic URL-bearing request logs.
                    using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
                    // Only IMDb reads offer HTTP/2; every other request stays exactly HTTP/1.1, as before.
                    using var request = imdb is null
                        ? new HttpRequestMessage(HttpMethod.Get, requestUri) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact }
                        : new HttpRequestMessage(HttpMethod.Get, requestUri) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
                    request.Headers.Accept.ParseAdd(accept);
                    if (language is not null) request.Headers.AcceptLanguage.ParseAdd(language);
                    request.Headers.UserAgent.ParseAdd(imdb is null ? "FlexGet.NET/preview" : ImdbUserAgent);
                    if (sendCredentials && (username is not null || password is not null))
                        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes((username ?? "") + ":" + (password ?? ""))));
                    using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).GetAwaiter().GetResult();
                    imdb?.Invoke(response, cancellation);
                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                    {
                        var location = response.Headers.Location;
                        if (redirects >= 5 || location is null || !Uri.TryCreate(feed, location, out var next) || feed.Scheme == "https" && next.Scheme == "http")
                            throw new SimulationProblem(422, "configured-rss-redirect-not-supported");
                        if (authorization is not null && !string.Equals(next.IdnHost, authorization.Original.IdnHost, StringComparison.OrdinalIgnoreCase))
                            throw new SimulationProblem(422, "tracker-cross-host-redirect-denied");
                        // Once an origin changes, never reattach the configured credentials.
                        sendCredentials &= feed.Scheme == next.Scheme && feed.IdnHost == next.IdnHost && feed.Port == next.Port;
                        feed = next;
                        continue;
                    }
                    if ((int)response.StatusCode is >= 300 and < 400) throw new SimulationProblem(422, "configured-rss-redirect-not-supported");
                    if (!response.IsSuccessStatusCode) throw new SimulationProblem(502, "configured-rss-request-failed");
                    if (response.Content.Headers.ContentLength > maximum) throw new SimulationProblem(413, "configured-rss-size-limit");
                    using var body = response.Content.ReadAsStreamAsync(cancellation).GetAwaiter().GetResult();
                    using var output = new MemoryStream(); var chunk = new byte[16384]; int read;
                    while ((read = body.ReadAsync(chunk, cancellation).AsTask().GetAwaiter().GetResult()) != 0)
                    {
                        if (output.Length + read > maximum) throw new SimulationProblem(413, "configured-rss-size-limit");
                        output.Write(chunk, 0, read);
                    }
                    return output.ToArray();
                }
            }
            catch (Exception e) when (e is HttpRequestException or SocketException or IOException or System.Security.Authentication.AuthenticationException)
            { throw new SimulationProblem(502, "configured-rss-request-failed"); }
        }

        internal static bool IsPublicAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return !(b[0] is 0 or 10 or 127 or >= 224 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254 ||
                    b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99) ||
                    b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) || b[0] == 203 && b[1] == 0 && b[2] == 113);
            return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && (b[0] & 0xe0) == 0x20 &&
                !(b[0] == 0x20 && b[1] == 0x01 && (b[2] <= 1 || b[2] == 0x0d && b[3] == 0xb8) || b[0] == 0x20 && b[1] == 0x02 || b[0] == 0x3f && b[1] == 0xff);
        }
    }
}
