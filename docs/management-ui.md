# Management UI

## Current workflows

The existing React/TypeScript/MUI application retains Identity-cookie authentication,
CSRF-protected mutations, Daylight/Dark styling and the existing navigation. It has
no direct access to SQLite, download daemons or notification transports.

| View | Current behavior and boundaries |
| --- | --- |
| Dashboard and Tasks | Actual discovery, health/readiness, manual preview and submission workflows; no fabricated execution counts. Hosted scheduling may be enabled while server execution remains disabled. |
| Activity (`/history`) | Owner-scoped native execution receipts and recorded outcomes, filters, pagination and detail. Legacy download history and offline reports remain separate. Recovery acknowledgement is additive metadata, never a rewrite of an outcome. |
| Schedule (`/schedule`) | A bounded definition list; interval or cron with explicit IANA timezone, enabled state, revision, standing grant/effectiveness, last execution, warnings and next eligible estimate. Create from an existing YAML task. |
| Schedule detail (`/schedule/:id`) | Edit, enable/disable, delete, deliberately grant/revoke consent, and inspect paginated occurrences, revisions and consent audit/history. |
| Operator recovery (`/schedule/recovery`) | Active queue and historical detail, lifecycle/reconciliation reason, receipt summary, notification status, reservation evidence, admitted grant and paginated audit. Explicit acknowledgement retires an eligible record without changing uncertainty or replaying effects. |
| Series (`/series`) | The library, with acquired history per series. `/series/:id/history` opens the evidence, baselines, external evidence and reconciliation of one series. |
| Configuration Editor (`/configuration`) | Reads, validates and saves the active YAML. Saving needs managed source storage. Other runtime settings are read-only in the interface. |
| Logs and Settings | Bounded sanitized events, build/version and connectivity metadata, declared plugins, storage status, source copies and private trackers. |
| Settings → Advanced and Diagnostics | Opens history diagnostics and series registration (`/settings/history`) and acquisition recovery (`/settings/recovery`). |
| Settings → Installation Migration | Activation of native execution and its rollback, for installation operators. See [acquisition and authority](acquisition-authority.md). |

Enabled is configuration, not permission to execute. Standing authorization requires
an explicit confirmation allowing automatic execution of the selected task and is bound
to revision and YAML fingerprint. Revocation requires confirmation and blocks future
admission; it cannot undo remote effects. Configuration changes require deliberate review
and renewed consent. An exact unchanged save preserves its revision and existing consent.

The next execution time is an estimate, never guaranteed. Missing effective consent,
server execution enablement, task/server readiness or a calculated time produces a visible
explanation. The coordinator checks these conditions again at admission.

Edits/toggles/deletion use expected revisions; consent and acknowledgement also use their
own audit versions and stable logical request IDs where supported. Conflicts refresh state
and require renewed review. Uncertain mutation responses do not mean failure: the UI refreshes
before another action and offers only explicit retries of the same captured request. Selection
changes reset dialogs, cursors and transient retry state; late responses cannot replace another
resource. Native backend authorization remains authoritative.

All native scheduling mutations require the existing CSRF token. Owner IDs come from Identity,
not input fields; foreign records do not disclose existence. Runtime validators allowlist
known DTO fields and discard unknown data. Neither raw exception details nor sensitive payloads
are rendered. There are no execution-retry or notification-resend controls. A reservation is released only
by the recovery decision "did not happen", which asks Transmission first.

The current read projections preserve existing envelopes and add scheduling fields.
`GET /api/management/status` reports real runtime/execution/scheduler flags;
`GET /api/management/schedule` reports `available=true` and native owned definitions,
including grant state and calculated timing. Management history adds `scheduledRecovery`.
Native mutations and paginated recovery contracts are under `/api/schedules`; full
contracts and supported reason values are in [scheduling](scheduling.md).

See [release notes](release-notes.md) and [upgrading](upgrading.md).

## Serilog safety and retention

`ManagementLogs` is a per-application Serilog sink holding at most **500 projected
events**, guarded by a lock. It never retains the source `LogEvent`, rendered message,
exception or arbitrary structured properties. It preserves existing console logging.

- HTTP events are generated from validated status codes and a closed vocabulary of
  method/route categories. Task/series/detail URLs become categories, never raw paths
  or query strings. Authentication headers/cookies/tokens and user/task/execution
  properties are not copied. Unknown paths become `other route`.
- Routine successful GET/HEAD/OPTIONS requests (including health checks and log-viewer
  reads) are suppressed in both Serilog and the safe event buffer. Nginx likewise
  suppresses successful reads and redirects, including SPA/assets. Failed requests,
  write requests, warnings, exceptions and lifecycle events remain available.
- Only exact known worker and hosting lifecycle templates become fixed messages.
  Other components/templates are dropped entirely. No regular-expression secret
  scrubber is treated as a guarantee that arbitrary application logs are safe.
- Task and execution correlation are explicitly null. Adding correlation or richer
  diagnostic content requires a separately safe source contract.
- Startup clears the buffer; overwritten events increment the dropped count. Pages
  reflect a snapshot per request, not a durable cursor. Under concurrent traffic,
  refresh may change page membership; the UI resets when a retained page disappears.
  The viewer does not poll or accumulate an unbounded client-side event array.
- The frontend validates the safe message vocabulary and copies allowed fields only.
  Unknown unsafe log messages/correlation are rejected, not rendered. React text
  rendering is used throughout; no raw HTML or serialized object dump is displayed.

## States, navigation and limits

All data panels have labelled loading indicators, explicit empty/error messages and
working refresh actions. History/log filters reset pagination; date-order mistakes
are shown locally and rejected by the API. Stale requests are aborted and cannot
replace newer state. Errors use a fixed connection/session message, not a server
response body. Small screens use wrapping navigation and horizontally scrollable
tables. The revised shell follows the supplied layout: compact brand/mode header,
horizontal primary navigation, a responsive two-column metric grid and centered
recent-execution panel. Tasks/Series remain accessible as secondary navigation.
Theme controls and version/About remain intact in the header/footer. The badge says
Read-only mode because server simulation is unavailable, rather than claiming simulation.

The initial UI does not complete scheduler/history/runtime compatibility milestones.
Future work requires a native execution-state design, safe result import/persistence,
verified schedule/config semantics, runtime plugin inventory and explicit approval
for any server simulation or external capabilities. Live RSS, Transmission, downloads,
notifications, scheduling, filesystem integration and legacy writes stay disabled.

The later container upload feature writes only private replacement input copies and
an activation pointer. It does not edit the mounted originals, authentication state,
runtime settings or legacy database contents. See [source management](container-source-files.md).

## Captured-input simulation update (2026-10-26)

The separately authorized captured RSS slice supersedes this document's earlier
server-simulation-unavailable checkpoint. Tasks now opens a paste/file/time/cancel
workflow, History lists temporary reports separately, Dashboard shows the latest
summary, Logs includes safe lifecycle events, and Settings reports basic active-source
readiness. Schedule stays disabled; manual captured-input simulation is linked through
Tasks. No actual execution history or download statistics are fabricated. See
[the current workflow and remaining gaps](real-data-rss-simulation.md).

### Series and release results view

Captured simulation reports use compact tables grouped by the series names present
in the response. Rows compare episode, quality, decision, selection, legacy history
and readable reasons; expanding a row reveals its title, original codes, evidence and
trace. Search, decision/subscription filters and pagination operate on the loaded
report. Run totals remain distinct from filtered results and page counts.

Names remain hidden for redacted reports; the UI does not reconstruct series from
captured input or infer subscriptions. Unknown series and missing metadata have
explicit labels. Compatibility limitations are expandable, and both report dialogs
use the wider layout. The existing MUI theme supplies colors and narrow screens can
scroll comparison tables horizontally. No API, execution or data-access behavior changes.

Validation: 117 frontend tests and production build passed. Tests cover grouped
quality comparison, details, combined filters/reset, pagination, hidden names and
empty states. A local browser preview used synthetic data only; preview files remain
ignored.
