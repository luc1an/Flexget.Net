# Persistent TMDb metadata

TMDb associations are user-managed presentation data. They never supply movie IDs
to the strict RSS filters, identify an episode's configured series, accept/reject a
release, mark media downloaded, authorize execution or contact Transmission.
The existing parser, decision engine and execution/episode state remain unchanged.

## User interface

Series details have a **Search TMDb** action. The metadata dialog searches TV
candidates and displays actual posters, title, original title, year/date, overview,
language and TMDb ID. **Select this match** saves a verified manual association.
The dialog also offers **Refresh information**, **Change match** and confirmed
**Clear match**. Changing a match keeps the previous one until selection succeeds.
Clearing removes the saved ID/information and suppresses automatic rematching until
the user selects a new match. Saved titles, artwork and overviews appear without
another title search on each page load.

Movie release details in the existing simulation report offer the same dialog with
movie candidates. The original RSS title, grouping, decision, reason and trace remain
visible and unchanged. A different presentation match does not change the feed's
movie identifiers or its eligibility for execution. Simulation results themselves
remain non-durable, but the association survives restart and is reused when the same
movie identity appears in a new simulation.

**Refresh missing information** operates on the current page/report. It shows progress,
supports cancellation, and summarizes updated/skipped/unavailable records. The client
uses batches of five, at most 100 distinct visible targets. Completed changes survive
cancellation. It refreshes manual matches by their saved ID; it never chooses a
different candidate for them. Cleared matches and records with known posters are skipped.

## Native storage and upgrade

One additive `native_media_metadata` table and owner index are created in the existing
`FLEXGET_STATE_DB` (`state.sqlite` in Docker's existing `auth_data` volume). No new
database, persistence service, background worker or external integration is introduced.
The existing `NativeStateStore` is extended with metadata operations. The table stores:

- Owner, opaque target key, media kind, source scope and stable identity.
- Expected display name/year and a nullable verified TMDb ID.
- Selection source: `none`, `automatic`, `manual` or `cleared`.
- A bounded validated metadata snapshot, version, successful-update timestamp,
  last-check timestamp and fixed diagnostic status.

The primary key is `(owner,key)`. Each selection/change/clear/refresh uses an atomic
version-checked update. A stale automatic update cannot replace a manual selection;
a stale refresh cannot resurrect a cleared or changed match. Existing `native_seen`
and `native_failures` data are neither rewritten nor included in metadata queries.
Conversely, metadata rows are never read by episode/movie decision-state merging.
Imported Python SQLite is opened only for reads and never migrated or modified.

No manual migration is required for upgrade from pre-M9.3 databases. Back up native
state before upgrading. Older binaries with a strict native-table allowlist do not
understand the new table, so restoring the pre-upgrade database is necessary for a
downgrade. Up to 8,192 targets per owner are retained; hitting the limit disables new
optional registrations rather than weakening execution safety.

## Stable identity and source scope

Series identity combines the imported series primary key with its normalized canonical
name. It is separate from the TV ID and from temporary report IDs. The default source
scope is a digest of the database origin path and content. Identical database bytes at
the same origin keep their scope across restart. Uploaded generation directories are
collapsed to their configured upload origin, so YAML-only edits/copies of the same
database preserve mappings. Different database paths/content snapshots are isolated.
Source paths/fingerprints are never sent to TMDb or returned in public metadata DTOs.

For a library whose imported database is regularly updated, set a stable, unique
backend namespace before selecting matches:

```dotenv
FLEXGET_METADATA_SOURCE_SCOPE=primary-library
```

This optional value (up to 128 characters) lets series mappings survive updated
snapshots of the same library. Use a different value when switching to an unrelated
database, especially when series row IDs/names might be reused. Without it, changed
database content deliberately starts a new scope rather than guessing continuity.
Both the default scope and the configured namespace remain owner-scoped in native
storage. Each installation keeps its existing separate native/auth storage.

Movie identity follows the application's typed provider identifiers, preferring IMDb,
then TMDb, then Trakt. When identifiers are absent, a recognized parsed movie title and
year form a conservative fallback identity. RSS ordinal IDs such as `E1`, download
URLs and private passkeys are never identity inputs. Known TMDb IDs are verified by
movie detail lookup; IMDb IDs use the bounded TMDb external-ID lookup. Title/year
fallbacks require a unique exact normalized match and verified movie details.
If a previously unidentified title/year entry later gains a provider ID, it becomes
a distinct, stronger target; associations are not silently merged between identities.

## Matching, refresh and failures

Automatic persistence requires either a unique verified provider ID or one exact
normalized candidate over a complete bounded search, followed by detail verification.
Movie title matching also requires its year. There is no edit-distance, popularity,
first-result or poster-presence tie-breaker. Ambiguous/fuzzy search candidates require
explicit user selection. Manually selected IDs always take precedence. Saved matches
are refreshed only by their saved media kind/ID, preserving manual selection.

The persistent manager supersedes the in-memory-only artwork approach. Legacy JSON
artwork aliases are not automatically imported into owner-specific selections; use
the dialog to confirm a match. The earlier low-level optional artwork lookup remains
available for callers without a native metadata owner/context.

Provider errors and missing credentials are nonfatal. Failed refreshes retain the
last known valid ID, title, overview and artwork; they update only diagnostic/check
information. Negative automatic lookups are retried after five minutes or through an
explicit refresh. No title search is needed to display a saved association after restart.

## API contracts

All endpoints are under the existing authenticated `/api` group. Every mutation uses
the existing `X-CSRF-TOKEN` protection. Targets must already belong to the current
owner; guessing another owner's key returns 404. The server derives media kind/scope
from that target rather than accepting arbitrary owner/scope input from the browser.

| Method and route | Contract |
| --- | --- |
| `GET /api/metadata/{key}` | Return current association, safe information and version. |
| `GET /api/metadata/{key}/candidates?query=...&page=1` | Bounded TV/movie search; candidate ID, title, original title, year, poster, overview, date and language. |
| `PUT /api/metadata/{key}` | `{tmdbId,version}`: verify details and save/change a manual selection. |
| `POST /api/metadata/{key}/refresh` | `{version}`: refresh saved ID, or attempt exact matching for an unresolved target. |
| `DELETE /api/metadata/{key}` | `{version}`: clear the association and suppress automatic rematching. |
| `POST /api/metadata/refresh-missing` | `{keys:[...]}`: at most 20 owner-scoped targets, two concurrent lookups, ten-second operation budget; return per-target results and summary counts. |

Series responses add `metadata`; movie simulation entries add a compact `metadata`
reference. That reference contains a stable key and selected presentation fields,
not the full overview repeated on every release. Full information is fetched from
the metadata endpoint when the dialog opens. Metadata is omitted from title-hidden
simulations and never acquired for execution captures.

Invalid inputs return 400, anonymous requests 401, unknown/other-owner keys 404,
stale versions/capacity conflicts 409, and unavailable explicit selection services
503. Search/provider failures can return a fixed status with an empty candidate
list; failed refreshes return the unchanged known information with a failure status.
No provider response bodies, request URLs or credentials are echoed in errors.

Search text is limited to 128 characters and three explicit pages of at most twenty
candidates. Automatic matching refuses incomplete result sets beyond three pages.
The shared TMDb transport retains fixed origins, no redirects/proxies/cookies,
three-second request deadlines, two-second connection deadlines, 16 KiB header and
256 KiB streamed body caps, JSON depth limits and cancellation. Page enrichment keeps
its six-second budget and twenty acquisition slots. Bulk operations have their own
ten-second budget; there is no automatic background refresh or execution replay.

## Authentication and deployment

`FLEXGET_TMDB_READ_TOKEN` takes precedence over `FLEXGET_TMDB_API_KEY`, using the same
shared transport as movie enrichment and artwork. Both remain backend-only. Poster
URLs use the fixed TMDb image CDN and contain no credentials. The browser receives
only whitelisted metadata fields and safe diagnostic vocabulary. Private RSS URLs
are never search inputs; only canonical/parsed titles or explicit user search text
are sent. Unsafe URL/credential-assignment search input is rejected.

Compose passes the optional source namespace only to the API. No live containers,
Transmission state or legacy databases are modified by implementation or validation.
Automated tests use synthetic databases and mocked provider responses.

## Implementation map and validation

The backend changes are concentrated in:

- `Simulation/MetadataContracts.cs`, `MetadataEndpoints.cs`,
  `TmdbSeriesArtwork.Metadata.cs` and `SeriesMetadataIdentity.cs`: identity,
  owner-scoped API contracts, provider search/details and persistence orchestration.
- `State/NativeStateStore.Metadata.cs` and `NativeStateStore.cs`: additive native
  schema and version-checked association operations.
- `Series/SeriesReader.cs`, `SeriesEndpoints.cs`, `Simulation/RssSimulations.cs`,
  `SimulationContracts.cs`, `MediaArtwork.cs`, `ApplicationServices.cs` and
  `Program.cs`: presentation integration and dependency/route registration.

Frontend changes are in `metadataApi.ts`, `MetadataMatchDialog.tsx`,
`RefreshMissingMetadata.tsx`, `Series.tsx`, `SimulationReport.tsx`, `api.ts`,
`simulationApi.ts` and `artworkPresentation.ts`. Deployment changes are in
`.env.example` and `compose.yaml`; API, movie and Docker documentation link to the
contracts above. Shared `TmdbJson.cs` authentication and the earlier TV resolver
remain available to existing metadata consumers.

Validation for this implementation:

- Full backend integration suite: 1,167 passed. After the final additional
  external-ID test and saved-artwork budget correction, 71 focused metadata/RSS
  regression tests passed, including all ten persistent-metadata tests.
- Full frontend suite: 434 tests passed across 30 files, including candidate
  posters, selection, refresh, clear confirmation, provider failure, bulk progress
  and movie decision preservation.
- Release solution build: succeeded with no warnings or errors.
- Frontend production build: succeeded; Vite reports its bundle-size advisory.
- Docker Compose validation: passed with synthetic credentials; credentials and
  the library namespace are passed only to the API, and existing native storage
  remains on its existing volume.
- Changed C# whitespace and frontend Prettier checks passed.

`PersistentMetadataTests.cs` covers migration of an existing native database,
restart persistence, source/owner separation, exact/ambiguous matching, verified
TMDb/IMDb movie IDs, manual precedence, version conflicts, refresh/change/clear,
failure fallback, bounded operations, authentication/CSRF and unchanged simulation
decision fields. `MetadataManagement.test.tsx` and `MovieMetadataSelection.test.tsx`
cover the new UI; existing Series/report tests remain in the full suite.

Validation does not deploy containers or exercise live TMDb availability. Existing
credentials must be configured separately. Bulk refresh covers at most 100 visible
targets per click; very large libraries require multiple pages/actions. Associations
are not automatically merged when a title/year-only movie later acquires a stronger
provider identity. These limits preserve bounded work and avoid guessing identity.
