# Container configuration and SQLite copies

How uploaded copies are stored, adopted and recovered is described in
[installation storage](installation-storage.md#managed-source-storage).

Implementation/test commit: `3fe45743963819593b86f336859ec1cff3bfd6c1`.
Baseline `cb0eee87` was clean and fetched before work; existing commits and private
host configuration were preserved.

## Existing host directory

Any directory with these two files works:

```text
C:\FlexGet\offline-copy\
  config.yml
  db-config.sqlite
```

Set this in the repository's private `.env` (forward slashes work well with Compose):

```dotenv
FLEXGET_LEGACY_DIR=C:/FlexGet/offline-copy
```

Compose mounts that directory **read-only** at `/app/legacy`. Before any managed
upload, the API reads `/app/legacy/config.yml` and `/app/legacy/db-config.sqlite`.
Use sanitized YAML and a consistent offline database copy, not a live production
database. Keep originals/backups outside the repository; do not commit exports.

## Upload and reload from Settings

Rebuild/recreate the web/API images after upgrading:

```powershell
docker compose build
docker compose up -d
```

Sign in, open **Settings → Storage and Imported Sources**, and select both
the sanitized YAML and copied SQLite file. Confirm these are offline/sanitized
copies, then choose **Validate and reload copies**.

- Both files are required, so a configuration and database are activated as one pair.
  Browser filenames are ignored; server basenames are fixed.
- YAML limit: **1 MiB**. SQLite limit: **128 MiB**. The request/proxy cap is **130 MiB**.
- SQLite must be a standalone consistent backup with the supported series schema,
  readable without WAL/SHM/journal sidecars. WAL-mode headers are rejected. Prepare
  a proper SQLite backup/export; if journal-mode conversion is needed, do it only
  on the new export, never on the live/original database.
- YAML is parsed with the existing bounded task-metadata reader. No FlexGet plugins,
  includes, templates or tasks are executed. Confirmation is an explicit user
  attestation of sanitation, **not a claim that structural parsing detects every
  possible secret**. Use the local sanitizer first.
- Success switches new task/series reads immediately. Settings refreshes its metadata;
  navigate back or refresh other already-open lists to retrieve updated data.
- Invalid, incomplete, oversized or unsupported uploads leave the current pair intact.
  No original mounted file or authentication database is overwritten.

Uploaded copies take precedence over mounted files and survive API/container
recreation in the private **`imported_sources` volume** (`FLEXGET_SOURCES_VOLUME`). The mounted Data
directory remains untouched. Editing mounted files will not replace an active
uploaded pair; use another validated pair upload. There is no web download/delete
or switch-back control in this initial version. Keep host copies for recovery.

## Storage, activation and safety

Compose sets `FLEXGET_SOURCE_UPLOAD_DIR=/app/imports` and mounts the private named
volume there. Upload capability is enabled only when the .NET container marker
`DOTNET_RUNNING_IN_CONTAINER=true` and this explicit storage directory are both
present. Local host runs default to disabled and do not create upload storage.
Environment markers are deployment configuration, not a cryptographic container
identity or a substitute for protecting container/host administration.

The store must be dedicated and is associated with the installation explicitly, by
`--provision-installation` or `--adopt-installation`. An ordinary start refuses a store without its
marker and never creates one.
Symlink/reparse ancestors and path traversal are refused. New payload files use
exclusive creation and fixed server paths, so uploaded filenames cannot select an
existing file, follow an existing hardlink or overwrite a mounted source. POSIX
directories/files are private `0700`/`0600`; the deployment uses an owner-only umask.

Files are copied into a fresh immutable generation, validated, then activated with
an atomic pointer-file rename on the same volume. Synchronous task/series readers
hold read leases; activation and old-generation cleanup wait for these readers.
Only one request buffers/validates an upload at a time. Normally one active pair
is retained, plus a staged pair during an upload. Failed/stale generations are
cleaned with fixed-name nonrecursive deletion. Failed cleanup blocks further growth
instead of accumulating unlimited generations. Single API ownership of this volume
is required; this is not a distributed/shared-replica source store.

The database header, `PRAGMA quick_check`, actual required tables and existing
series-reader schema/query are checked before activation. All SQLite checks and
subsequent series reads use **Mode=ReadOnly**; no migration, recovery, checkpoint,
VACUUM or journal conversion is performed. Uploaded database bytes remain unchanged.
Configuration is never returned, and no raw-file download endpoint exists.

Normal restart restores/revalidates the active pair. Corrupt store metadata refuses the start
with `managed-source-storage-refused: <code>` instead of silently reverting sources; see
[offline recovery](installation-storage.md#recover-a-missing-or-damaged-active-pointer-offline). The
rename protects ordinary activation/restarts; no power-loss or distributed durability
guarantee is claimed. Mounted copies and host backups remain the recovery source.

## API and privacy

- `GET /api/management/sources`: authenticated no-store capability/source metadata
  (`uploadEnabled`, `activeSource`, fixed per-file limits). No filesystem paths,
  original filenames, values, hashes or database rows are returned.
- `POST /api/management/sources`: authenticated multipart form with exactly
  `configuration`, `database`, and `sanitized=true`. A valid **X-CSRF-TOKEN header**
  is required before multipart parsing; form-field CSRF tokens are not accepted here.
- Successful activation returns `activeSource=uploaded` and discovered task count.
  Disabled host mode returns 404; malformed forms/CSRF return 400, concurrent uploads
  409, size errors 413, validation errors 422, private storage failures 503.
- Errors use fixed text and never echo request bodies, filenames, paths, YAML,
  SQL values or exceptions. The frontend ignores error bodies. Safe structured logs
  categorize these requests as `source copies`; credentials/tokens stay out of URLs.

An upload authorizes no execution. Schedules are bound to the exact configuration, so a
changed configuration needs new authorization.

Under native authority, saving in the Configuration Editor stores the configuration alone, without a
Python database. See [retiring the Python database](upgrading.md#5-retire-the-python-database).

This is input-copy management only. Legacy
download/state tables remain separate from native execution history and are not
imported into the History page.
