# Series metadata identities and artwork

The investigation below records the initial M9.1 resolver. Its cache-only approach
is superseded for authenticated UI/API users by [M9.3 persistent metadata management](persistent-tmdb-metadata.md).
Saved owner-specific associations, manual selection and refresh now use native storage.
The earlier cache invalidation endpoint clears only the low-level volatile cache;
use the metadata manager to refresh/change/clear a persisted association.

This resolver is presentation only. Release parsing, configured-series identity,
subscriptions, acceptance, ranking and execution do not consult TMDb metadata.
The existing series pipeline must identify the imported series before simulation
requests artwork. Hidden-title reports and execution captures perform no series
artwork lookup. No imported SQLite database is modified.

## Matching and imported identity hints

`SeriesMetadataNames.Normalize` uses Unicode Form KC, invariant case and Unicode
letters/digits. Punctuation, apostrophes, colons, separators and whitespace do not
affect equality. Accents remain meaningful. There is no edit distance, prefix
stripping, popularity ranking, poster-presence tie-breaker or first-result rule.
Both TMDb `name` and `original_name` are compared.

The canonical imported name is searched first. If it has no match, up to three
distinct imported alternate names are fallback search terms. Every accepted result
set must be complete and have a single distinct TV ID; the same TV ID repeated
on different pages is counted once, retaining an available validated poster path. At most three pages per search and twelve
requests per resolution are allowed under the existing three-second lookup
timeout. Incomplete sets return `provider_error`; multiple matching IDs return
`ambiguous_match`. Ambiguous canonical searches are never resolved by choosing
the first alternate or the only result with a poster.

When optional `trakt_show_search_results` and `trakt_shows` caches are present,
the reader can obtain a TMDb ID, title and year through the named lookup term.
The cached title must normalize to the canonical/imported alternate names and
there must be one consistent ID/title/year. TMDb `/tv/{id}` must independently
confirm the ID, title and first-air year before the mapping is retained. Missing
or unsupported cache schemas are ignored. This is metadata evidence, not a new
release-identification pipeline and not a Trakt network integration.

## Explicit artwork-only aliases

If imported metadata cannot safely distinguish remakes or unrelated same-name
shows, configure `FLEXGET_SERIES_METADATA_ALIASES` in private backend settings.
This JSON object maps an imported canonical name to a positive TMDb TV ID, its
expected TMDb title and first-air year. There are no built-in exceptions or poster
URLs. Each mapping is checked against `/tv/{id}`; a mismatch returns no artwork.

For example, **after verifying which show belongs to your library** (the names, IDs and
years below are placeholders):

```dotenv
FLEXGET_SERIES_METADATA_ALIASES='{"Quiver":{"tmdbId":1001,"title":"Quiver","year":2012},"Paleline":{"tmdbId":1002,"title":"Paleline","year":2015}}'
```

Inspect the matching TV page on TMDb (`https://www.themoviedb.org/tv/<id>`), including
its title and year, before adding a mapping. When two shows share a name, a library of
the 2023 show must not use the mapping of the 2015 one. An explicit mapping can also
cover punctuation differences, such as ID, title `Nightwatch: Risen Again` and year
when the import lacks a usable cached identifier. For other title differences, use an
actual imported alternate name or a verified ID/title/year mapping; do not infer an
association merely from similar words.

Aliases are limited to 64 entries and 16 KiB, apply only to metadata/artwork, and
are passed only to the API container. Invalid configuration fails closed with a
fixed diagnostic. They do not rename library series or alter RSS decisions.
Recreate the API container after changing an environment setting. Explicit aliases
take precedence over imported metadata hints. TMDb authentication remains shared:
`FLEXGET_TMDB_READ_TOKEN` first, otherwise `FLEXGET_TMDB_API_KEY`.

## Cache, invalidation and performance

Verified identities are cached **only in memory**. Native databases contain execution,
authorization and recovery state; optional presentation metadata does not justify
coupling a new persistent table or migration to them. There is no new database,
background worker or metadata service registration.

The existing artwork resolver now retains verified TV IDs, resolution statuses and
expiry times, not only poster paths. Cache keys include an opaque source fingerprint
(canonical imported database path, file timestamps and size), stable imported series
row ID, names and alias/evidence settings. Uploaded/replaced sources, changed names,
changed aliases and different installations/databases cannot accidentally share a
mapping. These source fingerprints and paths are never sent to TMDb or public APIs.

The shared cache holds at most 512 entries. Verified IDs last up to 24 hours; posters
last one hour. Subsequent poster refreshes use `/tv/{id}` and verify that the ID and
expected title still agree. Missing posters, negative results and provider failures
expire after five minutes. Failed or ambiguous results never create verified IDs.
Restart clears the cache, and a fresh search/verification is then required.

The Series page uses four concurrent lookups within its six-second enrichment
budget, with at most twenty rows allowed to acquire metadata from the network.
Already-cached artwork can be displayed for later rows on larger pages. Per-key
gates coalesce duplicate requests; the global cache lock is never held during
network access. Unrelated lookups proceed independently. Simulation coalesces
repeated releases by the already-resolved imported series ID. Existing fixed-origin,
no-redirect, header/body-size, cancellation and timeout restrictions remain intact.

Use **Refresh artwork** in series details to invalidate a mapping and refresh the
current list/details without changing filters. The underlying endpoint is:

```text
POST /api/series/{id}/artwork/invalidate
```

It requires the existing authenticated session and CSRF token. It returns 204 for
an existing series, 404 for a missing one, 400 for failed CSRF validation, and 401
for an anonymous request. It changes only this process's metadata cache, performs
no provider request itself and never writes imported/native databases. If an
explicit alias or imported hint is wrong, correct/remove the alias or replace the
imported source; invalidation does not rewrite external metadata evidence.

## Diagnostics

Series reads add `artwork_status`; simulation entries can include `artworkStatus`
when artwork is evaluated. The UI displays the status in existing details. Normal
page loading does not log individual failures or raw responses.

| Status | Meaning |
| --- | --- |
| `missing_credentials` | Neither optional TMDb credential is configured. |
| `no_match` | No verified normalized title/identity match. |
| `ambiguous_match` | Multiple matching TV identities. |
| `missing_poster` | TV ID verified, but no safe poster path exists. |
| `provider_error` | Invalid configuration, failed provider, invalid or incomplete response. |
| `timeout` | Lookup timed out or the page acquisition budget was exhausted. |
| `cached_identity` | A retained verified TV identity was reused. |
| `identity_resolved` | A new TV identity was verified. |

Public diagnostics contain no source paths, credentials, provider error bodies,
private RSS URLs or cache keys. Poster URLs remain restricted to the existing
TMDb image CDN. Metadata diagnostics never change engine reasons or traces.
