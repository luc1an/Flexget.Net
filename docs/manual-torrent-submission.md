# Manual torrent submission

## Deployment and use

### Manual download from simulation results

Each simulation entry with an HTTP(S) torrent link or magnet has a **Download**
action, including rejected, unsubscribed and provisional entries. It opens a
review dialog showing the original decision/reason. Click **Inspect torrent** to
acquire and classify that entry's metainfo, review/correct its category and
destination, then explicitly confirm submission to Transmission. Opening the
dialog alone performs no acquisition or submission. This is a manual override;
task filters are not reapplied. Shared manual destination validation, execution
enablement, duplicate checks and durable submission receipts still apply.

The browser sends only `simulationId` and `entryId` to authenticated,
CSRF-protected `POST /api/execution/manual/inspect-simulation`. The server resolves
the original URL from an owner-scoped private map retained with the last ten
in-memory reports. URLs/passkeys are withheld from public report/plan DTOs,
browser storage and logs. Selection and confirmation use the existing opaque
manual plan ID. Eviction or API restart removes the reference; re-run simulation
if the entry is no longer available. Acquired manual plans retain their existing
ten-minute expiry. Unsupported link schemes disable the row action.

### Link and file input

Manual Add accepts either a torrent URL/magnet or a local `.torrent` file. Choose
**Torrent file**, select one file up to 1 MiB, then click **Inspect torrent**.
Choosing a file does not start an upload or submission. Inspection validates the
bencoded contents and uses the embedded torrent metadata, not the local filename,
to classify it. Review/correct the category and destination and explicitly confirm
submission as with a link. Changing the source or file resets that review.

The authenticated `POST /api/execution/manual/inspect-file` endpoint accepts raw
metainfo bytes with `Content-Type: application/x-bittorrent` (or
`application/octet-stream`) and the usual `X-CSRF-TOKEN` header. It enforces a
1 MiB limit even without Content-Length. No client filename or filesystem path is
sent, and no temporary file is written. Validated bytes remain in the existing
bounded, owner-scoped, expiring in-memory plan until confirmation. Inspection does
not fetch tracker URLs or contact Transmission. Confirmation reuses the same
destination validation, duplicate checks and durable receipts as link input.

Add the category paths to the ignored deployment `.env` and recreate the API
container using the same Compose/TLS/media overrides already used:

```dotenv
FLEXGET_TRANSMISSION_SERIES_DIR=/volume1/video/Series
FLEXGET_TRANSMISSION_MOVIES_DIR=/volume1/video/Movies
FLEXGET_TRANSMISSION_OTHER_DIR=/volume1/video/Other
```

A release of a numbered (sequence) series is added by its number, which nobody can
choose or type: every name in the torrent metadata has to be that one number of exactly
one sequence series of the native history. It is filed under `S<current UTC year>`, it
cannot be added as another kind, and a number that is already held is refused. A magnet,
differing numbers, or a history that cannot be used adds nothing.

For detected series episodes and season packs, the destination is
`<series root>/<series name>/S<season>`, where `<season>` is the detected season
number without padding. For example, `Northern.Harbor.S01E01` uses
`/volume1/video/Series/Northern Harbor/S1`, `Wardens.S02E04` uses
`/volume1/video/Series/Wardens/S2` and the season pack `The.Lamplighter.S02`
uses `/volume1/video/Series/The Lamplighter/S2`. The detected series name is
always one directory: path-hostile characters are replaced with `_`, surrounding
whitespace and a trailing period are removed, and a name that would resolve to
`.` or `..` is rejected instead of escaping the configured root. Movies use the
Movies root and Other/unknown releases use the Other root. The inspection
preview shows the full path sent to Transmission. If a manual series selection
has no detected series name or season, it uses the Series root. The container
smoke suite asserts these routed destinations in every deployment mode.

These paths exist on Transmission's machine. They are not API-container paths,
and this feature adds no writable media mount. Optional read-only Series, Movies
and Other SMB mounts are configured separately through `FLEXGET_MEDIA_SERIES`,
`FLEXGET_MEDIA_MOVIES` and `FLEXGET_MEDIA_OTHER`; see
[mount configuration](mounted-series-filesystem.md). These share names cannot
replace the Transmission-visible destination paths. Existing RPC URL, credentials,
timeout and `FLEXGET_TRANSMISSION_ENABLED` settings continue to apply. The RPC
connection must be configured for inspection, but the daemon is not contacted
until confirmation or an explicit connection/reconciliation test. Inspection
is available with execution disabled. No enablement setting is changed for you.

In Tasks, use **Manual Add**:

1. Paste an HTTP(S) `.torrent` URL or a v1 magnet URI and click **Inspect torrent**.
   Pasting alone does nothing. HTTP inspection uses the existing public-only,
   DNS-pinned, redirect-validated transport and one-MiB decoded metainfo ceiling.
2. Review type, parsed title/series, season/episode or movie year, quality,
   confidence, explanation and the proposed Transmission directory.
3. If needed, choose Series episode, Season pack, Movie or Other / unknown.
   Unknown/conflicting names require a choice. Every change replaces the opaque
   server plan and clears confirmation. The server selects the configured path;
   the browser cannot submit a path or an alternate URL at confirmation time.
4. Check the explicit confirmation box and submit. Current destination/connection
   configuration must still match the inspected plan. Missing or invalid category
   paths block submission instead of falling back to a daemon default.
5. Open **Transmission submission history** in History for durable outcomes. A
   successful response clears the raw input from the form. History retains only
   derived metadata, category, hashes, IDs, timestamps, reasons and fixed provenance.
   It does not retain the HTTP URL, passkey, RPC credentials or torrent bytes.

Settings displays category paths read-only. Paths must be literal POSIX absolute
paths, without traversal, control characters, UNC syntax, backslashes or templates.
Windows Transmission drive paths are not part of the initial supported profile.
Server permissions are enforced by Transmission; RPC rejections use a fixed safe
category and never echo a daemon message that might contain a private path or URL.
The category paths do not override destinations in configured RSS tasks.

## Classification policy and limits

- Reuse the native episode/season parser with explicit episode identification;
  a movie year never supplies a season/episode field. Multi-episode ranges and
  date-based names outside this profile stay Unknown.
- Use the validated metainfo display name and recognizable video basenames. A
  season-pack name can agree with episode filenames from that same series/season.
  Conflicting titles or multiple distinct releases stay Unknown. URL filenames
  are not identity evidence and cannot override torrent contents.
- Movie recognition requires a title followed by a separate release-year token
  from 1931 through the current year. Numeric-leading movie titles are supported.
  Resolution tokens and complete date tokens are not release-year evidence.
  This is a conservative pattern, not a movie database lookup or full GuessIt.
- A magnet `dn` may provide low-confidence identity; no peer/daemon metadata is
  resolved during inspection. A magnet without a usable name stays Unknown.
  URL-shaped display names are discarded rather than promoted into history titles.
- A manual correction records both detected and selected types and the user-choice
  flag. It does not invent missing season, episode or year information. Confidence
  describes the automatic evidence, not the correctness of the operator's choice.
- No copied SQLite or NAS movie scan is used as proof of absence. Duplicate checks
  use the existing native hash reservation and Transmission lookup, including after
  restart. Different hashes for the same content may still be distinct torrents.

Manual submission intentionally bypasses configured RSS task filters and history
rules; the UI and provenance say so. It never marks imported episodes downloaded
or claims Python-compatible learning. Automatic scheduling and RSS evaluation are
unchanged. Confirmation reuses the existing native RPC client and submission
boundary: verify, reserve, lookup, validate configuration, add, persist outcome.
No existing torrent is changed, even when a duplicate was proposed for a different
category/destination. Duplicate results do not imply its destination was moved.

Ten private plans of at most one-MiB payload each can be retained, expiring after
ten minutes. Category changes preserve the original expiration. Plans disappear
on process restart and must then be inspected again. Durable confirmed receipts
remain available across restart. Uncertain outcomes use the existing read-only
reconciliation action; a keyed fingerprint binds manual recovery to the full RPC
endpoint, including its path, without storing the URL. An absent hash never causes
an automatic replay. Explicit RPC rejection can be retried with a fresh inspection;
an ambiguous lost response remains reserved until reconciled.

## API contract

All routes require authentication. POST requires CSRF; responses are no-store.
Inspection JSON is bounded to 16 KiB and the URL to 8,192 characters. Selection
and confirmation retain the existing 4-KiB closed input schema.

| Route | Method | Input / purpose |
| --- | --- | --- |
| `/api/execution/manual/destinations` | GET | Three read-only server category paths |
| `/api/execution/manual/inspect` | POST | `{url}`; acquire and classify only |
| `/api/execution/manual/selection` | POST | `{planId,kind}`; replace plan with a server-routed category |
| `/api/execution/manual/confirm` | POST | `{planId,confirm:true}`; explicit controlled submission |
| `/api/execution/history` | GET | Shared owner-scoped ledger; manual rows have `origin=manual` |
| `/api/execution/history/{id}/reconcile` | POST | Existing read-only recovery, independent of RSS sources |

Selection accepts only `SeriesEpisode`, `SeriesSeasonPack`, `Movie` or `Unknown`;
these map to Series, Series, Movies and Other. There is no client directory field.
Manual ledger entries add typed classification metadata and a selected category;
older task receipts remain readable. The existing task and manual workflows share
one execution gate and the same endpoint/hash duplicate identity namespace.

## Permanent history removal

Eligible completed task/manual submission history records can be permanently removed with confirmation. Torrents, files, duplicate reservations and durable recovery receipts remain.
