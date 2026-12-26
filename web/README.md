# FlexGet.NET Web UI

React 19 + TypeScript + Vite + Material UI, with the existing Daylight/Dark themes.

The **Configuration Editor** page uses CodeMirror 6 to edit the active YAML,
validate it through M8.1, and save/activate through the existing CSRF-protected
endpoint. It preserves source formatting, warns about credentials and unsaved
changes, and keeps YAML in memory only. Read-only deployments can still read and
validate. See [the editor workflow](../docs/configuration-editor-ui.md).

## Local development

```sh
cd web
npm ci
npm run dev
```

Vite runs at http://localhost:5183 and proxies `/api` to `http://localhost:5080`; set `FLEXGET_API_URL` to override it. For authentication with Secure cookies, use the same-origin HTTPS two-container deployment described in `../docs/container-deployment.md`.

## Verification

`npm test` type-checks the test sources and runs Vitest/Testing Library regressions. `npm run build` type-checks and builds the production SPA. Use `npm.cmd` on Windows if PowerShell blocks `npm.ps1`.

## Supported API

All data routes require an authenticated Identity session:

- `GET /api/health`: status and version.
- `GET /api/tasks`: task names; raw configuration is unavailable.
- `GET /api/tasks/{task}`: task name, declared plugin identifiers and disabled-execution/hidden-settings metadata. The read-only detail dialog has loading, empty, error and retry states; no plugin settings or credentials are shown. FlexGet templates are not evaluated.
- `GET /api/series`: array of summaries with authoritative total/page/page-size headers, one-based pagination, search, stored-configuration filter and name ordering.
- `GET /api/series/{id}`: read-only name, alternate names and task associations, shown in a detail dialog.

The series screen preserves its filters when details close, resets pagination on filter/search/order changes and recovers when a page disappears. Task details close back to the loaded list, and aborted requests cannot replace newer selections.

Dashboard, History, Schedule, Logs and Settings now use authenticated `/api/management`
read endpoints. Dashboard shows actual task/API/runtime status and recent safe events.
History filters an explicitly empty native-execution dataset; no execution store exists.
Schedule lists configured tasks with disabled scheduling and unavailable simulation.
Logs supports bounded safe Serilog events, filters, pagination and event details.
Settings shows read-only storage/capability/plugin/build information with private paths
and settings withheld. Version/About, themes and existing Tasks/Series remain available.

Container Settings also offers **Configuration and database copies**: choose both
sanitized YAML and a standalone SQLite backup, confirm offline-copy replacement, and
validate/reload. Private uploaded copies override the read-only mounted files without
editing them and persist in a separate volume. Host mode hides these controls. See
`../docs/container-source-files.md` for limits, validation and active-source precedence.

No task execution, downloads, scheduling or legacy mutations are enabled. See
`../docs/management-ui.md` for contracts, privacy and missing integration capabilities,
and `../docs/api-contract-matrix.md` for the existing read APIs.
