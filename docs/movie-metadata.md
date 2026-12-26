# Movie metadata for strict duplicate checks

Movie tasks with `seen_movies` enrich identity before reading imported seen history
and before the native strict filter runs. The same path serves RSS simulation,
execution preview and the checks repeated before a confirmed submission.

The adapter first uses valid `imdb_id`, `tmdb_id` and `trakt_movie_id` RSS fields.
It also extracts a single IMDb title link from the entry title, description, GUID
or URL. Conflicting IMDb identifiers are not resolved by guessing. Arbitrary numeric
strings in a description are never interpreted as TMDb or Trakt IDs.

When no valid ID is present, a title and year recognized by the existing release
name parser can be looked up using TMDb. Configure the server with:

```dotenv
FLEXGET_TMDB_READ_TOKEN=
FLEXGET_TMDB_API_KEY=
```

Set either value privately in the ignored `.env`. A nonblank read token takes
precedence and uses Bearer authentication; otherwise a nonblank API key uses the
TMDb v3 `api_key` query parameter. An invalid selected credential never falls
through to the other credential. Neither variable is required. Without both,
feed identity extraction still works and title lookups report
`movie-metadata:lookup-not-configured`.

Compose passes both optional variables only to the API container. Recreate it after
changing them: `docker compose up -d --no-deps --force-recreate flexget-api`.
Credentials are selected by the shared backend transport for movie identity,
movie artwork and series artwork. They never enter poster URLs, public responses
or browser requests. Keep them out of tracked files, logs and copied configuration.
See [Docker configuration and local Python key extraction](container-deployment.md#optional-tmdb-credentials).

The provider uses TMDb's documented [search workflow](https://developer.themoviedb.org/docs/search-and-query-for-details)
and [application authentication](https://developer.themoviedb.org/docs/authentication-application).
Only a unique exact normalized title (or original title) and release year is used.
The provider then reads external IDs to carry both TMDb and IMDb identity into the
legacy duplicate check. This is conservative title matching, not full Python movie
plugin parity. No Trakt lookup or IMDb scraping is performed.

With either credential configured, explicit simulation of captured XML can also query
TMDb. Only the parsed movie title and year leave the server, sent to the fixed
HTTPS TMDb API host. Feed URLs, tracker passkeys, RPC credentials and copied
history are not sent. Network requests have no redirects, proxy or cookie support,
response size limits and timeouts. A run deduplicates repeated title/year requests,
with at most twenty unique lookups and a six-second lookup budget.

The result trace records fixed statuses such as `feed-id`, `tmdb-match`,
`lookup-not-configured`, `lookup-no-match`, `lookup-ambiguous`, `lookup-unavailable`,
`lookup-timeout` and `id-conflict`. Movie IDs and provider response bodies are not
included in public simulation results or logs. Ambiguity, errors or absent metadata
never supply a guessed ID or bypass strict matching. A remaining
`state-MovieIdMissing` rejection means no usable identifier reached that filter;
it does not mean the movie was already downloaded.

The offline decision preview never performs the lookup. It is a pure analysis of captured
input, without network or database access, so `imdb_lookup` is executed by the simulation
and execution adapter. The adapter reads the feed identifiers, performs the TMDb lookup
described above and hands the acquired or feed-supplied identifiers back, keyed by entry. The preview
consumes them per entry. Without that evidence it cannot evaluate the plugin, so
`imdb_lookup: true` is reported as the blocking issue
`imdb_lookup:unsupported-plugin-configuration` and the capability is reported as unsupported
for offline decisions. Only valid, nonconflicting evidence for an actual candidate
counts: empty results, invalid identifiers and unrelated entry keys do not establish
support. One usable candidate is sufficient for the task capability; unresolved
candidates still receive their own strict missing-ID rejection. With
`imdb_lookup: false` no lookup is performed and the capability remains supported.

Identifier syntax is validated before use. IMDb requires `tt` followed by seven to
ten digits; TMDb and Trakt require one to eighteen digits with a nonzero first
digit. Whitespace, including a final newline, is invalid and is never normalized.
RSS extraction preserves the supplied text for these identifier fields, including
`other_fields` mappings, rather than applying ordinary feed-text trimming.
This malformed-ID policy is stricter than Python FlexGet 3.22.6's `seen_movies`
field-presence check; valid-ID reference fixtures do not establish malformed-ID or
full movie-lookup runtime parity.
Malformed entry fields are dropped; malformed adapter evidence for a candidate
invalidates the preview input. Valid entry fields survive empty or partial adapter
results, and nonconflicting fields are merged. Conflicting values for the same
provider remove the candidate's movie IDs and explicitly block it with
`conflicting-movie-identifiers`; adapter-detected feed conflicts follow the same
rule. An unsuccessful lookup alone is not a conflict. Entry ordinals remain scoped
to their own candidates.

Valid syntax is not external verification. Feed fields and extracted links are
feed assertions. A `tmdb-match` lookup supplies the IMDb/TMDb relationship returned
by that TMDb movie's external-ID response. Identifiers from different providers
are otherwise independent assertions: appearing together does not prove they refer
to the same movie. Existing feed IDs skip title lookup, so cross-provider feed
contradictions cannot generally be detected. Known conflicts fail closed; no provider
mapping or movie alias database is maintained.

Movie simulation reports show parsed title/year, metadata lookup status and the
actual movie duplicate-check outcome. Series subscriptions, episode ranking and
series upgrade metrics do not apply to these reports. `checked-no-match` means
the supported strict history stage ran and found no matching imported movie ID;
it does not prove that no copy exists on disk. An entry with no state-changing
filter result reports `no-accepting-rule`, rather than the initial input marker
`captured-metadata`. Identifying a movie and passing a duplicate check do not
implicitly accept it; a configured supported accepting rule must still do that.

Enriched IDs participate in simulation identity and execution source checks, so
changed lookup results invalidate a previously prepared execution. Native movie
receipts reserve every valid identifier from the final adapter evidence, plus the
torrent hash, in one transaction. These are independent protection keys, not new
provider mappings. Any conflicting reservation rolls back the complete attempted
key set. Definite pre-submission failures release all keys owned by that attempt;
uncertain outcomes retain every key, including across restart. Read-only reconciliation
never resubmits an absent torrent. Successful/already-present receipts retain their
reservations and persist the full identifier set for idempotent native-state replay.
The existing provider-specific durable key format and canonical episode keys are
unchanged, so older single-provider reservations still conflict with that provider
in a new multi-key attempt. An old receipt cannot recover identifiers it never stored.
This does not merge different identifier types if no common identifier is available.
Imported SQLite remains read-only and movie enrichment
never submits media. Other unsupported task plugins and destination restrictions
still apply.

TMDb metadata is provided by [The Movie Database](https://www.themoviedb.org/).
This product uses the TMDB API but is not endorsed or certified by TMDB.

## Media presentation after 0.10.0-preview

Series artwork is described in [series metadata and artwork](series-metadata-artwork.md).

Series normalization, imported provider-ID verification, artwork-only aliases, cache invalidation and diagnostics are documented separately in [series metadata artwork](series-metadata-artwork.md). These do not participate in movie or series decision rules.

[M9.3 persistent associations](persistent-tmdb-metadata.md) add user-selected movie presentation metadata. These saved IDs never replace RSS movie identity fields or participate in strict duplicate/acceptance rules.
