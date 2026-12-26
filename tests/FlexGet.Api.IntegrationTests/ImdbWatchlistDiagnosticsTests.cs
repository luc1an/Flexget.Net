using System.Net;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// IMDb list compatibility maintenance: classification, diagnostics, pacing, caching and the
/// isolation of IMDb request details. Every response is a deterministic fixture; IMDb is never
/// contacted.
/// </summary>
public sealed class ImdbWatchlistDiagnosticsTests
{
    private static readonly ImdbWatchlistConfiguration Watchlist = new("ur1234567", "watchlist", ["movies"], "en-us");

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            lock (Requests) Requests.Add(request);
            return reply(request);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Lines : ILogger<ImdbWatchlistSource>
    {
        public readonly List<string> Logged = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(";", pairs.Select(p => p.Key + "=" + p.Value)) : "";
            lock (Logged) Logged.Add(eventId.Name + " " + formatter(state, exception) + " " + properties);
        }
    }

    private static string Page(int total, params (string Id, string Type)[] items) => "<html><script type='application/json' id='__NEXT_DATA__'>" +
        JsonSerializer.Serialize(new
        {
            props = new { pageProps = new { totalItems = total, mainColumnData = new { advancedTitleSearch = new { edges = items.Select(item => new { node = new { title = new { id = item.Id, titleType = new { id = item.Type } } } }) } } } }
        }) + "</script></html>";

    private static HttpResponseMessage Html(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private static (ImdbWatchlistSource Source, Handler Handler, Clock Clock, Lines Log) Provider(Func<HttpRequestMessage, HttpResponseMessage> reply,
        TimeSpan? spacing = null, string address = "8.8.8.8")
    {
        var handler = new Handler(request => Task.FromResult(reply(request)));
        var clock = new Clock();
        var log = new Lines();
        var source = new ImdbWatchlistSource(new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }), () => handler), log, clock)
        { Spacing = spacing ?? TimeSpan.Zero };
        return (source, handler, clock, log);
    }

    private static string Code(Action read) => Assert.Throws<SimulationProblem>(read).Message;

    // ---------------------------------------------------------------- requests

    [Fact]
    public void ImdbRequestsNegotiateContentAndOfferHttp2WithoutImitatingABrowser()
    {
        var (source, handler, _, _) = Provider(_ => Html(Page(1, ("tt1234567", "movie"))));

        Assert.Equal(new[] { "tt1234567" }, source.Read(Watchlist with { Language = "de-de" }, default).Ids);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(ConfiguredRssFetcher.ImdbAccept, request.Headers.Accept.ToString().Replace(", ", ",").Replace("; ", ";"));
        Assert.Equal("de-de, de; q=0.9", request.Headers.AcceptLanguage.ToString());
        Assert.StartsWith("FlexGet.NET/", request.Headers.UserAgent.ToString());
        Assert.DoesNotContain("Mozilla", request.Headers.UserAgent.ToString());
        Assert.False(request.Headers.Contains("sec-ch-ua"));
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Equal((HttpVersion.Version20, HttpVersionPolicy.RequestVersionOrLower), (request.Version, request.VersionPolicy));
    }

    [Fact]
    public void TrackerAndFeedRequestsAreUnchanged()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }));
        var fetcher = new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), () => handler);

        fetcher.FetchTorrent(new Uri("https://tracker.invalid/download/1"), default);
        fetcher.Fetch(new Uri("https://tracker.invalid/rss"), "user", "PRIVATE", default);

        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("FlexGet.NET/preview", request.Headers.UserAgent.ToString());
            Assert.Equal((HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact), (request.Version, request.VersionPolicy));
            Assert.Empty(request.Headers.AcceptLanguage);
        });
        Assert.Equal("application/x-bittorrent, application/octet-stream, */*", handler.Requests[0].Headers.Accept.ToString());
        Assert.Equal("Basic", handler.Requests[1].Headers.Authorization!.Scheme);
    }

    [Fact]
    public void PublicAddressHostAndSchemeRulesStillApplyToImdb()
    {
        var (privateAddress, handler, _, _) = Provider(_ => Html(Page(0)), address: "10.0.0.1");
        Assert.Equal("imdb-watchlist-unavailable", Code(() => privateAddress.Read(Watchlist, default)));
        Assert.Empty(handler.Requests);
        var (downgrade, _, _, _) = Provider(_ => { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new("http://www.imdb.com/user/x"); return r; });
        // A downgrade to HTTP is refused by the fetcher's own redirect rule, before the IMDb host rule.
        Assert.Equal("imdb-watchlist-unavailable", Code(() => downgrade.Read(Watchlist, default)));
        var (elsewhere, _, _, _) = Provider(_ => { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new("https://other.invalid/x"); return r; });
        Assert.Equal("imdb-watchlist-redirect-denied", Code(() => elsewhere.Read(Watchlist, default)));
        var (oversized, _, _, _) = Provider(_ => Html(new string('x', ConfiguredRssFetcher.MaximumBytes + 1)));
        Assert.Equal("imdb-watchlist-unavailable", Code(() => oversized.Read(Watchlist, default)));
    }

    // ---------------------------------------------------------------- classification

    public static TheoryData<string, int, string?, string, string> Classifications() => new()
    {
        // case, status, WAF action, body, expected
        { "challenge status", 202, null, "", ImdbOutcomes.AccessChallenge },
        { "challenge header", 200, "challenge", "", ImdbOutcomes.AccessChallenge },
        { "challenge in body", 200, null, "<script>window.gokuProps = {};</script>", ImdbOutcomes.AccessChallenge },
        { "captcha", 405, "captcha", "", ImdbOutcomes.Captcha },
        { "forbidden", 403, null, "PRIVATE", ImdbOutcomes.Forbidden },
        { "blocked", 403, "block", "", ImdbOutcomes.Forbidden },
        { "unknown waf action", 200, "something-new", "", ImdbOutcomes.Forbidden },
        { "missing", 404, null, "", ImdbOutcomes.NotFound },
        { "gone", 410, null, "", ImdbOutcomes.NotFound },
        { "rate limited", 429, null, "", ImdbOutcomes.RateLimited },
        { "server error", 500, null, "", ImdbOutcomes.Unavailable },
        { "service unavailable", 503, null, "", ImdbOutcomes.Unavailable },
        { "other page", 200, null, "<html>PRIVATE sign-in page</html>", ImdbOutcomes.UnexpectedPage },
        { "broken list", 200, null, "<script id='__NEXT_DATA__' type='application/json'>{\"props\":{}}</script>", "imdb-watchlist-invalid-response" },
        // Conflicting markers: the most specific one decides.
        { "captcha over forbidden", 403, "captcha", "", ImdbOutcomes.Captcha },
        { "challenge over rate limit", 429, "challenge", "", ImdbOutcomes.AccessChallenge },
        { "block over missing", 404, "block", "", ImdbOutcomes.Forbidden },
        { "challenge over list data", 200, null, "window.gokuProps " + Page(1, ("tt1234567", "movie")), ImdbOutcomes.AccessChallenge },
        { "challenge status over list data", 202, null, Page(1, ("tt1234567", "movie")), ImdbOutcomes.AccessChallenge },
    };

    [Theory, MemberData(nameof(Classifications))]
    public void EveryResponseIsClassifiedInPrecedenceAndNeverReadAsAList(string situation, int status, string? waf, string body, string expected)
    {
        var (source, _, _, log) = Provider(_ =>
        {
            var response = Html(body, (HttpStatusCode)status);
            if (waf is not null) response.Headers.Add("x-amzn-waf-action", waf);
            return response;
        });

        Assert.True(expected == Code(() => source.Read(Watchlist, default)), situation);

        // The diagnostic says what happened and nothing about whose list it was.
        var line = Assert.Single(log.Logged, l => l.StartsWith("Imdb.ListUnavailable", StringComparison.Ordinal));
        Assert.Contains("ReasonCode=" + expected, line);
        Assert.DoesNotContain("ur1234567", line);
        Assert.DoesNotContain("imdb.com", line);
        Assert.DoesNotContain("PRIVATE", line);
    }

    [Fact]
    public void RetryAfterIsReadAsADelayOrADateAndBounded()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(120), ImdbResponses.RetryAfter(new(TimeSpan.FromSeconds(120)), now));
        Assert.Equal(TimeSpan.FromMinutes(3), ImdbResponses.RetryAfter(new(now.AddMinutes(3)), now));
        Assert.Equal(TimeSpan.Zero, ImdbResponses.RetryAfter(new(now.AddMinutes(-3)), now));
        Assert.Null(ImdbResponses.RetryAfter(null, now));
        // Extreme values: a year at most is read; a delay beyond what the platform parses is no Retry-After.
        Assert.Equal(TimeSpan.FromDays(365), ImdbResponses.RetryAfter(new(TimeSpan.FromDays(4000)), now));
        // The server's delay is honored as asked, not cut to an execution bound...
        Assert.Equal((TimeSpan.FromHours(6), false), ImdbResponses.Suppression(ImdbOutcomes.RateLimited, TimeSpan.FromHours(6)));
        Assert.Equal((TimeSpan.FromHours(2), false), ImdbResponses.Suppression(ImdbOutcomes.AccessChallenge, TimeSpan.FromHours(2)));
        // ...up to 24 hours, reported as capped beyond.
        Assert.Equal((ImdbResponses.MaximumSuppression, true), ImdbResponses.Suppression(ImdbOutcomes.RateLimited, TimeSpan.FromDays(3)));
        // A zero or past value has a floor; no value has the outcome's default.
        Assert.Equal((TimeSpan.FromSeconds(10), false), ImdbResponses.Suppression(ImdbOutcomes.RateLimited, TimeSpan.Zero));
        Assert.Equal((ImdbResponses.DefaultRateLimit, false), ImdbResponses.Suppression(ImdbOutcomes.RateLimited, null));
        Assert.Equal((ImdbResponses.DefaultRefusal, false), ImdbResponses.Suppression(ImdbOutcomes.Captcha, null));
        Assert.Equal((TimeSpan.FromMinutes(10), false), ImdbResponses.Suppression(ImdbOutcomes.Unavailable, TimeSpan.FromMinutes(10)));
        Assert.Null(ImdbResponses.Suppression(ImdbOutcomes.NotFound, TimeSpan.FromMinutes(1)));
        Assert.Null(ImdbResponses.Suppression(ImdbOutcomes.Unavailable, null));
        Assert.Null(ImdbResponses.Suppression(ImdbOutcomes.UnexpectedPage, TimeSpan.FromMinutes(1)));
    }

    // ---------------------------------------------------------------- pacing and hold-back

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARateLimitHoldsBackEveryReadUntilRetryAfterAndThenReadsAgain(bool refresh)
    {
        var limited = true;
        var (source, handler, clock, log) = Provider(_ =>
        {
            if (!limited) return Html(Page(1, ("tt1234567", "movie")));
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
            return response;
        });

        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(Watchlist, default)));
        Assert.Contains(log.Logged, l => l.Contains("RetryAfterSeconds=120"));
        limited = false;
        clock.Now += TimeSpan.FromSeconds(119);
        // Held back: no request, the same code, ordinary read or mandatory refresh alike.
        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(Watchlist, default, refresh)));
        Assert.Single(handler.Requests);
        Assert.Contains(log.Logged, l => l.StartsWith("Imdb.ListHeldBack", StringComparison.Ordinal) && l.Contains("RetryAfterSeconds=1"));
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.Single(source.Read(Watchlist, default, refresh).Ids);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void PagesAreSpacedAndAWaitEndsWithItsCancellation()
    {
        var (source, handler, _, _) = Provider(request => Html(request.RequestUri!.Query.Contains("page=1")
            ? Page(2, ("tt1234567", "movie")) : Page(2, ("tt7654321", "movie"))), spacing: TimeSpan.FromMilliseconds(300));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(2, source.Read(Watchlist, default).Ids.Count);
        Assert.True(watch.ElapsedMilliseconds >= 280, watch.ElapsedMilliseconds.ToString());

        // A read that has to wait for its turn ends when it is cancelled, not when the wait would.
        var (slow, _, _, _) = Provider(request => Html(request.RequestUri!.Query.Contains("page=1")
            ? Page(2, ("tt1234567", "movie")) : Page(2, ("tt7654321", "movie"))), spacing: TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        watch.Restart();
        Assert.ThrowsAny<OperationCanceledException>(() => slow.Read(Watchlist, cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        Assert.Equal(2, handler.Requests.Count);
    }

    // ---------------------------------------------------------------- cache and refresh

    [Fact]
    public void ACompleteSnapshotServesOrdinaryReadsUntilItExpiresAndARefreshAlwaysReads()
    {
        var ids = new[] { ("tt1234567", "movie") };
        var (source, handler, clock, _) = Provider(_ => Html(Page(ids.Length, ids)));

        source.Read(Watchlist, default);
        clock.Now += ImdbWatchlistSource.CacheLifetime - TimeSpan.FromSeconds(1);
        source.Read(Watchlist, default);
        Assert.Single(handler.Requests);

        // A refresh reads now, and what it read serves the next ordinary read.
        ids = [("tt1234567", "movie"), ("tt7654321", "movie")];
        Assert.Equal(2, source.Read(Watchlist, default, refresh: true).Ids.Count);
        Assert.Equal(2, source.Read(Watchlist, default).Ids.Count);
        Assert.Equal(2, handler.Requests.Count);

        clock.Now += ImdbWatchlistSource.CacheLifetime + TimeSpan.FromSeconds(1);
        source.Read(Watchlist, default);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(202)]
    [InlineData(503)]
    [InlineData(200)]
    public void AFailedRefreshNeverFallsBackToTheCachedSnapshotAndNothingFailedIsCached(int failure)
    {
        var failing = false;
        var (source, handler, clock, _) = Provider(_ => failing
            ? failure == 200 ? Html(Page(2, ("tt1234567", "movie"))) /* incomplete: one of two */ : Html("", (HttpStatusCode)failure)
            : Html(Page(1, ("tt1234567", "movie"))));
        Assert.Single(source.Read(Watchlist, default).Ids);
        failing = true;

        Assert.Throws<SimulationProblem>(() => source.Read(Watchlist, default, refresh: true));
        // The cached snapshot was removed by the refresh: an ordinary read cannot return it either.
        Assert.Throws<SimulationProblem>(() => source.Read(Watchlist, default));
        failing = false;
        clock.Now += ImdbResponses.MaximumSuppression + TimeSpan.FromSeconds(1);
        Assert.Single(source.Read(Watchlist, default).Ids);
        Assert.True(handler.Requests.Count >= 3);
    }

    // ---------------------------------------------------------------- R1: the server's delay is honored

    [Theory]
    [InlineData(6 * 3600, 6 * 3600, false)]
    [InlineData(3 * 24 * 3600, 24 * 3600, true)]
    public void ALongRetryAfterSuppressesRequestsForAsLongAsTheServerAskedUpTo24Hours(int asked, int applied, bool capped)
    {
        var limited = true;
        var (source, handler, clock, log) = Provider(_ =>
        {
            if (!limited) return Html(Page(1, ("tt1234567", "movie")));
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(asked));
            return response;
        });

        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(Watchlist, default)));
        Assert.Contains(log.Logged, l => l.Contains("SuppressedSeconds=" + applied) && l.Contains("SuppressionCapped=" + capped));
        limited = false;
        clock.Now += TimeSpan.FromSeconds(applied - 1);
        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(Watchlist, default, refresh: true)));
        Assert.Single(handler.Requests);
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.Single(source.Read(Watchlist, default, refresh: true).Ids);
    }

    // ---------------------------------------------------------------- R4: challenge pages behind error statuses

    [Theory]
    [InlineData(403, null, "<html><script>window.gokuProps = {};</script></html>", ImdbOutcomes.AccessChallenge)]
    [InlineData(404, null, "<script>window.gokuProps = {};</script>", ImdbOutcomes.AccessChallenge)]
    [InlineData(500, null, "<script>window.gokuProps = {};</script>", ImdbOutcomes.AccessChallenge)]
    [InlineData(429, null, "<script>window.gokuProps = {};</script>", ImdbOutcomes.AccessChallenge)]
    [InlineData(405, "captcha", "<script>window.gokuProps = {};</script>", ImdbOutcomes.Captcha)]
    [InlineData(403, null, "far", ImdbOutcomes.Forbidden)]
    [InlineData(403, null, "large", ImdbOutcomes.Forbidden)]
    [InlineData(404, null, "PRIVATE not found", ImdbOutcomes.NotFound)]
    public void AChallengePageBehindAnErrorStatusIsAChallengeWithinABoundedInspection(int status, string? waf, string body, string expected)
    {
        // A marker beyond the inspected start is not read; a body beyond the size limit is never read whole.
        var content = body switch
        {
            "far" => new string(' ', ImdbResponses.ErrorBodyInspection) + "window.gokuProps",
            "large" => new string('x', ConfiguredRssFetcher.MaximumBytes * 2),
            _ => body
        };
        var (source, _, _, log) = Provider(_ =>
        {
            var response = Html(content, (HttpStatusCode)status);
            if (waf is not null) response.Headers.Add("x-amzn-waf-action", waf);
            return response;
        });

        Assert.Equal(expected, Code(() => source.Read(Watchlist, default)));
        var line = Assert.Single(log.Logged, l => l.StartsWith("Imdb.ListUnavailable", StringComparison.Ordinal));
        Assert.DoesNotContain("gokuProps", line);
        Assert.DoesNotContain("PRIVATE", line);
    }

    // ---------------------------------------------------------------- R2: one read at a time, never beyond a caller's bound

    private static (ImdbWatchlistSource Source, Handler Handler) Held(SemaphoreSlim release, TaskCompletionSource entered, TimeSpan deadline)
    {
        var first = 1;
        var handler = new Handler(async request =>
        {
            // The first request is held, ignoring cancellation, until the test lets it go.
            if (Interlocked.Exchange(ref first, 0) == 1) { entered.TrySetResult(); await release.WaitAsync(); }
            return Html(Page(1, ("tt1234567", "movie")));
        });
        var source = new ImdbWatchlistSource(new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), () => handler))
        { Spacing = TimeSpan.Zero, Deadline = deadline };
        return (source, handler);
    }

    private static ImdbWatchlistConfiguration List(int n) => new(null, "ls" + n.ToString("D9"), ["all"], "en-us");

    [Fact]
    public async Task AWaitingReadEndsWithItsCancellationAndOthersCompleteWhenTheReadAheadFinishes()
    {
        using var release = new SemaphoreSlim(0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (source, handler) = Held(release, entered, TimeSpan.FromSeconds(20));
        var ahead = Task.Run(() => source.Read(List(1), default));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => source.Read(List(2), cancel.Token)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        Assert.False(ahead.IsCompleted);

        var waiting = Task.Run(() => source.Read(List(3), default));
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        release.Release();
        Assert.Single((await ahead.WaitAsync(TimeSpan.FromSeconds(10))).Ids);
        Assert.Single((await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Ids);
        // The cancelled read never reached IMDb.
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AReadWhoseDeadlineEndsWhileWaitingTimesOutAndTheGateIsNeverLost()
    {
        using var release = new SemaphoreSlim(0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (source, handler) = Held(release, entered, TimeSpan.FromMilliseconds(400));
        var ahead = Task.Run(() => source.Read(List(1), default));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var waited = await Assert.ThrowsAsync<SimulationProblem>(() => Task.Run(() => source.Read(List(2), default)));
        Assert.Equal(("imdb-watchlist-timeout", 408), (waited.Message, waited.Status));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        Assert.False(ahead.IsCompleted);

        // The read ahead outlived its own deadline: it ends as a timeout, and releases the gate.
        release.Release();
        Assert.Equal("imdb-watchlist-timeout", (await Assert.ThrowsAsync<SimulationProblem>(() => ahead.WaitAsync(TimeSpan.FromSeconds(10)))).Message);
        Assert.Single(source.Read(List(3), default).Ids);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ConcurrentReadsAreSerializedAndTheCacheStaysBounded()
    {
        int inside = 0, most = 0;
        var handler = new Handler(async _ =>
        {
            var now = Interlocked.Increment(ref inside);
            lock (this) most = Math.Max(most, now);
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
            return Html(Page(1, ("tt1234567", "movie")));
        });
        var source = new ImdbWatchlistSource(new ConfiguredRssFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), () => handler))
        { Spacing = TimeSpan.Zero, Deadline = TimeSpan.FromSeconds(30) };

        // Readers at the same time: one request at a time, every reader served.
        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() => source.Read(List(n), default))));
        Assert.All(results, r => Assert.Single(r.Ids));
        Assert.Equal(1, most);

        // Many lists: the cache never holds more than its bound.
        for (var n = 9; n <= 40; n++) source.Read(List(n), default);
        Assert.Equal(40, handler.Requests.Count);
        Assert.InRange(source.CachedCount, 1, ImdbWatchlistSource.MaximumCached);
    }

    // ---------------------------------------------------------------- R5: suppression scope and pacing of redirects

    [Fact]
    public void SuppressionCoversEveryListOfTheInstanceButLeavesCompleteCachedSnapshotsToOrdinaryReads()
    {
        var limited = false;
        var (source, handler, clock, _) = Provider(_ =>
        {
            if (!limited) return Html(Page(1, ("tt1234567", "movie")));
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(300));
            return response;
        });
        Assert.Single(source.Read(List(2), default).Ids);
        limited = true;
        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(List(1), default)));
        var requests = handler.Requests.Count;

        // Another list: its cached complete snapshot still answers an ordinary read...
        Assert.Single(source.Read(List(2), default).Ids);
        // ...but a refresh of it, and any list without a snapshot, is suppressed without a request.
        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(List(2), default, refresh: true)));
        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(List(3), default)));
        // The refresh removed the snapshot it could not replace.
        Assert.Equal(ImdbOutcomes.RateLimited, Code(() => source.Read(List(2), default)));
        Assert.Equal(requests, handler.Requests.Count);
        limited = false;
        clock.Now += TimeSpan.FromSeconds(301);
        Assert.Single(source.Read(List(3), default).Ids);
    }

    [Fact]
    public void ARedirectIsPacedLikeEveryOtherRequest()
    {
        var times = new List<long>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (source, _, _, _) = Provider(request =>
        {
            lock (times) times.Add(watch.ElapsedMilliseconds);
            if (!request.RequestUri!.AbsolutePath.EndsWith("/moved/", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new("https://www.imdb.com/user/ur1234567/moved/");
                return redirect;
            }
            return Html(Page(1, ("tt1234567", "movie")));
        }, spacing: TimeSpan.FromMilliseconds(300));

        Assert.Single(source.Read(Watchlist, default).Ids);

        Assert.Equal(2, times.Count);
        Assert.True(times[1] - times[0] >= 280, $"{times[1] - times[0]} ms between the request and its redirect");
    }
}
