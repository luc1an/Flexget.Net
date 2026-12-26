# RSS simulation with active source copies

This feature provides authenticated read-only decisions, not live task execution
or full T2 compatibility. The UI uses its existing React/MUI shell and the existing
mounted/uploaded source selector. No additional import directory is needed.

## UI workflow

1. Check **Settings → source files**. Keep using the copied `config.yml` and
   `db-config.sqlite` mount, or activate a validated copied pair using the existing
   container upload controls. Settings reports basic source availability; individual
   rule compatibility and relevant history completeness are checked on each run.
2. Open **Tasks → Simulate RSS** for a discovered task. Paste captured RSS/Atom XML
   or load an XML file. The browser sends its bytes; the server never fetches its URL.
3. Optionally supply a fixed UTC time, for example `2026-10-26T12:00:00Z`, to make
   repeated comparisons reproducible. Run or cancel the simulation.
4. Inspect accepted/rejected/undecided counts, entry reasons, evidence status,
   unsupported rules and diagnostic traces. Accepted means an offline decision;
   it does not mean a download occurred.
5. Open **History → Captured RSS simulations** to revisit a report. Dashboard shows
   the latest simulation separately from actual execution statistics. Refresh either
   view after another run. Logs' **Simulation** filter shows fixed lifecycle events.

UI reports always request actual RSS titles and parsed series names. The title
checkbox has been removed. URLs, configuration values and legacy row identifiers
remain withheld. API clients that omit `showTitles` still get redacted reports. `Entry N` refers to the submitted RSS order;
`Tn` refers to task discovery order in that source generation. Canonical episode
and quality metadata are included only for a supported configuration. Do not infer
metadata from an unsupported series declaration. Raw captured XML remains in the
dialog only until it is closed; it is not stored in browser storage or server history.

## API contract

### Explicit configured-feed input

The same authenticated `POST /api/simulation/run` accepts
`{"task":"configured-task-name","rssXml":"","fetchConfiguredRss":true,"showTitles":true}`.
The browser supplies no URL or credentials. The server expands the active task's
templates and validates its existing RSS options, then reads either scalar `rss` or
`rss.url` plus optional `username`/`password` from that configuration. XML and
configured-feed input are mutually exclusive. Unsupported RSS configuration fails
before any request. Captured input remains the default API behavior when the flag
is omitted; the UI defaults to the configured feed and always sends `showTitles=true`.

`inputSource=captured|configured` and fixed traces distinguish report provenance;
the input kind participates in the opaque report ID. Both paths use the same parser,
read-only history and decision engine. `effectsEnabled=false` refers to media/task
effects: the configured-input option deliberately permits this one feed-read request.
No task execution, automatic polling, media/enclosure fetching or learning occurs.

The feed request uses its configured HTTP/HTTPS protocol on standard ports 80/443.
HTTP is unencrypted, including any configured feed authentication; prefer HTTPS
when supported by the feed provider. No implicit protocol rewrite is performed.
URL user information, fragments, alternate ports and non-HTTP schemes are rejected.
Configuration values, feed URLs/passkeys, credentials, response error bodies and
exception details are never returned or logged. Existing HTTPS certificate validation
is retained. Basic authentication, when configured, goes only to the original feed
origin and are permanently removed on an origin change. Cookies and environment
proxies are disabled. Up to five HTTP 301/302/303/307/308 redirects are followed;
every destination is validated and DNS-pinned, and HTTPS-to-HTTP redirects are rejected.

All DNS results must be public routable addresses. Loopback, private, link-local,
reserved, multicast, documentation, mapped-private and special transition ranges
are denied; mixed public/private DNS answers are rejected as a whole. The connection
uses only the validated address snapshot while TLS validates the original host,
preventing a second DNS lookup/rebinding. There is no arbitrary-URL request API.

Limits: one run globally; feed fetch deadline 10 seconds; validated configured-input
request execution deadline 20 seconds; connection timeout 3 seconds; headers 32 KiB;
decoded body 1 MiB; the existing XML/item/history/report limits still apply. Declared
and streamed oversized responses fail safely, including decompressed streams.
Cancellation reaches DNS, connection and body reads. The selected source lease is
held on one worker thread across fetch and evaluation; source consistency and SQLite
read-only checks remain in place.

Fixed errors include `configured-rss-unavailable`, `configured-rss-url-not-supported`,
`configured-rss-address-not-allowed`, `configured-rss-redirect-not-supported`,
`configured-rss-size-limit` and `configured-rss-request-failed` (502). Unsupported,
missing-location, excessive or HTTPS-to-HTTP redirects require a configuration update
to the final HTTPS feed URL or captured XML. A manual
GET can update the feed provider's access statistics; it does not modify local state.

All routes require the existing Identity session. Responses use `Cache-Control:
no-store`. POST requires the current `X-CSRF-TOKEN` header obtained from
`GET /api/auth/csrf`. No credentials or inputs go in a URL.

```http
POST /api/simulation/run
Content-Type: application/json
X-CSRF-TOKEN: <current session token>

{"task":"configured-task-name","rssXml":"<rss>...</rss>","simulationTime":"2026-10-26T12:00:00Z"}
```

`simulationTime` is optional; supplied values require an explicit timezone offset.
Unknown properties and malformed JSON/XML are rejected. Unsupported task rules are
reported as undecided rather than discarded or replaced by a simplified task.

The response contains `simulationId`, opaque `task`, `mode=simulation`,
`effectsEnabled=false`, `simulationTime`, opaque `sourceGeneration`,
`status=completed|partial`, `summary={accepted,rejected,undecided}`, `entries`,
`unsupportedRules`, `nonDurable=true` and the default `privacy` policy identifier.
Each entry contains `id`, redacted `title`, optional canonical `episode`/`quality`,
opaque `series`, optional `downloadedReleases`, `decision`, fixed-code `reason`,
bounded `trace`, `unsupportedRules`, `sourceVerified` and `provisional`.
`sourceVerified` identifies a decision within the previously verified native subset,
not ORM/runtime parity or proof that the entire original task is supported.

- `GET /api/simulation/runs`: owner-scoped summaries, mode/effects/retention metadata.
- `GET /api/simulation/runs/{id}`: owner-scoped redacted report; 404 after eviction,
  restart, or for another owner. Native `/api/management/history` stays a separate,
  explicitly unavailable execution dataset. Legacy downloads are another dataset.
- Common errors: 400 invalid request/XML/time or CSRF; 401 anonymous; 404 unknown
  configured task/report; 409 another run active; 413 input limits; 422 invalid source
  configuration/work limits; 408 cancellation/deadline; 503 unconfigured source pair.
  Missing/incompatible database evidence normally returns a partial report.
  Errors and lifecycle logs contain fixed messages, not parser exceptions or inputs.

For a rejected feed, the API distinguishes `captured-rss-malformed`,
`captured-rss-unsupported` and `captured-rss-missing-entry-metadata`. A bounded
`diagnostics` array contains only native parser enum codes and optional one-based
item numbers, for example `{"code":"MissingUrl","item":2}`. It never includes
field values, URLs, titles or exception text. The UI translates a closed vocabulary
to messages such as missing title/link, unsupported date/encoding/markup or parsing
limits. It also understands the earlier combined
`captured-rss-malformed-or-missing-entry-metadata` code during deployment transitions.

That earlier combined 400 identifies feed parsing or skipped metadata, not missing
database history or session validation. Valid XML may still contain features outside
the supported RSS subset. Retry after updating both images to obtain the precise
diagnostic; do not simplify task settings or discard feed fields to force acceptance.
Unknown/oversized/non-JSON errors stay private and receive a fixed fallback message.

## Data path and safety boundaries

`RssSimulations` acquires the existing `ImportedSources` read lease on one worker
thread through the complete run. Settings activation waits for that lease. The run
uses immutable YAML bytes and a read-only SQLite transaction from that pair. Hashes
of the held database, current database path and YAML detect mounted-source changes;
such evidence cannot produce a final decision. A replacement upload is visible to
the next run and receives a different source-generation identifier.

The active task is selected using existing discovery order and expanded using
`TaskPreviewReader`/the template compiler. `ConfigurationAdapter` supplies the
actual native RSS options, metadata/filter options and state rules. Existing
`DecisionPreviewEngine`, `OfflineTaskPipeline`, and `EpisodeAcceptanceEvaluator`
perform decisions. Multiple episode identifiers are grouped for the existing
single-episode evaluator, using the same immutable prior series history and supplied
candidate order within each group. Results are staged before application; no batch
learning occurs. Competing releases retain the evaluator's existing verified order.

Where both seen and retry-failed are enabled, both supported early-handler orders
are evaluated. A difference in final decision, provisional status or decision-changing
reason produces undecided. Their traces are labeled separately. No deployed equal-
priority ordering is guessed. Root configuration or other unsupported options remain
blocking. Unsupported RSS configuration permits only structural parsing with an
explicit blocker, never fallback acceptance.

Read-only history mapping is based on pinned FlexGet 3.22.6 models:

| Legacy source | Immutable evaluator evidence / checks |
| --- | --- |
| `series` | Exact/normalized canonical identity, one unambiguous row, ep identification, absent stored begin. An alias-only match is explicitly unsupported. |
| `series_episodes` + `episode_releases` | Complete selected-series ep release set, canonical season/number/identifier, canonical quality, integer proper count, strict downloaded flag. Duplicate episode identities/release IDs, invalid storage types and missing parents fail closed. Non-downloaded releases remain distinct from downloads. |
| `series_seasons` | Selected-series season-pack evidence blocks the constrained ep profile. No season pack is silently ignored. |
| `seen_field` + `seen_entry` | Relevant captured scalar values across fields, parent, local/global scope, selected-task mapping and added-time evidence. Matching orphan parents/ambiguous evidence cannot imply empty history. Added time is presence evidence only, not compared with the simulation clock. |
| `failed` | Exact captured title/original-URL matches, validated count and retry time. Offset timestamps normalize to UTC. Naive retry timestamps require explicit `FLEXGET_LEGACY_TIME_ZONE`; missing zone, ambiguous/invalid DST or invalid zone yields undecided. |

Relevant table/column presence is checked even when queries return zero rows. A
verified empty relevant query differs from missing schema. Unrelated cache-table
orphans do not invalidate selected evidence. This adapter does not certify global
database integrity, run migrations, checkpoint WAL, or access the original live DB.
Standalone rollback-mode copies are required; WAL-dependent files remain unsupported.

Pinned wheel source inspected for this bridge (line numbers in 3.22.6):
`series/db.py` Series 70–137, Season 140–252, Episode 256–410 and EpisodeRelease
413–455; `seen/db.py` SeenEntry 75–111, SeenField 114–138 and
`search_by_field_values` 224–239; `failed/db.py` FailedEntry 32–60;
`failed/retry_failed.py` filter 116–137. The reused acceptance behavior comes from
`series/series.py` `process_series` 642–816, `process_propers` 818–869 and
`process_entity_tracking` 910–988. Existing pinned-wheel scripts recheck their
source hash contracts before executing isolated reference methods.

SHA-256 of the inspected model sources:

```text
series/db.py dec62153a32c2015f1d939afe45e5a05d71361c529c0b64a3f07c12964e411bd
seen/db.py   0011f3d823e2af9387414cd08b9091c0f35d8280bf4a33f3776516db5e1cb351
failed/db.py e35af3f6deb5bbe696e7edc74d3c67b20d14382aeb1c47d04876537f7b17ef1e
```

The pure preview libraries are now intentionally published in the API image for
this explicitly authorized route. Earlier milestone documentation that excluded
them describes the earlier isolation checkpoint. `FlexGet.Simulation`, CLI/reference
probes, generic execution/compile/parse endpoints, task runner/coordinator services
and runtime plugin registrations remain absent. Side effects are still disabled:
no automatic RSS polling, Transmission, media downloads, notifications, scheduling, shell calls,
filesystem scanning, production execution persistence or legacy writes.

Limits: one active simulation globally; JSON body 2 MiB; XML/config each 1 MiB;
100 RSS items/entries; 1,024-character parsed text; 4,096 relevant history records;
128 MiB copied database; 256 KiB report; captured-input ten-second deadline (configured
input has a ten-second fetch and twenty-second execution budget) with
SQLite interrupt and parser/evaluator cancellation. Source filesystem reads and lock
acquisition use the existing synchronous copy infrastructure. History retains at
most ten redacted reports globally, owner-scoped, and disappears on restart. HMAC IDs
are stable for identical owner/input/config/database/fixed-time within one process;
they deliberately change across processes. No raw input or raw content digest is
retained in history. Safe lifecycle logs retain the existing bounded 500-event policy;
successful UI/API reads remain quiet.

## Verified local findings and remaining gaps

The available copied configuration has two visible tasks, four templates and a
73-string series list. Local inspection used copied files read-only; only structural
facts and redacted outcomes are recorded here. A local probe exercised both actual
expanded tasks with synthetic captured RSS and confirmed unchanged config/database
bytes. Both reports were partial:

- T1: root sections are not evaluated by the constrained preview compiler.
- T2: the actual multi-series/string-list shape is unsupported by the current single
  explicit series mapping adapter; `exists_series` requires an unavailable filesystem
  adapter; root/runtime context remains unsupported.

The copied DB also contains unrelated input-cache/season orphan rows. This motivated
selected-evidence validation rather than an unrelated whole-database foreign-key gate.
No database repair was attempted. Actual captured private feed input was not provided
for this checkpoint, and no live feed was fetched. Real accepted/rejected outcomes
for those original tasks remain unverified. Do not claim Milestone 10/T2 completion.
