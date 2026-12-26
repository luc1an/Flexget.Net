# FlexGet.NET

A compatibility-focused reimplementation of selected FlexGet workflows in .NET.

> **Status: 1.0.0.** It covers the workflows described below and is not a complete FlexGet replacement. Execution stays disabled until the operator enables it, and schedules need explicit authorization. See the [release notes](docs/release-notes.md) and [upgrading](docs/upgrading.md).

## Goals
- Parse existing FlexGet YAML without rewriting it.
- Read existing FlexGet SQLite state without schema changes.
- Reproduce task and plugin behavior through compatibility tests before enabling writes.
- Start with RSS, series tracking, Trakt metadata, and Transmission; expand according to actual configuration usage.

## Build
Requires .NET SDK 10.

```sh
dotnet build FlexGet.NET.slnx -c Release
```

## Deployment

The authenticated management UI provides Dashboard, Series, Tasks, Schedule, Activity (execution
history), Logs and Settings, with recovery and installation migration in Settings. Schedules are durable
interval or five-field cron definitions with explicit IANA timezones. YAML remains the
authoritative task configuration; schedules, revisions, grants, receipts and audited
acknowledgements live in the native execution SQLite ledger.

Creating or enabling a schedule does **not** authorize automatic execution. Owners must
explicitly grant standing consent for the current revision/configuration. Admission uses
the existing execution coordinator, global gate, Transmission reservations and M6 notification
rules. Restart recovery retains uncertainty and never automatically replays unresolved work.
Acknowledgement records operator review only; it does not prove remote success or retry effects.

See the [management UI guide](docs/management-ui.md), [scheduling contracts](docs/scheduling.md),
[release notes](docs/release-notes.md) and [upgrading and moving from Python FlexGet](docs/upgrading.md).

Importing a Python library or a ready task does not authorize anything either. Which history decides,
and what is withheld, is described in [acquisition and authority](docs/acquisition-authority.md). What an
operator has to decide before production use is in
[deployment preparation](docs/deployment-preparation.md).

Movie tasks can enrich strict duplicate-check identity from RSS fields and IMDb
links, with optional TMDb title/year lookup. See the
[movie metadata setup](docs/movie-metadata.md) for token configuration and limits.
Public IMDb watchlists can accept wanted movie RSS entries using
[`crossmatch` with `imdb_watchlist`](docs/imdb-watchlist.md).

Place `config.yml` and `db-config.sqlite` in the directory named by
`FLEXGET_LEGACY_DIR` (for example `C:/FlexGet/offline-copy`). It is mounted read-only.
Container Settings can also validate/upload a replacement pair into private managed
storage and reload discovery without changing those files. See
[source-file setup and upload limits](docs/container-source-files.md).
Administrators can read, validate and save the configuration in that private storage with the [YAML editor](docs/configuration-editor-ui.md)
is available from Configuration Editor or Settings.

HTTP is the default: UI and API share `http://localhost:5050`, with no certificate
required. Set `FLEXGET_HTTP_PORT` to change the port. Use direct HTTP only on localhost
or a trusted network; keep it off the public Internet.

```sh
# First copy .env.example to .env and set copied-data path, volume names and bootstrap credentials.
docker volume create flexget_data     # FLEXGET_DATA_VOLUME
docker volume create flexget_sources  # FLEXGET_SOURCES_VOLUME
mkdir installation                    # FLEXGET_IDENTITY_DIR
docker compose build
docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --provision-installation
docker compose up -d
```

That provisioning command is for a new installation only. **An existing installation must be
adopted once before its first start on this build**; see
[installation storage](docs/installation-storage.md), which also covers backup, restore and recovery.

For direct HTTPS, explicitly enable `FLEXGET_TLS_ENABLED=true`, configure certificate
and key file paths, and include `compose.tls.yaml`. For Synology DSM HTTPS termination,
keep the containers on HTTP and trust only the proxy's actual socket IP. See the
[deployment guide](docs/container-deployment.md) for all three modes, certificate
renewal, cookies, trusted headers, HSTS and migration from the previous TLS default.

## Versioning
See [application/build versioning](docs/versioning.md) for the footer/About metadata,
Git-tagged container builds and frontend/backend mismatch detection.

## Security
Never commit live YAML with credentials, RSS passkeys, Transmission passwords, API tokens, or production databases.


## Offline configuration compatibility preview

Analyze an explicitly supplied **local configuration copy** without running tasks:

```powershell
dotnet run --project tools/FlexGet.ConfigPreview -- --config-copy "C:\temp\config-copy.yml" --report ".artifacts/sanitized-export/preview-new.json"
```

Create the ignored output directory first and choose a new report filename. The private
report includes anonymous template expansion and plugin readiness restrictions, with no
configuration values. Success means a report was written, not execution readiness.
No feed fetching, integrations, scheduler or database access is performed.


## Captured-input decision preview

`tools/FlexGet.DecisionPreview` evaluates supported configuration rules against explicit
captured feed bytes/entry fixtures, synthetic state and a fixed clock. It reports opaque
entry decisions, blockers and disabled action categories without fetching or executing.

```powershell
dotnet run --project tools/FlexGet.DecisionPreview -- --config-copy "C:\temp\config-copy.yml" --input "C:\temp\captured-input.json" --state "C:\temp\synthetic-state.json" --task T1 --clock "2026-10-24T12:00:00Z" --early-order seen-first --report ".artifacts/sanitized-export/decision-new.json"
```

Use `--input-format feed` for raw captured RSS/Atom bytes. Create the ignored directory
first and choose a new report filename. A partial report is useful evidence, not runtime
readiness.


## Reproducible offline scenarios

The decision-preview CLI also has a scenario mode. Public fixtures model
both task structures; supported projections and unsupported policies are labelled.

```powershell
New-Item -ItemType Directory -Force .artifacts/scenarios | Out-Null
dotnet run --project tools/FlexGet.DecisionPreview -- --scenario tests/Fixtures/offline-scenarios/S01.scenario.json --report .artifacts/scenarios/T1-new.json
```

Use S31 for the supported T2 projection. Every run checks the complete expected private
report before writing a new file. Neither original task is declared fully compatible.


## Licensing
FlexGet.NET is released under the [MIT License](LICENSE). Code ported from Python FlexGet, which is also MIT licensed, keeps FlexGet's notice in `FLEXGET-LICENSE.txt` in each project that contains it.

## Disclaimer

FlexGet.NET is an independent project. It is not affiliated with, endorsed by or maintained by the
FlexGet project; the name refers to the Python application it is compatible with.

You are responsible for how you use it. Only download content you have the right to download, and
follow the terms of the feeds, trackers and services you configure.

This product uses the TMDB API but is not endorsed or certified by TMDB.

## RSS simulation

In **Tasks**, choose **Simulate RSS**, then **Fetch configured RSS and simulate**
to read the active task's RSS URL on the server. Alternatively, select **Captured RSS
XML** to paste or upload a file. Optionally set a fixed UTC simulation time and inspect
per-entry decisions and traces. Actual RSS titles are always visible in UI reports;
URLs, credentials and private database identifiers remain withheld. This uses the
active copied config/database pair already configured in Settings. Unsupported rules
remain undecided. Only an explicit configured-feed request permits a bounded feed
GET; no media downloads, scheduling or integrations run. Public HTTP on port 80 and
HTTPS on port 443 are supported. HTTP transport is unencrypted. Private/reserved
destinations and redirects are blocked.

Dashboard and Activity show temporary, owner-scoped simulation reports separately
from actual executions and legacy downloads. Logs includes safe simulation lifecycle
events; successful UI/API reads remain quiet. See
[workflow, API, safety limits and current compatibility gaps](docs/real-data-rss-simulation.md).

Captured previews support multiple configured episode subscriptions, per-series
quality/upgrade/begin rules and aliases, with scoped read-only history and an explicit
best-eligible-release policy. See [supported behavior and Python differences](docs/multi-series-simulation.md).

For optional read-only NAS checks during RSS simulations, see [mounted series filesystem evidence](docs/mounted-series-filesystem.md).

Controlled, opt-in torrent submission is documented in [controlled execution](docs/controlled-execution.md).
Execution remains disabled by default.

[Manual Add](docs/manual-torrent-submission.md) inspects a torrent URL or magnet,
proposes series/movie/other routing and requires confirmation before submission.
Configure Transmission-visible category paths separately from RSS task paths.

## Maintaining the code

For an optional API/Vite launcher and Aspire Dashboard, see
[Aspire development](docs/aspire-development.md). Docker Compose remains the production
deployment path; optional sanitized OTLP telemetry is available in the development launcher.

C# namespace conventions live in
`.editorconfig`; frontend formatting uses `npm run format` and
`npm run format:check` from `web`.

Private tracker passkeys for Manual Add are configured under **Settings → Private
Trackers**. See [private tracker credentials](docs/private-trackers.md) for secure
storage, replacement/removal and redirect/network policies.
