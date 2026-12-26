using System.Collections.Frozen;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Observability;
using FlexGet.DecisionPreview;

namespace FlexGet.Api.Simulation;

public sealed record ImdbWatchlistSnapshot(IReadOnlySet<string> Ids)
{
    public override string ToString() => "ImdbWatchlistSnapshot";
}
public interface IImdbWatchlistSource
{
    ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false);
}

/// <summary>
/// Bounded public IMDb Next.js list pages. No login, cookies, list changes or script execution,
/// and no challenge is ever solved: a page IMDb withholds is reported, classified, never read as
/// a list (docs/imdb-watchlist.md).
/// <para>
/// Reads and refreshes. An ordinary read may return a complete snapshot read within
/// <see cref="CacheLifetime"/>. A refresh never does: it removes the cached snapshot before it
/// reads, so a failed refresh leaves no snapshot to fall back to. Only complete reads are
/// cached (at most <see cref="MaximumCached"/> configurations); a failure, an incomplete or an
/// unreadable list never is, and never becomes empty.
/// </para>
/// <para>
/// One read at a time. Reads wait their turn on a gate that honors cancellation and the read's
/// deadline, which starts before the wait: a caller is never held beyond its own bound, and the
/// cache, pacing and suppression state is only ever changed by the read that holds the gate.
/// </para>
/// <para>
/// Pacing and suppression. Every request to IMDb, a redirect included, is at least
/// <see cref="Spacing"/> after the previous one. After a rate limit, a challenge, a CAPTCHA or a
/// refusal, requests to IMDb are suppressed for this whole instance (every list and profile,
/// since IMDb limits the client, not the list) for the time the server asked, up to
/// <see cref="ImdbResponses.MaximumSuppression"/> (<see cref="ImdbResponses.Suppression"/>). In
/// that time an ordinary read may still return a cached complete snapshot; any read that needs
/// IMDb, every refresh among them, fails at once with the same code. Nothing ever waits for a
/// Retry-After: the read's deadline is the only bound on a read.
/// </para>
/// </summary>
public sealed class ImdbWatchlistSource : IImdbWatchlistSource
{
    /// <summary>How long a complete snapshot serves ordinary reads.</summary>
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DefaultSpacing = TimeSpan.FromMilliseconds(500);
    internal const int MaximumCached = 32;

    private readonly ConfiguredRssFetcher fetcher;
    private readonly ILogger<ImdbWatchlistSource>? logger;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset Expires, ImdbWatchlistSnapshot Snapshot)> cache = [];
    private DateTimeOffset lastRequest = DateTimeOffset.MinValue;
    private (DateTimeOffset Until, string Code)? suppressed;

    /// <summary>The least time between two requests to IMDb.</summary>
    internal TimeSpan Spacing { get; init; } = DefaultSpacing;
    /// <summary>The bound of one read, its wait for the gate included.</summary>
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(8);
    internal int CachedCount { get { gate.Wait(); try { return cache.Count; } finally { gate.Release(); } } }

    /// <param name="logger">Diagnostic events; the application's instance always has one.</param>
    /// <param name="clock">Cache expiry and suppression; the application's clock.</param>
    public ImdbWatchlistSource(ConfiguredRssFetcher fetcher, ILogger<ImdbWatchlistSource>? logger = null, TimeProvider? clock = null)
    {
        this.fetcher = fetcher;
        this.logger = logger;
        this.clock = clock ?? TimeProvider.System;
    }

    private static readonly Regex NextData = new("<script\\b(?=[^>]*\\bid\\s*=\\s*['\"]__NEXT_DATA__['\"])[^>]*>(.*?)</script\\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>
    {
        ["movies"] = "movie", ["short films"] = "short", ["games"] = "videoGame", ["mini series"] = "tvMiniSeries", ["shows"] = "tvSeries",
        ["episodes"] = "tvEpisode", ["tv movies"] = "tvMovie", ["tv specials"] = "tvSpecial", ["videos"] = "video"
    };

    public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false)
    {
        // Validate again at the network boundary; configuration is never an arbitrary URL.
        if (configuration.List != "watchlist" && !Regex.IsMatch(configuration.List, "^ls[0-9]{7,10}$") ||
            configuration.List == "watchlist" && (configuration.UserId is null || !Regex.IsMatch(configuration.UserId, "^(?:ur[0-9]{7,9}|p\\.[A-Za-z0-9_-]{8,64})$")) ||
            !Regex.IsMatch(configuration.Language, "^[a-z]{2}(?:-[a-z]{2})?$") || configuration.Types.Length == 0 ||
            configuration.Types.Any(t => t != "all" && !Types.ContainsKey(t))) throw new SimulationProblem(422, "imdb-watchlist-configuration-invalid");
        var key = JsonSerializer.Serialize(configuration);
        cancellation.ThrowIfCancellationRequested();
        // The deadline covers the wait for the gate as well as the read.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(Deadline);
        try { gate.Wait(deadline.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            Record("imdb-watchlist-timeout");
            Event(OperationalEvents.ImdbUnavailable, "imdb-watchlist-timeout", refresh, ("Page", 0), ("Status", 0), ("WafAction", "none"),
                ("ContentType", "none"), ("RetryAfterSeconds", -1L), ("SuppressedSeconds", 0L), ("SuppressionCapped", false));
            throw new SimulationProblem(408, "imdb-watchlist-timeout");
        }
        try { return ReadHeld(configuration, key, refresh, cancellation, deadline.Token); }
        finally { gate.Release(); }
    }

    private ImdbWatchlistSnapshot ReadHeld(ImdbWatchlistConfiguration configuration, string key, bool refresh, CancellationToken cancellation,
        CancellationToken deadline)
    {
        var now = clock.GetUtcNow();
        if (!refresh && cache.TryGetValue(key, out var cached) && cached.Expires > now) return cached.Snapshot;
        // A refresh, or an expired snapshot: nothing cached may answer from here on.
        cache.Remove(key);
        if (suppressed is { } held && held.Until > now)
        {
            Record(held.Code);
            Event(OperationalEvents.ImdbHeldBack, held.Code, refresh, ("RetryAfterSeconds", Seconds(held.Until - now)));
            throw new SimulationProblem(held.Code == ImdbOutcomes.RateLimited ? 429 : 502, held.Code);
        }
        var watch = Stopwatch.StartNew();
        int page = 0;
        ImdbResponseFacts? facts = null;
        try
        {
            var all = new HashSet<string>(StringComparer.Ordinal); var selected = new HashSet<string>(StringComparer.Ordinal); int? total = null;
            string path = configuration.List == "watchlist" ? "user/" + configuration.UserId + "/watchlist/" : "list/" + configuration.List + "/";
            for (page = 1; page <= 50; page++)
            {
                var uri = new Uri("https://www.imdb.com/" + path + "?view=detail&page=" + page);
                facts = null;
                var bytes = fetcher.FetchImdbPage(uri, configuration.Language, deadline, observed => facts = observed, Pace);
                var parsed = Parse(bytes);
                if (total is not null && total != parsed.Total) throw new SimulationProblem(422, "imdb-watchlist-changed-during-read");
                total = parsed.Total;
                if (total > 5000) throw new SimulationProblem(422, "imdb-watchlist-size-limit");
                foreach (var item in parsed.Items)
                {
                    if (!all.Add(item.Id)) throw new SimulationProblem(422, "imdb-watchlist-incomplete");
                    if (configuration.Types.Contains("all") || configuration.Types.Any(t => Types[t] == item.Type)) selected.Add(item.Id);
                }
                if (all.Count > total) throw new SimulationProblem(422, "imdb-watchlist-invalid-response");
                if (all.Count == total)
                {
                    var result = new ImdbWatchlistSnapshot(selected.ToFrozenSet(StringComparer.Ordinal));
                    if (cache.Count >= MaximumCached) cache.Clear();
                    cache[key] = (clock.GetUtcNow() + CacheLifetime, result);
                    suppressed = null;
                    Record("read");
                    logger.Write(OperationalEvents.ImdbRead, ("Pages", page), ("Items", all.Count), ("Refresh", refresh),
                        ("DurationMs", watch.ElapsedMilliseconds));
                    return result;
                }
                if (parsed.Items.Length == 0) throw new SimulationProblem(422, "imdb-watchlist-incomplete");
            }
            throw new SimulationProblem(422, "imdb-watchlist-size-limit");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            Failed("imdb-watchlist-timeout", refresh, page, facts);
            throw new SimulationProblem(408, "imdb-watchlist-timeout");
        }
        catch (SimulationProblem e) when (!e.Message.StartsWith("imdb-watchlist-", StringComparison.Ordinal))
        {
            Failed(ImdbOutcomes.Unavailable, refresh, page, facts);
            throw new SimulationProblem(502, ImdbOutcomes.Unavailable);
        }
        catch (SimulationProblem e)
        {
            Failed(e.Message, refresh, page, facts);
            throw;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or RegexMatchTimeoutException or DecoderFallbackException)
        {
            Failed("imdb-watchlist-invalid-response", refresh, page, facts);
            throw new SimulationProblem(422, "imdb-watchlist-invalid-response");
        }
    }

    private static long Seconds(TimeSpan value) => (long)Math.Ceiling(value.TotalSeconds);

    /// <summary>Waits, within the read's deadline, until the next request may be made. Called before every request, redirects included.</summary>
    private void Pace(CancellationToken cancellation)
    {
        var wait = lastRequest + Spacing - clock.GetUtcNow();
        if (wait > TimeSpan.Zero) Task.Delay(wait, cancellation).GetAwaiter().GetResult();
        lastRequest = clock.GetUtcNow();
    }

    /// <summary>Records a failed read, and suppresses further requests when the outcome asks for it.</summary>
    private void Failed(string code, bool refresh, int page, ImdbResponseFacts? facts)
    {
        var suppression = ImdbResponses.Suppression(code, facts?.RetryAfter);
        if (suppression is { } s) suppressed = (clock.GetUtcNow() + s.Duration, code);
        Record(code);
        Event(OperationalEvents.ImdbUnavailable, code, refresh, ("Page", page), ("Status", facts?.Status ?? 0), ("WafAction", facts?.WafAction ?? "none"),
            ("ContentType", facts?.ContentType ?? "none"), ("RetryAfterSeconds", facts?.RetryAfter is { } r ? Seconds(r) : -1),
            ("SuppressedSeconds", suppression is { } applied ? Seconds(applied.Duration) : 0), ("SuppressionCapped", suppression?.Capped == true));
    }

    private void Event(OperationalEvent e, string code, bool refresh, params (string, object?)[] more) =>
        logger.Write(e, [("ReasonCode", code), ("Refresh", refresh), .. more]);

    private static void Record(string outcome) =>
        OperationalTelemetry.ImdbReads.Add(1, OperationalTelemetry.Tag("flexget.imdb.outcome", outcome));

    internal static (int Total, (string Id, string Type)[] Items) Parse(byte[] html)
    {
        if (html.Length > ConfiguredRssFetcher.MaximumBytes) throw new SimulationProblem(422, "imdb-watchlist-size-limit");
        var text = new UTF8Encoding(false, true).GetString(html);
        // A challenge interstitial served with a success status is still a challenge, whatever else the page holds.
        if (text.Contains(ImdbResponses.ChallengeMarker, StringComparison.Ordinal)) throw new SimulationProblem(502, ImdbOutcomes.AccessChallenge);
        if (!text.Contains(ImdbResponses.PageMarker, StringComparison.Ordinal)) throw new SimulationProblem(422, ImdbOutcomes.UnexpectedPage);
        var scripts = NextData.Matches(text);
        if (scripts.Count != 1) throw new SimulationProblem(422, "imdb-watchlist-invalid-response");
        using var json = JsonDocument.Parse(scripts[0].Groups[1].Value, new JsonDocumentOptions { MaxDepth = 64 });
        var page = json.RootElement.GetProperty("props").GetProperty("pageProps");
        var search = page.GetProperty("mainColumnData").GetProperty("advancedTitleSearch");
        int total = search.TryGetProperty("total", out var count) ? count.GetInt32() : page.GetProperty("totalItems").GetInt32();
        if (total < 0 || total > 5000) throw new SimulationProblem(422, "imdb-watchlist-size-limit");
        var edges = search.GetProperty("edges");
        if (edges.GetArrayLength() > 500) throw new SimulationProblem(422, "imdb-watchlist-size-limit");
        var result = edges.EnumerateArray().Select(edge => {
            var title = edge.GetProperty("node").GetProperty("title");
            string id = title.GetProperty("id").GetString()!;
            if (id is null || !MovieMetadata.ValidId("imdb_id", id)) throw new SimulationProblem(422, "imdb-watchlist-invalid-response");
            string type = title.GetProperty("titleType").GetProperty("id").GetString()!;
            if (type is null || type.Length is 0 or > 64) throw new SimulationProblem(422, "imdb-watchlist-invalid-response");
            return (id, type);
        }).ToArray();
        return (total, result);
    }
}
