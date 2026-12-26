# Operational logging and telemetry

Diagnostic logs explain what happened. They are not the history of what was decided or
submitted: that stays in the execution ledger and the native state store. S2C retires
operational qualification and its database. The recorder continues emitting diagnostic logs
and metrics without duplicate durable summaries or qualification continuity recording.

## 1. What existed before OV1

The audit of `b81f1a7a`..`dca5503d` found about fifty logging calls, all through
`ILogger` into Serilog, configured from `appsettings.json` (compact JSON to the console), a
bounded in-memory sink for the **Logs** page (`ManagementLogs`, fixed messages only) and an
optional OTLP sink that projects every event to a category and drops its message
(`TelemetryLogSink`).

| Area | Source | Events | Gaps found |
| --- | --- | --- | --- |
| Start, pairing | `Program`, `StorePairing` | pairing could not be verified; paired | no start or stop event, no pairing refusal event |
| Scheduler | `HostedScheduler`, `ScheduleDispatcher` | started, stopped, discovery failed, dispatch outcome per occurrence, invalid definition | admission wait not visible; occurrence id only in debug |
| Execution | `TaskExecutionCoordinator` | native state replay failed, content re-evaluation failed, repeated download withheld, notification persistence failures, notification finished | **no task start, no completion, no summary, no feed, no candidate counts, no submission outcome**; no correlation |
| Simulation | `RssSimulations`, `SimulationEndpoints` | simulation started, completed, rejected, cancelled | none needed |
| Import, recovery, readiness | `SeriesImportService`, `RecoveryService`, `NativeReadiness` | failure types, decision recorded | no import completion |
| Shadow, authority | `ShadowService`, `AuthorityService`, certificates | comparison failed, transition recorded, invalidation | no completion or mismatch event, no refusal event |

All existing calls already avoided titles, addresses and exception messages (type names only).
They are kept, except four that the catalogue replaces (recovery recorded, transition
recorded, certificate invalidated, projection stopped). The audit found three exposure
risks, all addressed below: a destination configured under `Serilog:WriteTo` writes past
any redaction; exception messages of HTTP clients can carry the feed address; a title can
carry a newline and forge a line.

## 2. Python FlexGet logs

From a daemon log supplied during design (not in the repository; only a synthetic fixture
is: `tests/Fixtures/logs/python-daemon.log`). Format:
`date time LEVEL component task message`. Observed components: `manager`, `web_server`,
`web_server_daemon`, `scheduler`, `schema`, `db_analyze`, `db_vacuum`, `parser_internal`,
`series.db`, `seen_movies`, `rss`, `task`, `download`, `transmission`.

What it shows: an hourly default schedule, series without numbering, identification modes,
several acquisitions and submissions per run, repeated hourly movie rejections, RSS 521
errors that abort a task, an APScheduler restore failure from a missing module, titles
spread over lines by tracker annotations, and a **passkey in an RSS error message**.

What it cannot show: that every run happened, runs with nothing accepted, candidate
counts and reasons, durations, correlation, notification outcomes, reservation integrity,
duplicate prevention, completed transfers, or that every expected run ran. Silence in a log
is not success. These are the requirements OV1 answers.

## 3. Event catalogue

`src/FlexGet.Api/Observability/OperationalEvents.cs`, catalogue version 1. Every event has
`EventCode`, `EventVersion`, `CatalogueVersion`, `Component` and the properties of its
category; the identities already in use correlate it.

| Code | Level | Required |
| --- | --- | --- |
| `Application.Started`, `Application.Stopping` | Information | `ApplicationVersion` (from build metadata), `InstanceId` |
| `Database.PairingVerified`, `Database.PairingRefused` | Information, Warning | `Outcome` (written when the state changes, not per submission) |
| `Scheduler.OccurrenceCompleted`, `Scheduler.OccurrenceRecoveryRequired`, `Scheduler.OccurrenceDeferred` | Information, Warning | `ScheduleOccurrenceId`, `Outcome`, `ReasonCode`, `DurationMs` |
| `Task.Started` | Information | `ExecutionId`, `Origin` |
| `Task.Completed`, `Task.Partial`, `Task.Uncertain`, `Task.Failed`, `Task.Withheld` | Information to Error | `ExecutionId`, `Outcome`, `DurationMs`, counts |
| `Feed.Captured`, `Feed.FetchFailed` | Information, Warning | `Entries`, `DurationMs`, `Origin`, `ReasonCode` |
| `Candidate.Summary` | Information | `Accepted`, `Rejected`, `Undecided`, `Withheld` |
| `Candidate.Decided` | **Debug** | `EntryId`, `Title`, `Outcome`, `ReasonCode` |
| `Candidate.ParserTimeout` | Warning | `Count` |
| `Filesystem.InventoryCompleted`, `Filesystem.InventoryUnavailable` | Information, Warning | `Provenance` |
| `Submission.Confirmed`, `.AlreadyPresent`, `.DefinitelyNotSubmitted`, `.Uncertain`, `.DuplicatePrevented`, `.Withheld` | Information, Warning | `EntryId`, `Outcome`, `ReasonCode` |
| `Notification.DispatchCompleted`, `Notification.DispatchFailed` | Information, Warning | `Outcome`, `Mechanism` |
| `Import.Completed`, `Projection.Failed`, `Recovery.DispositionRecorded` | Information, Warning | `Outcome`, `ReasonCode` |
| `Filesystem.DependencyChecked`, `.DependencyUnavailable` (OV1.1) | Information, Warning | `Task`, `Status`, `ReasonCode` |
| `Scheduler.OwnershipAcquired`, `.OwnershipUnavailable`, `.OwnershipReleased` (OV1.1) | Information, Warning | `DurationMs`, `PreviousOwner`, `ReasonCode` |
| `Scheduler.OccurrenceClaimed`, `.ClaimObserved` (OV1.1) | Information | `ScheduleOccurrenceId`, `AgeMs`, `Outcome` |

The codes `Shadow.*`, `Validation.*`, `Evidence.RecordingFailed` and `Configuration.Observed` are still
reserved in the catalogue, so that logs of 0.11.0 stay readable. Nothing writes them since S2B and S2C.

Events added in OV1.1 are appended: earlier events keep their identifiers. `Scheduler.OwnershipUnavailable`
and `.OwnershipReleased` are catalogued for the log page; acquisition refusals and releases are
counted by metrics, since the ledger store has no logger when it acquires or releases.

Suggested codes that were not added: `Content.AcquisitionStarted/Completed` (the
acquisition duration is a metric and the outcome is in the submission event),
`Submission.ReservationCreated` and `IntentCreated` (the ledger holds both durably;
logging each would double them), `Scheduler.OccurrenceDue/Claimed/Started` (the dispatcher's
existing debug events cover them), `Content.FallbackCompleted` (counted in the summary).

Correlation: `Task`, `ExecutionId` (the receipt id; a plan already carries the id its
receipt will have), `ScheduleOccurrenceId`, `CaptureId`, `EntryId`, `SeriesId`, pushed with
Serilog's log context, which is isolated per asynchronous flow.

Normalization for comparisons: ignore `@t`, `DurationMs`, `InstanceId`, generated ids
(`exec-…`, `OV…`, `HV…`); compare `EventCode`, `Outcome`, `ReasonCode`, `Task`, counts.

## 4. Destinations and severity

| Destination | Default | Setting |
| --- | --- | --- |
| Console | as configured under `Serilog:WriteTo` (compact JSON in `appsettings.json`, as before) | `FLEXGET_LOG_CONSOLE_FORMAT=text` or `json` replaces it |
| Daily rolling readable file | on when a log folder is known | `FLEXGET_LOG_TEXT_FILE` |
| Daily rolling JSON file | off | `FLEXGET_LOG_JSON_FILE=true` |
| OTLP export | off | `FlexGet:Telemetry:*` (unchanged) |

Folder: `FLEXGET_LOG_DIR`, else `logs` beside the state database (`/app/data/logs` in the
container). Each file is capped by `FLEXGET_LOG_MAX_FILE_MB` (50) per day; beyond it lines are
dropped and counted. Files older than `FLEXGET_LOG_RETAINED_DAYS` (14) are deleted. A
destination that fails is counted and skipped; nothing waits on it, nothing retries, and no
decision depends on it. Destinations configured under `Serilog:WriteTo` are still built, but
as one sub-logger that only the redacting outputs feed; they never receive an event directly.
Levels still come from `Serilog:MinimumLevel`.

In Docker, `compose.yaml` sets `FLEXGET_LOG_DIR` and passes only `FLEXGET_LOG_CONSOLE_FORMAT` and
`FLEXGET_LOG_JSON_FILE` from `.env`. The other settings need an override file that adds them to the
environment of `flexget-api`.

Readable line:

```
2026-03-01 19:49:03 INF task         series_feed  Execution exec-1a… completed in 6200 ms: 3 submitted of 186 entries [exec=1a2b3c4d event=Task.Completed]
```

Information: task start and summary (also with nothing accepted), feed capture, candidate
summary, submissions, notifications. Debug: each candidate decision. Warning: external
failures (feeds), uncertainty, safety refusals, partial outcomes, unavailable evidence.
Error: failed executions and invariant violations. An ordinary rejection is not a warning and
a prevented duplicate is not a safety violation.

## 5. Credentials and line safety

`LogSafety` and `RedactingSink`: every property value, message template and exception passes
through it before any destination. Removed: URL user information; values of credential
parameters (`passkey`, `authkey`, `apikey`, `token`, `password`, `pass`, `rsskey`, `sig`,
`cookie`, `uid` and others), also percent-encoded; `Authorization`, `Cookie`,
`X-Api-Key` and Transmission session headers; bearer and basic credentials; long opaque path
segments of addresses, as trackers put passkeys in paths. Exceptions are replaced by their
type and redacted message, inner exceptions included; their data is dropped. Control
characters, line and paragraph separators and bidirectional overrides are escaped, so a title
renders on one line. The value itself, its identity and its digest are not changed.

Tested with synthetic secrets only, in the console, both files, exceptions, metric tags,
and activity tags.

## 6. Metrics and traces

Meter and activity source `FlexGet.Operations` (System.Diagnostics; no new package). They are
recorded whether or not anything listens; nothing is exported unless telemetry is enabled
with an approved endpoint. Nothing needs Aspire, Grafana, Prometheus or a collector.

| Instrument | Unit | Tags |
| --- | --- | --- |
| `flexget.task.executions`, `flexget.task.duration` | {execution}, s | origin, outcome |
| `flexget.scheduler.occurrences`, `flexget.scheduler.admission.duration` | {occurrence}, s | outcome |
| `flexget.execution.gate.busy` | {refusal} | component |
| `flexget.feed.captures`, `flexget.feed.duration`, `flexget.feed.entries` | {capture}, s, {entry} | outcome, reason |
| `flexget.candidate.decisions`, `flexget.parser.timeouts` | {entry} | decision |
| `flexget.filesystem.observations` | {observation} | provenance |
| `flexget.content.acquisition.duration`, `flexget.content.rejections`, `flexget.content.fallback.rounds` | s, {entry}, {round} | outcome |
| `flexget.submissions`, `flexget.transmission.add.duration` | {submission}, s | outcome, reason |
| `flexget.pairing.verification.duration`, `flexget.pairing.checkpoint.duration` | s | |
| `flexget.notifications` | {notification} | outcome |
| `flexget.projection.failures` | | |
| `flexget.intents.open` | gauge | |
| `flexget.parser.duration`, `flexget.parser.results` (OV1.9) | s, {parse} | parse phase (history, decision, inventory), parse status (success, no-match, operation-limit, input-limit, complexity-limit, invalid, unsupported, cancelled) |
| `flexget.parser.cache` (OV1.9) | {lookup} | hit, miss, reset |
| `flexget.discovery.boundary.unverified` (OV1.9) | {entry} | first cause: reach-unknown, provisional, parser-timeout, unidentified, unsupported-rule, unsupported-path |
| `flexget.filesystem.inventory.duration`, `flexget.filesystem.inventories` (OV1.9) | s, {inventory} | filesystem reason (`FilesystemReasons`) |
| `flexget.ledger.ownership.duration`, `flexget.ledger.ownership` (OV1.9) | s, {event} | acquired, unavailable, released, first-owner, previous-clean, previous-abandoned, previous-unknown |
| `flexget.scheduler.claim.age` (OV1.9) | s | |

Every tag value belongs to a fixed set; anything else is recorded as `other`. No execution,
entry, hash, title, address, series, user or message is ever a tag. The exporter rejects a
point whose tag is not bounded. Activities: `task.execute`, `feed.capture` and `submission`,
exported with their bounded tags only.

Gauges read the ledger only when something collects. A parse answered from the cache has no
duration; only parses that ran are measured. Not instrumented (left out to keep OV1.1 a
correction): a span per parser call, projection duration and backlog, import duration,
retention operations, management history query duration (the ASP.NET request metric covers
it when telemetry is enabled), and logging of ownership refusals and releases (metrics only).

## 8. Comparing with Python logs

`dotnet FlexGet.Api.dll --compare-logs python.log [flexget.json] [--normalized] [--python-offset +01:00]`

Reads a sanitized Python log (multiline records and tracebacks kept together, at most 64 MB,
16 KiB a line) and a JSON log of this application, normalizes both and compares, per task
over the time both cover, the kinds both record: submissions, feed failures, aborted tasks,
starts. Results: equivalent observations, different observed outcomes, missing in either,
incomparable, unrecognized. It writes nothing but its report, executes nothing of the logs,
keeps only redacted details, and influences nothing. Python writes local time without an
offset; give it with `--python-offset`. **Equal submission counts do not show the same
decisions**: that needs the same feed, configuration and history.

## 9. Management log page (contract 2)

`GET /api/management/logs` (signed in) returns at most 500 events retained in memory for the
process: `{contract: 2, dataset: "safe-operational-events", components, items, total, page,
perPage, capacity, retained, dropped, persistent: false}`, each item `{id, timestamp, severity,
component, eventCode, message, task, executionId}`.

The buffer is fed by its own sink with a fixed projection, never a rendered message:

* earlier API events (HTTP requests, hosting, the scheduler worker, RSS simulations) keep
  their fixed sentences and `eventCode` null;
* catalogue events of Information and above are rendered from their catalogue template, every
  text value redacted and escaped, with their component, event code, task and execution.
  Debug events stay in the files. Exceptions, raw properties and other sources never enter.

Owners are kept apart: an event emitted in an execution's flow carries its owner in memory
only (never in any log destination); another owner's events are not returned, and an event
whose owner is not known is returned without its execution, in the field and in the message.
Filters: severity, component (the earlier four and the catalogue's components), and search in
message, event code, task and execution.

The page validates the response by structure, types, lengths, patterns and pagination, and
the contract version, not by the wording of messages; a response of another contract is
reported as such, apart from connection and sign-in failures. Contract 1 (wording validated
by the page, correlation always null) rejected the whole page when the server's simulation
message changed wording.
