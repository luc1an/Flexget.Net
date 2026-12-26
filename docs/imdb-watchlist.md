# IMDb watchlist matching

Movie RSS tasks can use a public IMDb watchlist or custom IMDb list as an accepting
rule. This implements the `crossmatch.from.imdb_watchlist` workflow documented in
[FlexGet crossmatch](https://flexget.com/Plugins/crossmatch). IMDb watchlist is an
**input** plugin, not a managed-list provider; use `crossmatch`, not `list_match`,
for this direct integration.

Add this to your movie task, retaining its existing RSS and Transmission settings:

```yaml
imdb_lookup: yes
seen_movies: strict
quality: 720p+
crossmatch:
  from:
    - imdb_watchlist:
        user_id: ur1234567  # Replace with your IMDb profile ID
        list: watchlist
        type: movies
  fields: [imdb_id]
  action: accept
```

Your watchlist must be public. Both legacy `ur` IDs and opaque `p.` profile IDs from current IMDb watchlist URLs are accepted. There is no IMDb login, password, cookie or TMDb
credential in the watchlist configuration. For a public custom list use
`list: ls123456789`; `user_id` can then be omitted. The supported optional source
settings are `force_language` (default `en-us`), `type` (a string or a list of
FlexGet IMDb content types, default `all`) and `strip_dates`. Dates do not affect
ID-based matching. Watchlist and custom-list membership are supported; ratings,
check-ins, standalone IMDb-input tasks and managed `movie_list` synchronization
are not implemented by this feature.

RSS movie identity is extracted from IMDb links or ID fields first. If the RSS
has only release names, configure `FLEXGET_TMDB_READ_TOKEN` as described in
[movie metadata setup](movie-metadata.md). `imdb_lookup: no` disables title lookup;
feed-supplied IDs still work. A watchlist itself does not require a TMDb token.
Titles and years are never used as a substitute for an exact IMDb ID match.

The supported `crossmatch` subset has up to four IMDb sources, `fields: [imdb_id]`, exact
case-sensitive matching, and `action: accept` or `action: reject`. `exact: no`,
other fields and non-IMDb sources are reported as
unsupported. Quality/seen/retry checks run before watchlist acceptance; strict
movie duplicate and content checks can still reject an accepted match. Nonmatches
remain undecided. No IMDb list entry is removed or changed after a download.

Simulation explicitly reads the configured public IMDb list and never submits
media. Results show matched/not-matched/missing-ID/unavailable membership plus
fixed decision reasons. URLs, profile/list IDs and individual watched IMDb IDs are
withheld from reports. The provider reads only validated IMDb HTTPS paths, uses
bounded pages, public-address validation, no cookies or proxy, and refuses
cross-origin redirects. It does not execute scripts or bypass CAPTCHA/WAF pages.

The adapter follows the upstream
[IMDb watchlist page structure](https://github.com/Flexget/Flexget/blob/develop/flexget/components/imdb/imdb_watchlist.py),
using the page's `__NEXT_DATA__` JSON and checking pagination completeness. An
explicitly empty list is valid. Private lists, blocked pages, changed or malformed
responses, repeated/incomplete pages, timeouts and limits produce a blocker, never
an empty successful snapshot. Lists are bounded to 5,000 items and 50 pages, with
an eight-second fetch budget per source and a ten-second combined budget. Sources are combined by union: an ID present in either list can match. Every source must load completely before matching proceeds. Simulation's total deadline is 20 seconds for
captured RSS and 30 seconds for a configured-feed run.

## Requests, caching and refresh

IMDb requests send ordinary content negotiation (`Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8`,
`Accept-Language` from `force_language` with its primary language at a lower weight), an honest
`FlexGet.NET/<version>` user agent, and offer HTTP/2 with HTTP/1.1 as the fallback. Nothing
imitates a browser: no browser user agent, no `sec-*` client hints, no cookies, no fingerprint,
and no challenge or CAPTCHA is ever solved. These details apply to IMDb only; tracker and feed
requests are unchanged (HTTP/1.1, `FlexGet.NET/preview`).

Requests to IMDb are spaced by at least 0.5 s, a followed redirect included, within each read's
eight-second budget. One read runs at a time per API process; a read waits its turn on a gate
that honors cancellation, and its eight-second budget starts before the wait, so a waiting caller
is never held beyond it (`imdb-watchlist-timeout`). The cache, pacing and suppression state is
only changed by the read holding the gate.

Complete snapshots are cached privately in memory for 30 minutes (up to 32 source
configurations) and serve **ordinary reads** only: previews and simulations. A **refresh**
always reads IMDb: it removes the cached snapshot first, so a failed refresh leaves nothing to
fall back to, and its result replaces the cache. Refreshes happen at confirmation (before the
first eligible entry; later checks of the same execution reuse it) and when a scheduled run
captures its plan. The full ID set is part of the execution fingerprint: a membership change
since the preview invalidates the plan (`execution-sources-changed`) before any acquisition or
submission. Failed, incomplete, unreadable or held-back reads are never cached and never become
an empty list; a movie that needs the list stays undecided. Restarting the API clears the cache. Imported FlexGet history is never written.

## Diagnostics

Each response is classified before it is read, most specific first:

| Code | When |
| --- | --- |
| `imdb-watchlist-captcha` | `x-amzn-waf-action: captcha` |
| `imdb-watchlist-access-challenge` | `x-amzn-waf-action: challenge`, HTTP 202, or a challenge page (`window.gokuProps`) served with any status: in a success page wherever it is, in an error response within the first 64 KiB of its body |
| `imdb-watchlist-forbidden` | HTTP 403, `x-amzn-waf-action: block` or an unknown WAF action |
| `imdb-watchlist-not-found` | HTTP 404 or 410: the list does not exist or is not public |
| `imdb-watchlist-rate-limited` | HTTP 429 |
| `imdb-watchlist-unavailable` | any other error, connection failure or refused address |
| `imdb-watchlist-unexpected-page` | a success response that is not a list page (no `__NEXT_DATA__`) |
| `imdb-watchlist-invalid-response`, `-incomplete`, `-changed-during-read`, `-size-limit`, `-timeout` | as before |

After a rate limit, challenge, CAPTCHA or refusal, requests to IMDb are **suppressed** for as long
as the server's `Retry-After` asks (delay seconds or an HTTP date), up to **24 hours**; without a
usable `Retry-After`, for 1 minute after a rate limit and 5 minutes after the others. A server
error is suppressed only when it gives a `Retry-After`. Edge cases: a date in the past or zero
gives a floor of 10 s (rate limit) or 30 s (the others); a value longer than 24 hours is applied
as 24 hours and the event says it was capped; a value the platform cannot parse is ignored, so
the default applies; values are read up to one year. Suppression is not waiting: no read ever
waits for it, so execution deadlines and cancellation are unchanged. Restarting the API ends it.

Suppression covers the whole API process, every list and profile alike, since IMDb limits the
client and not the list. While it lasts, an ordinary read may still return a complete cached
snapshot; any read that needs IMDb, every refresh among them, fails at once with the code that
caused it. A refresh removes the snapshot first, so after a suppressed refresh no snapshot of
that list remains. The cache holds at most 32 list configurations.

Simulations show an "IMDb list" alert with what the code
means; execution previews show the same explanation as the reason of each undecided movie.

Events `Imdb.ListRead`, `Imdb.ListUnavailable` (code, page number, HTTP status, WAF action,
content type, the server's Retry-After, the suppression applied and whether it was capped) and
`Imdb.ListHeldBack` (a suppressed read and the seconds that remain) appear in the log files and on the Logs page
(component `imdb`); the metric `flexget.imdb.reads` counts reads by outcome. No response body,
profile or list identifier, cookie, credential, address or list entry is recorded.

A challenge is not an empty or necessarily private list, and repeating the read does not bypass
it. Whether IMDb challenges a given installation depends on IMDb; these changes do not claim to
avoid it.
