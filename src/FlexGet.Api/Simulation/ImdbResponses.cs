using System.Net.Http.Headers;
using System.Text;

namespace FlexGet.Api.Simulation;

/// <summary>The stable diagnostic codes of an IMDb list read. None names a list, a user or an address.</summary>
internal static class ImdbOutcomes
{
    internal const string AccessChallenge = "imdb-watchlist-access-challenge", Captcha = "imdb-watchlist-captcha",
        Forbidden = "imdb-watchlist-forbidden", NotFound = "imdb-watchlist-not-found", RateLimited = "imdb-watchlist-rate-limited",
        UnexpectedPage = "imdb-watchlist-unexpected-page", Unavailable = "imdb-watchlist-unavailable";
}

/// <summary>
/// What a response said about itself, reduced to a fixed vocabulary: never its body, its address,
/// its cookies or the list it belongs to.
/// </summary>
/// <param name="WafAction">challenge, captcha, block, other, or null without the header.</param>
/// <param name="ContentType">html, json, other or none.</param>
/// <param name="RetryAfter">The server's Retry-After as it asked, before any bound; null when absent or unreadable.</param>
/// <param name="ChallengeMarker">The body of an error response held a challenge page marker.</param>
internal sealed record ImdbResponseFacts(int Status, string? WafAction, string ContentType, TimeSpan? RetryAfter, bool ChallengeMarker = false);

/// <summary>
/// Classifies an IMDb response (docs/imdb-watchlist.md). Precedence, most specific first: a
/// CAPTCHA, an access challenge (the WAF header, HTTP 202, or a challenge page marker in the
/// body, whatever the status), forbidden, missing list, rate limiting, other service failure.
/// Classification only reports: nothing is solved, retried or bypassed.
/// </summary>
internal static class ImdbResponses
{
    internal const string ChallengeMarker = "window.gokuProps";
    internal const string PageMarker = "__NEXT_DATA__";

    /// <summary>How much of an error response body is inspected for a challenge marker, at most.</summary>
    internal const int ErrorBodyInspection = 64 * 1024;

    /// <summary>
    /// The longest suppression honored for a server's Retry-After. A longer request is honored for
    /// this long and reported as capped; a restart of the API ends any suppression.
    /// </summary>
    internal static readonly TimeSpan MaximumSuppression = TimeSpan.FromHours(24);

    /// <summary>The suppression applied when the server gives no usable Retry-After.</summary>
    internal static readonly TimeSpan DefaultRateLimit = TimeSpan.FromMinutes(1), DefaultRefusal = TimeSpan.FromMinutes(5);

    internal static ImdbResponseFacts Facts(HttpResponseMessage response, DateTimeOffset now, bool challengeMarker = false) => new((int)response.StatusCode,
        response.Headers.TryGetValues("x-amzn-waf-action", out var values) ? Action(values.FirstOrDefault()) : null,
        response.Content.Headers.ContentType?.MediaType switch
        {
            null => "none",
            "text/html" or "application/xhtml+xml" => "html",
            "application/json" => "json",
            _ => "other"
        }, RetryAfter(response.Headers.RetryAfter, now), challengeMarker);

    private static string Action(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "challenge" => "challenge", "captcha" => "captcha", "block" => "block", _ => "other"
    };

    /// <summary>
    /// The server's Retry-After: delay seconds or an HTTP date. A date in the past is zero. A value
    /// the platform cannot parse is ignored (null), so the default for the outcome applies. Values
    /// beyond a year are read as a year; <see cref="Suppression"/> bounds what is applied.
    /// </summary>
    internal static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        var delay = header?.Delta ?? (header?.Date is { } date ? date - now : null);
        return delay is null ? null : delay < TimeSpan.Zero ? TimeSpan.Zero : delay > TimeSpan.FromDays(365) ? TimeSpan.FromDays(365) : delay;
    }

    /// <summary>
    /// Whether the bounded start of an error body holds a challenge page marker. It reads at most
    /// <see cref="ErrorBodyInspection"/> bytes, honors cancellation, and keeps nothing it read.
    /// </summary>
    internal static bool InspectErrorBody(HttpResponseMessage response, CancellationToken cancellation)
    {
        using var body = response.Content.ReadAsStream(cancellation);
        var buffer = new byte[ErrorBodyInspection];
        int total = 0, read;
        while (total < buffer.Length && (read = body.ReadAsync(buffer.AsMemory(total), cancellation).AsTask().GetAwaiter().GetResult()) > 0) total += read;
        return Encoding.UTF8.GetString(buffer, 0, total).Contains(ChallengeMarker, StringComparison.Ordinal);
    }

    /// <summary>Whether a response's body must be inspected before it can be classified.</summary>
    internal static bool NeedsBody(ImdbResponseFacts facts) =>
        facts.Status is not (>= 200 and < 400) && facts.WafAction is not ("captcha" or "challenge") && facts.Status != 202;

    /// <summary>The code of a response that must not be read as a list page, or null when it may be.</summary>
    internal static string? Classify(ImdbResponseFacts facts, bool challengeInBody = false)
    {
        if (facts.WafAction == "captcha") return ImdbOutcomes.Captcha;
        if (facts.WafAction == "challenge" || facts.Status == 202 || challengeInBody || facts.ChallengeMarker) return ImdbOutcomes.AccessChallenge;
        if (facts.WafAction is "block" or "other" || facts.Status == 403) return ImdbOutcomes.Forbidden;
        if (facts.Status is 404 or 410) return ImdbOutcomes.NotFound;
        if (facts.Status == 429) return ImdbOutcomes.RateLimited;
        // Redirects are followed, or refused, by the fetcher's own rules.
        if (facts.Status is >= 300 and < 400) return null;
        return facts.Status is >= 200 and < 300 ? null : ImdbOutcomes.Unavailable;
    }

    /// <summary>
    /// How long further IMDb requests are suppressed after an outcome, and whether the server's
    /// own Retry-After was cut to <see cref="MaximumSuppression"/>. The server's value is honored
    /// as asked, above a small floor; without one, the default of the outcome applies. Nothing for
    /// a missing list or an unreadable page, nor for a server error that gave no Retry-After.
    /// Suppression is not waiting: no read ever waits for it.
    /// </summary>
    internal static (TimeSpan Duration, bool Capped)? Suppression(string code, TimeSpan? retryAfter)
    {
        (TimeSpan, bool) Bound(TimeSpan fallback, TimeSpan floor)
        {
            var asked = retryAfter ?? fallback;
            return asked > MaximumSuppression ? (MaximumSuppression, true) : (asked < floor ? floor : asked, false);
        }
        return code switch
        {
            ImdbOutcomes.RateLimited => Bound(DefaultRateLimit, TimeSpan.FromSeconds(10)),
            ImdbOutcomes.AccessChallenge or ImdbOutcomes.Captcha or ImdbOutcomes.Forbidden => Bound(DefaultRefusal, TimeSpan.FromSeconds(30)),
            ImdbOutcomes.Unavailable when retryAfter is not null => Bound(TimeSpan.Zero, TimeSpan.FromSeconds(5)),
            _ => null
        };
    }
}
