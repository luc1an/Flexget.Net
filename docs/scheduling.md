# Schedule definition, validation and occurrence calculation

## Current behavior

The current application
provides durable interval/five-field cron schedules with IANA timezones, an existing
React management interface, explicit standing consent/revocation, immutable revisions,
occurrence history and audited operator recovery acknowledgement at native schema 4.
YAML remains authoritative for tasks. One live definition is allowed per owner/task;
all native management uses existing Identity owner isolation and CSRF protection.

Automatic discovery is active, but creating/enabling a schedule grants no consent.
Admission uses the existing coordinator and shared gate, preserves Transmission
reservations and M6 notifications, and rechecks YAML fingerprint, revision, readiness
and durable authorization. Acknowledgement means review only: it neither proves remote
success nor replays effects. Exact unchanged updates preserve revision/consent; material
changes require deliberate renewed consent.

See [release notes](release-notes.md), [current UI workflows](management-ui.md),
[schema-4 upgrade guidance](upgrading.md) and [deployment](container-deployment.md).
The accepted shutdown limitation remains: ownership cannot be released while admitted
work can continue, so an external supervisor must enforce a hard termination deadline.

The scheduler always runs. `FLEXGET_TRANSMISSION_ENABLED=false` prevents submissions, not discovery: a
due occurrence without valid standing authorization is recorded as blocked (`Unauthorized`) and creates
no execution receipt. Standing authorization cannot be granted while the task is not ready, which
includes disabled execution (`schedule-task-not-ready`).

## Scope and boundary

| Concern | Rule |
| --- | --- |
| Component | `src/FlexGet.Scheduling`, a library with no dependency on the database, HTTP, the filesystem or the network. |
| Dependencies | [Cronos](https://github.com/adamcronos/Cronos) for the expression, [NodaTime](https://nodatime.org) for the timezone database. Both are MIT licensed. |
| Clock | The core evaluator never reads the clock. A current instant is only used when the caller asks for the occurrence after "now", and then it comes from an injected `TimeProvider`. |
| Host timezone | Never used. A cron schedule without an explicit timezone is refused. |
| Persistence | None. The component neither stores nor reads a schedule. |
| Execution | None. The component never acquires a lease, never submits anything and never notifies. |
| Determinism | The same definition and the same reference instant always produce the same occurrences. |

The stage that stores the schedule, the stage that dispatches it and the stage
that bounds the global contention are not part of this component. They consume
the results that are described here.

## The definition

A schedule definition is immutable and carries exactly what a calculation needs.

```csharp
public sealed record ScheduleDefinition(
    string Id, string Task, string Owner, bool Enabled, long Revision,
    ScheduleTrigger? Trigger);
```

| Field | Rule |
| --- | --- |
| `Id` | The stable identity of the schedule. 1 to 64 characters, starts with an alphanumeric character, and continues with alphanumerics or `-`, `_`, `.`, `:`. |
| `Task` | The name of the task that the schedule runs. Not empty, at most 256 characters, no control character. The configuration of the task stays in its YAML file. |
| `Owner` | The identity of the owner of the schedule. Not empty, at most 256 characters, no control character. |
| `Enabled` | Whether the schedule may fire. A disabled schedule has no occurrence. |
| `Revision` | The revision of the definition. Never negative. It lets a caller notice that a definition changed under it. |
| `Trigger` | The trigger of the schedule: an `IntervalTrigger` or a `CronTrigger`. Nothing else. |

A definition carries no secret, no credential and no configuration of the task.

## Interval semantics

An interval trigger is a fixed span of seconds and a fixed UTC anchor.

```csharp
public sealed record IntervalTrigger(long IntervalSeconds, DateTimeOffset AnchorUtc) : ScheduleTrigger;
```

| Rule | Value |
| --- | --- |
| Shortest interval | 60 seconds. |
| Longest interval | 315 537 897 599 seconds, the whole span that a `DateTimeOffset` can express, from the earliest to the latest representable instant. |
| Anchor | A UTC instant. An anchor that carries another offset is refused. |
| Elapsed time | Measured in UTC, never in the local time of the host. |
| First occurrence | Strictly after the reference instant. An instant that is exactly an occurrence is not an occurrence of the next step. |

The occurrences are the whole multiples of the interval after the anchor:

```text
index     = floor((reference - anchor) / interval)
occurrence = anchor + (index + 1) * interval
```

The arithmetic is integer arithmetic on ticks, and it is guarded: an anchor and
an interval that would leave the representable range produce
`schedule-occurrence-overflow` instead of a wrapped number.

The anchor needs room in the **forward** direction only: an anchor at the very
beginning of the representable range is a usable anchor, and the occurrence that
follows it is computed from the anchor itself. An anchor from which no forward
occurrence can be represented is refused with `schedule-anchor-invalid`.

A preview of an interval trigger follows the contract of a preview that is
described below, exactly as a preview of a cron trigger does: when the
representable range ends the search after some occurrences were found, the
preview is a **shorter** one that carries those occurrences, and when the first
occurrence is already outside the range the preview is refused with
`schedule-occurrence-overflow` and carries no occurrence at all.

Because the anchor is always the base of the calculation, the schedule never
drifts. A slow occurrence, a long downtime and a machine that was off for a day
do not move the schedule, and the occurrences that were missed are **not**
replayed: the occurrence after the reference is the next one, not the missed
ones.

## Cron semantics

A cron trigger is a five field expression and an explicit IANA timezone.

```csharp
public sealed record CronTrigger(string Expression, string TimeZoneId) : ScheduleTrigger;
```

### The supported subset

The expression is the classic five field cron expression. There is no seconds
field.

```text
minute hour day-of-month month day-of-week
```

| Field | Range | Syntax |
| --- | --- | --- |
| minute | 0 to 59 | `*`, `5`, `0,30`, `0-15`, `*/15` |
| hour | 0 to 23 | `*`, `3`, `9-17`, `9-17/4` |
| day of month | 1 to 31 | `*`, `1`, `1,15` |
| month | 1 to 12 | `*`, `1`, `1,6` |
| day of week | 0 to 7 | `*`, `1`, `0-5` |

The day of week is 0 for Sunday and 7 for Sunday. 1 is Monday.

The expression is refused when it uses anything outside the subset:

| Refused | Diagnostic |
| --- | --- |
| A field count other than five | `schedule-cron-expression-invalid` |
| A value outside the range of its field, such as a minute of 60 | `schedule-cron-expression-invalid` |
| A range that counts backwards, such as `5-1` | `schedule-cron-expression-invalid` |
| An alias, such as `@daily` | `schedule-cron-syntax-unsupported` |
| A "last" or "nearest" qualifier, such as `L` or `15W` | `schedule-cron-syntax-unsupported` |
| An nth weekday, such as `5#2` | `schedule-cron-syntax-unsupported` |
| A `?` in any field | `schedule-cron-syntax-unsupported` |
| A named month or a named day, such as `JAN` or `MON` | `schedule-cron-syntax-unsupported` |
| Both the day of month and the day of week restricted | `schedule-cron-syntax-unsupported` |

The last rule is the one that keeps the two day fields unambiguous: the meaning
of an expression that restricts both of them depends on the implementation, so
this runtime refuses it rather than give it a meaning of its own.

### The timezone

The timezone is an explicit IANA identifier: either `UTC` or an
`Area/Location` pair such as `Europe/Bucharest` or `America/New_York`. A
Windows identifier such as `Romance Standard Time` is refused, so that a
definition names its timezone the same way on every machine. The timezone of the
host is never a fallback: a definition without an explicit timezone is refused
with `schedule-timezone-missing`, and a timezone that the platform does not
know is refused with `schedule-timezone-invalid`.

The transitions that the calculation uses are the transitions of the **IANA
timezone database that the component carries with it**, not the rules that the
host happens to know. The database is the one of the
[NodaTime](https://nodatime.org) package (`tzdb` 2026f), and it is the same on
every operating system. A schedule therefore produces the same occurrences on
Windows, on Linux and on macOS, and it produces the same occurrences for the
transitions of the past: the day that Samoa skipped on the 30th of December
2011, for instance, has no occurrence, because that day did not exist.

The host timezone is not consulted at all. A definition that names a zone is
answered from the database, and the version of the data is part of the contract
of the component.

### The daylight saving policy

The policy of this runtime is exact:

| Local time | Policy |
| --- | --- |
| Exists once | One occurrence, at the UTC instant of that local time. |
| Does not exist, because the clock jumped over it | **Skipped.** The occurrence of that day does not happen. |
| Exists twice, because the clock fell back | **One** occurrence, at the **earlier** of the two UTC instants. |

The two rules of the repeated hour are the ones that keep a daily schedule from
running twice or from running at the wrong time.

### How the calculation is put together

Two libraries are used, and each one is the authority on exactly one thing.

* [Cronos](https://github.com/adamcronos/Cronos) is the authority on *when* an
  expression fires. It is given a **wall clock** — a local time with no
  timezone attached — and it never learns the zone of the schedule, so it never
  has an opinion about the daylight saving of that zone.
* [NodaTime](https://nodatime.org) is the authority on *what a local time
  means*. It carries the timezone database and it reports, for a local time,
  whether that local time exists, whether it exists twice, and which UTC
  instants it stands for.

The calculation therefore runs in two steps, and neither step duplicates the
work of the other.

1. The expression is matched against the wall clock of the schedule. This finds
   the next local time that the expression matches.
2. The local time is turned into a UTC instant **explicitly**, with the policy
   of this runtime: a local time that the database reports as invalid is
   skipped, a local time that the database reports as ambiguous produces one
   occurrence at the larger of its two offsets, which is the earlier UTC
   instant, and every other local time produces the instant of its own offset.
   The result is accepted only when it is strictly after the reference instant.

A gap and a repeated period are skipped in a single step: the search resumes at
the first local time that follows the gap, or at the end of the repeated
period, so that a day that a zone removed costs one candidate and not a whole
day of them.

The occurrences are carried as UTC instants. The offset of a zone is a
property of the zone and not of the instant, and the historical offsets of the
database carry a precision that a timestamp cannot express.

The arithmetic of the instants is integer arithmetic on ticks, and it is
guarded on both sides: a reference instant at the edge of the representable
range produces a refusal (`schedule-occurrence-overflow`) and never an
exception.

### The bound of the search

The search is bounded by `ScheduleLimits.MaximumCronSearchSteps`, so a schedule
that matches no reachable local time, such as the 30th of February, gives up
instead of spinning.

Three conditions end a search, and they are named apart:

| Condition | Diagnostic |
| --- | --- |
| The calendar of the expression is exhausted: it matches no local time that the runtime can reach after the reference | `schedule-no-further-occurrence` |
| The occurrence lies outside the representable range, because its local time is before the beginning of the range or its instant is after its end | `schedule-occurrence-overflow` |
| The search reached its bound before it found an occurrence | `schedule-search-limit-exceeded` |

The first two are the same kind of condition seen from two sides: the schedule
has no further occurrence that the runtime can name, either because the
expression has no further matching local time, or because the instant of that
local time cannot be represented. The third is different: the search stopped
before it knew the answer.

### The contract of a preview

A preview asks for a number of occurrences and the calculation answers with the
occurrences that it could compute. The contract below is the same for an
**interval** trigger and for a **cron** trigger: the two kinds differ in how
they find the next occurrence, not in how a preview completes.

| Situation | Result |
| --- | --- |
| Every requested occurrence was found | Success, with exactly the requested number of occurrences. |
| The calendar or the representable range ended the search after some occurrences were found | Success, with **fewer** occurrences than were asked for. The occurrences that it carries are valid and strictly increasing. |
| The search ended before any occurrence was found | Failure, with the diagnostic of the condition that ended it. |
| The search reached its bound | Failure, with `schedule-search-limit-exceeded`, and **no** occurrence at all: a search that stopped at its bound never yields a partial success. |

A caller that needs exactly *n* occurrences therefore checks the number of the
occurrences that it got: a shorter preview is a preview that reached the end of
the range, and it is not an error. A refused preview is never mistaken for a
complete one, because a refusal carries no occurrence at all.

The occurrences that a shorter preview carries are always valid instants: they
lie inside the representable range, they lie after the reference instant and
they are strictly increasing, whether they come from an interval trigger or
from a cron trigger.

## Validation and diagnostics

Every refusal is a stable code. A code names a condition and never names a
value: a diagnostic carries no task name, no owner, no cron expression, no
timezone, no secret and no configuration of the task.

| Code | Condition |
| --- | --- |
| `schedule-task-missing` | The definition does not name a task. |
| `schedule-task-invalid` | The task name is too long or carries a control character. |
| `schedule-owner-missing` | The definition does not name an owner. |
| `schedule-owner-invalid` | The owner identity is too long or carries a control character. |
| `schedule-id-invalid` | The identifier is missing, too long or not usable. |
| `schedule-revision-invalid` | The revision is negative. |
| `schedule-trigger-missing` | The definition carries no trigger. |
| `schedule-trigger-unsupported` | The trigger is of a kind that is not supported. |
| `schedule-interval-below-minimum` | The interval is shorter than 60 seconds. |
| `schedule-interval-overflow` | The interval is longer than the representable range. |
| `schedule-anchor-invalid` | The anchor is not a UTC instant, or it leaves no room for an occurrence. |
| `schedule-cron-expression-invalid` | The expression is not a usable five field cron expression. |
| `schedule-cron-syntax-unsupported` | The expression uses a feature outside the supported subset. |
| `schedule-timezone-missing` | The definition does not name a timezone. |
| `schedule-timezone-invalid` | The timezone is not an available IANA timezone. |
| `schedule-preview-count-invalid` | The requested number of previewed occurrences is outside the allowed range. |
| `schedule-disabled` | The schedule is disabled and therefore has no occurrence. |
| `schedule-occurrence-overflow` | The occurrence lies outside the representable range. |
| `schedule-no-further-occurrence` | The calendar of the schedule is exhausted: it has no occurrence after the reference instant. |
| `schedule-search-limit-exceeded` | The search for the occurrence reached its bound before it found one. |

Validation reports **every** condition of a definition, not only the first one.
A calculation that is refused carries the diagnostics of the reason and no
occurrence at all. A malformed definition never throws: a scheduler can never be
stopped by a bad definition.

## The calculation API

```csharp
public interface IScheduleEvaluator
{
    ScheduleValidationResult Validate(ScheduleDefinition definition);
    ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition, DateTimeOffset referenceUtc,
        CancellationToken cancellation = default);
    ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition,
        CancellationToken cancellation = default);
    ScheduleCalculationResult GetUpcomingOccurrences(ScheduleDefinition definition, DateTimeOffset referenceUtc,
        int count, CancellationToken cancellation = default);
}
```

| Method | Behaviour |
| --- | --- |
| `Validate` | Reports every condition that makes the definition unusable. |
| `GetNextOccurrence` | The first occurrence strictly after the reference instant. |
| `GetNextOccurrence` without a reference | The first occurrence strictly after the current instant of the injected `TimeProvider`. |
| `GetUpcomingOccurrences` | A bounded number of upcoming occurrences, in ascending UTC order, of an interval trigger or of a cron trigger. The count is between 1 and `ScheduleLimits.MaximumPreviewCount` (100). A preview may be **shorter** than the count that was asked for when the calendar or the representable range ends the search; it is never longer and never incomplete without a refusal. |

The calculation accepts a cancellation token and checks it between the steps of
the search, so a caller that is shutting down stops waiting.

### The reference at the edge of the range

The reference instant is read in the local time of the zone of the schedule,
because the expression matches local times. A reference whose local time lies
before the range that the runtime can express — the first instants of the year
1 in a zone that is behind UTC — is therefore clamped to the beginning of that
range, and **the boundary of the range is a candidate of its own**: an
occurrence that lies exactly on it can still be strictly after the reference.
A reference whose local time is representable keeps the ordinary exclusive
semantics, and the occurrence of the minute that the reference is in is never
repeated.

## What this component deliberately does not do

| Not implemented | Why |
| --- | --- |
| Storage inside the evaluator | The evaluator stays pure. Stage 2 persistence is provided by the native execution ledger, as described below. |
| A hosted scheduler and its timers | The dispatch of an occurrence is a later stage. |
| Replay of missed occurrences | A missed occurrence is not replayed; the schedule resumes with the next one. |
| Bounded waiting under global contention | The contention policy is a later stage and does not belong to the calculation. |
| Any change to the execution, the reservations, the ordering, the submission or the notifications | The component is pure and is not allowed to change the behavior of an execution. |

## Stage 2: durable native schedule ledger

Stage 2 adds persistence, not automatic execution. `IScheduleRepository` is a
storage contract in the pure scheduling library. Its implementation is the
`ExecutionHistoryStore.Scheduling.cs` part of the existing execution store.
The DI registration resolves the **same instance** as `IExecutionHistoryStore`.
There is no second database, ownership lock, hosted service, polling loop,
HTTP endpoint, YAML writer, or execution coordinator integration.

### Storage and migration

All scheduling tables are in `FLEXGET_EXECUTION_DB` (normally
`executions.sqlite`), under the existing canonical-path OS ownership handle.
The imported Python database is never opened for scheduling writes. The
native schedule schema is version 2; transactional, idempotent initialization
runs after the existing execution tables are created and before normal ledger
recovery. A newer unknown schedule schema fails closed. Failed schedule DDL
rolls back as a unit. Existing execution, reservation and notification rows
are not migrated or rewritten by schedule initialization.

Version 1 upgrades transactionally by adding the cross-revision unique instant
index and advancing the schema version. Existing occurrence IDs, revision
snapshots and audit are preserved. If a version-1 database already contains
multiple claims for one schedule/instant, upgrade fails with
`schedule-occurrence-identity-conflict` and rolls back without deleting or
coalescing evidence. Resolving such conflicting historical outcomes requires
explicit operator review; Stage 2 implements no automatic repair.

| Table | Stored information and constraints |
| --- | --- |
| `schedule_schema` | Singleton schema version. |
| `schedule_definitions` | Globally unique stable ID, owner, exact case-sensitive task name, current revision, UTC creation/modification ticks and optional deletion ticks. |
| `schedule_revisions` | Immutable snapshots keyed by `(schedule_id, revision)`: enabled flag, trigger kind, interval seconds/UTC anchor ticks or cron expression/IANA timezone, configuration fingerprint, modification/deletion ticks. Foreign key to the definition. |
| `schedule_occurrences` | Stable ID, immutable claim-time revision, scheduled UTC ticks, owner/task/fingerprint snapshot, distinct state, claim/transition ticks, optional unique execution ID and structured reason. Unique `(schedule_id, scheduled_ticks)` across all revisions, with a foreign key to the recorded revision. Running/finished/reconciliation states require a non-null execution reference; that reference has a foreign key to `executions`. |
| `schedule_transitions` | Append-only repository audit keyed by `(occurrence_id, sequence)`: previous/new state, UTC transition ticks, reason and execution reference. Claim and audit insertion are atomic. |

Indexes are `schedule_active_task`, a unique partial index on `(owner, task)`
for non-deleted definitions; `schedule_owner` on `(owner, id)`; and
`schedule_recovery` on `(owner, state, id)`; and the unique
`schedule_occurrence_instant` on `(schedule_id, scheduled_ticks)`. Primary/unique constraints also
index revision, occurrence and transition identities. Foreign keys are enabled
by the common `ExecutionHistoryStore.Open()` path, including connections used
for receipt writes and read-only access, not only schedule-specific connections.
There are no APScheduler/Python table replicas.

All instants use exact integer .NET UTC ticks, including subsecond scheduled
instants; interval/cron fields are stored separately without lossy conversion.
The configuration fingerprint must be a canonical lowercase 64-digit SHA-256
digest supplied by the caller. Raw YAML, expanded configuration, URLs and
credentials are not accepted as fingerprints and are never stored here.
Stage 3 must obtain this digest from the authoritative source snapshot; the
repository cannot authenticate arbitrary caller-provided configuration evidence.

### Repository API and revision policy

`CreateSchedule` requires revision 1. `UpdateSchedule` treats the supplied
definition revision as the expected current revision and allocates the next
revision itself. All changing updates, including fingerprint, disable and
reenable changes, create a snapshot. An exactly unchanged update is a no-op:
it preserves revision, timestamps and the interval anchor. Stale revisions
are rejected even for an otherwise unchanged update. Revision overflow is
rejected rather than wrapping.

Owner, ID and task binding are immutable. Renaming/rebinding requires deleting
the old definition and creating a new ID. `DeleteSchedule` is an atomic new,
disabled revision plus a tombstone. IDs are never reused; a different ID may
subsequently take the released owner/task binding. Disabled definitions still
occupy their binding. Old revisions, claims and audit remain readable after
disable, edit or deletion; no historical occurrence is rewritten.

`GetSchedule`, `GetScheduleRevision`, `ListSchedules`, `GetOccurrence` and
`GetOccurrenceTransitions` are owner-scoped. Lists use stable ID keyset
pagination, with pages of 1-100 records. IDs are ordered ordinally, not by
scheduled time. `GetSchedule` hides tombstones unless explicitly requested.
History retrieval by revision remains available. Read-only ledger instances
can inspect an already upgraded database, but cannot initialize or mutate it.
On a pre-Stage-2 or version-1 database, read-only receipt access remains usable;
scheduling operations deterministically report `schedule-schema-upgrade-required`
instead of a missing-table exception. They never upgrade the database. An unknown
newer version is rejected with `schedule-schema-unsupported` by schedule reads.

Predictable mutation conflicts throw `ScheduleLedgerException` with a stable
`schedule-*` code; SQLite/I/O failures propagate. Claim results distinguish
`Claimed`, `Existing`, `NotFound`, `Deleted`, `Disabled`, `RevisionConflict`
and `FingerprintConflict`. Named `ScheduleLedgerCodes` constants preserve all
existing diagnostic values. Errors never become false successful writes.

### Atomic claim and occurrence identity

Claim exclusivity is `(schedule ID, scheduled UTC ticks)` across **all**
definition revisions. New public IDs are deterministic invariant-culture strings
`occ2-{scheduleId}:{ticks}`. The distinct prefix prevents collisions with legacy
revision-bearing IDs when a schedule ID contains a colon. Revision remains an immutable occurrence attribute
and a foreign key to its original definition snapshot, not an opportunity to
claim the instant again. Existing version-1 IDs retain their spelling during
upgrade so audit/correlation references stay intact. A different ID spelling
cannot bypass the SQLite unique instant index. Changing, disabling or reenabling
a definition never authorizes a second claim for an already claimed instant,
including finished, skipped or interrupted occurrences.

`ClaimOccurrence` uses one immediate SQLite transaction:

1. Look up the owner-scoped occurrence key, including historical/terminal keys.
2. If it exists, return `Existing` with its original revision, fingerprint,
   state and audit unchanged, regardless of the supplied revision or new
   fingerprint. This is observation only; it never authorizes execution.
3. Read the definition head and verify owner, current revision, non-deletion,
   enabled state and fingerprint.
4. Insert the claimed occurrence and its first audit transition together.
5. Check cancellation and commit.

Stale revision policy: a structurally valid request for an already claimed
instant is observational and returns the original record even when the caller
has a stale revision or the schedule is disabled/deleted. An **unclaimed** instant
requires the current revision and matching fingerprint; stale/future revisions
are rejected with `RevisionConflict`. An unclaimed instant at the current
disabled revision returns `Disabled`.

Duplicate callers cannot create two claims or overwrite an outcome. The
immediate transaction serializes a claim against definition edits and deletes:
either the old claim commits before the edit and remains historical, or the
claim observes the edit and is rejected. Distinct scheduled instants can both
be claimed, since **a claim does not prove execution**. Dispatch concurrency
and same-task execution exclusion belong to Stage 3 and later, not this store.
The caller supplies an occurrence calculated by the Stage 1 evaluator; Stage 2
does not evaluate due times, validate that a supplied instant matches a trigger,
create cursors, or contact active YAML sources. Explicit repository claims may
predate definition creation: this is an auditable storage operation, not automatic
catch-up. It creates only the specific requested reservation. Stage 3 must enforce
the approved skip-missed-occurrences policy before making automatic claims.

### States, audit and recovery inspection

States are `Claimed`, `Running`, `Finished`, `Skipped`, `Blocked`, `Interrupted`
and `ReconciliationRequired`. They are not interchangeable. Stage 2 permits
only explicit `Claimed -> Skipped/Blocked/Interrupted` transitions, with a
structured enum reason and an expected-state check. Each state update and its
audit insert commit together. Terminal state resets, retry-to-claimed and all
execution-dependent transitions are rejected. A shutdown rejects new schedule
mutations through the existing execution admission lease, while an admitted
transaction retains ownership until it finishes.

`InspectScheduleRecovery` reads unresolved `Claimed`, `Running`, `Interrupted`
and `ReconciliationRequired` records with keyset pagination. It does not change
them. A restart leaves a committed unexecuted claim **Claimed**. Repeated
inspection/restarts do not turn reservations into execution or automatically
convert every claim to interrupted. Finished/skipped/blocked records remain
readable and duplicate claim attempts still return `Existing`.

`Interrupted` is an **unresolved audited state requiring explicit operator
acknowledgement**, not a successful/failed terminal execution result. This applies
even when the interruption occurred before execution and the receipt is null.
Stage 2 preserves it in recovery inspection and offers no acknowledgement or
reconciliation operation. A future explicit acknowledgement must append audit
without changing identity, erasing history or permitting the same instant to
be claimed again. It must distinguish pre-execution evidence from uncertain RPC
or notification outcomes. No implicit acknowledgement happens on restart.

No recovery path submits to Transmission, delivers notifications, invokes the
coordinator or retries an occurrence. An interrupted pre-execution claim remains
visible for operator inspection and cannot be reclaimed. Stage 3 must use durable
receipt evidence to decide the status of execution-dependent occurrences.
Schedule time metadata uses an injected `TimeProvider`; backward clock changes
cannot move a definition/occurrence modification timestamp backward.

Cancellation is checked before work, while reading lists/audits and immediately
before mutation commit. Cancellation observed before commit rolls back all
transactional writes. Synchronous SQLite lock waits are bounded by a five-second
schedule connection timeout; cancellation is cooperative between SQL operations,
not a guarantee of instantaneous interruption of an in-flight SQLite operation.

### Required Stage 3 handoff

Stage 2 intentionally exposes no method that can transition a claim to running
or finished. Stage 3 must add one transaction that revalidates the schedule
generation/enablement and source evidence, enforces task activity, inserts the
initial execution receipt and any opened notification registration, and changes
the occurrence to running with its receipt reference and audit. None may become
durable independently. Existing `Save`/`BeginRegistration` methods open their own
connections; calling those methods from inside a new claim transaction is **not**
an atomic handoff. Factor transaction-aware persistence within the same store.

The internal `InsertScheduleTransition` persistence primitive now accepts an
optional execution ID and verifies that a supplied receipt exists under the
occurrence's owner before writing correlation into the audit row. Stage 2
callers continue to supply null and the public transition restrictions are
unchanged. This primitive does not create receipts, change occurrence state,
or authorize execution. Stage 3 must combine it with the receipt and state
updates in the same transaction.

Only after that commit may the existing coordinator execute. Keep M4 reservation
ownership/uncertain-RPC rules, M5 numeric source order and M6 notification
registration/delivery/recovery unchanged. Recovery must never resubmit or
redeliver just because occurrence finalization was interrupted. No exactly-once
remote delivery guarantee is implied by this ledger.

### Python FlexGet behavioral compatibility

The reference is FlexGet **3.22.6**, matching `UpstreamReferenceVersion`, and
its locked APScheduler **3.11.3** dependency. Reviewed upstream implementation:
`flexget/components/scheduler/scheduler.py` (`job_id`, `setup_jobs`,
`setup_scheduler`, `run_job`) and `scheduler/api.py`. The public behavior is
documented at <https://flexget.com/Plugins/Daemon/scheduler>. Schema compatibility,
Python job deserialization, database import and database migration are excluded.

The fixture `tests/Fixtures/scheduling-reference.json` records interval and cron vectors obtained from the pinned upstream scheduler, and the tests verify them after real native SQLite round trips.

| Python behavior | M7 support/boundary |
| --- | --- |
| Unchanged configured jobs are retained; intervals retain phase | Preserved by no-op updates and exact persisted anchors. |
| Schedule edits replace the configured job identity | Native revision generations preserve old occurrences rather than rewriting them. |
| Disabled scheduling does not launch jobs | Disabled definitions reject fresh claims; existing claims are retained for inspection. |
| Ordinary fixed UTC intervals and the supported cron field subset | Behavioral reference vectors cover these calculations after persistence. Python weekday names/numeric conventions are explicitly translated in vectors; no YAML parser/import is introduced. |
| Initial APScheduler queries may include a matching reference instant | Native Stage 1 next-occurrence queries remain strictly exclusive. Reference vectors compare future instants from between boundaries; Stage 2 preserves the approved evaluator contract rather than changing it. |
| Implicit all-tasks hourly schedule; wildcard/multiple task groups | Not activated by this native per-task persistence stage. Python-compatible configuration translation remains future work. |
| Multiple overlapping schedules for the same task | Native M7 requires one live definition per owner/task. |
| Local host timezone, jitter, year/week fields, extended cron forms | Outside the approved explicit-IANA deterministic Stage 1 subset. |
| Coalesced downtime catch-up with a one-day grace period | Differs intentionally from approved M7 skip-missed-occurrences behavior; Stage 2 implements neither dispatch nor replay. |
| Python's job database, in-memory API IDs and serialized jobs | Not copied. Native stable identities and atomic claim/receipt guarantees take precedence. |

These limitations are explicit; Stage 2 does not silently reinterpret unsupported
Python configuration as native scheduling. The existing manual execution path
and operator YAML remain unchanged.

## Stage 3: execution coordinator integration

`ITaskExecutionCoordinator.ExecuteScheduled(ScheduledExecutionOwner owner,
ScheduleClaimResult claim, CancellationToken cancellation)` accepts only a fresh
`Claimed` result and its exact persisted occurrence. `Existing` is observation,
never dispatch permission. The owner is the existing ASP.NET Identity user ID;
there is no browser dependency, HTTP `confirm` flag, new identity store or new
execution engine. No HTTP scheduling endpoint is added.

`IScheduledExecutionAuthorization.IsAuthorized` is the standing-consent boundary.
It must verify a current, revocable owner/schedule/revision grant. At Stage 3, the
production implementation checked the existing Identity account and lockout status
but **always denied**, pending a durable standing-consent mechanism. Account
existence, a cookie and a previous manual confirmation do not grant consent.
Stage 5A below supplies authenticated grant creation/revocation and a durable
production verifier. The verifier runs after global-gate admission and again
immediately before the durable receipt handoff; the handoff now also checks the grant.

### Fresh validation and dispatch window

Manual and scheduled execution use the same `ExecutionGate`. Manual admission
retains its existing immediate busy response; scheduled admission waits at most
five seconds, then atomically records `Claimed -> Blocked (Busy)`. Cancellation
before dispatch records `Skipped (Cancelled)`. No second queue is introduced.

On the existing thread-affine source worker, dispatch reloads the active YAML,
resolves the exact task name, expands templates and uses the existing readiness
evaluator. The 50-task readiness limit and existing plugin, source, filesystem
and Transmission validation remain applicable. Missing, malformed, unsupported
or disabled tasks cannot produce a receipt. Notification readiness remains
secondary and never blocks task execution.

Stage 3 fingerprint policy is deliberately conservative: lowercase SHA-256 of
the **exact active YAML file bytes**, including templates, comments and task
ordering. No YAML or credentials are persisted as fingerprint evidence. Any byte
change requires an updated persisted schedule revision; callers must calculate
the same digest when storing a definition. Fingerprints are checked again before
handoff and before entering the existing execution loop. Imported-source leases
prevent source replacement while held; mounted files are re-read, and existing
per-candidate evidence checks remain in force.

Inside the write transaction, dispatch rechecks the schedule head, owner, task,
enabled/deleted state, immutable claim revision and fingerprint. The occurrence
must match the Stage 1 trigger, be due, be no more than one minute old, and have
been claimed within one minute. Future instants and instants preceding definition
creation are rejected. This bounded dispatch grace is not missed-occurrence
discovery or downtime replay. The store uses its injected clock for these checks.
Stages 4/5 must apply this policy when calculating and claiming due occurrences.

### Atomic authorization boundary

`ExecutionHistoryStore.BeginScheduledExecution` uses one immediate SQLite
transaction, one connection and the existing ledger ownership lease. It validates
the exact unconsumed claim and current definition, inserts a fresh running receipt
in `executions`, opens any required M6 notification registration, links the receipt
and changes the occurrence to `Running`, then inserts the correlated audit row.
Cancellation is checked before commit. A failure rolls back every write. Receipt
IDs are inserted rather than upserted; existing receipts, including receipts owned
by another user, cannot be reused to authorize dispatch.

**That commit is the durable scheduled execution authorization point.** Configured
feed fetching, torrent acquisition, state replay, RPC and notification delivery
start afterwards. The manual path retains its existing authorization boundary:
fresh configuration validation followed by the initial running receipt `Save`.
For both paths Transmission still reserves every identity before submission,
persists `submitting` before `Add`, and retains reservations for uncertain RPCs.
Canonical numeric candidate order and M4/M5 idempotency behavior are unchanged.

### Outcomes, recovery and acknowledgement

| Transition | Evidence / policy |
| --- | --- |
| Claimed -> Blocked | Standing authorization denied, missing/invalid task, or execution gate timeout; no receipt or effects. |
| Claimed -> Skipped | Disabled/deleted/changed schedule, changed fingerprint, invalid/expired instant, or pre-dispatch cancellation. |
| Claimed -> Running | Only the committed atomic receipt handoff. |
| Running -> Finished | A terminal execution outcome with finish timestamp and no unresolved entry or notification evidence. Known failed executions finish with a `partial` receipt; Finished does not mean successful. |
| Running -> ReconciliationRequired | Uncertain Transmission/notification evidence, an exception after handoff, or restart with an unresolved running occurrence. Never retryable automatically. |

The existing engine persists task completion together with M6 notification intents
before notification delivery. The occurrence remains Running during delivery.
`FinishScheduledExecution` then writes the final receipt, occurrence state and audit
in one transaction, checking both reported outcomes and durable notification
registration/attempt states. Pending, in-progress and interrupted notification
evidence cannot become Finished. A known notification failure stays separate from
the task outcome. Registration fallback and delivery failure rules remain M6 rules.

| Crash boundary | Durable recovery result |
| --- | --- |
| Before receipt transaction | Claimed, no receipt; inspection only. |
| During receipt transaction | SQLite rollback restores Claimed with no partial receipt, registration or audit. |
| After commit, before evidence/execution | Running receipt exists; restart audits ReconciliationRequired. |
| During execution | Existing execution and reservation recovery preserves its evidence; scheduling becomes ReconciliationRequired. |
| After external effects, before finalization | ReconciliationRequired; recorded effects are retained, missing remote evidence is never invented. |
| After finalization transaction | Finished or ReconciliationRequired is retained unchanged. |

Restart processes Running occurrences once, after existing receipt/notification
recovery. Repeated inspection and restart do not append duplicate transitions.
Claimed, Blocked, Skipped, Finished and existing ReconciliationRequired states
remain distinct. Nothing invokes execution, resubmits a torrent or redelivers a
notification during recovery. Completion of the task receipt alone is insufficient
to infer that a scheduling finalization or notification completed.

The historical Stage 3 `IScheduledExecutionStore.AcknowledgeScheduledRecovery(owner, occurrenceId,
expectedState)` explicitly appends an `OperatorAcknowledged` same-state audit for
Claimed, Interrupted or ReconciliationRequired. Management must authenticate that
Identity owner. It does not supply remote evidence, declare success, erase recovery
records, reset the occurrence or allow replay. An acknowledged pre-execution claim
is barred from dispatch. There is no management endpoint in this stage. M4 remote
reconciliation and M6 explicit notification recovery remain separate operations.

Stage 5 must add a lifecycle that retires acknowledged occurrences from the active
recovery queue while preserving their immutable occurrence identity, receipt evidence
and complete audit history. Stage 3 deliberately leaves acknowledgement and recovery
queue membership unchanged; acknowledgement alone does not resolve remote uncertainty.
Stage 5B below supersedes this unversioned method and supplies durable queue retirement.

Concurrent dispatchers that validated the same claim may later observe
`schedule-state-conflict` at handoff or while recording a rejection. That expected
conflict returns the current owner-scoped occurrence without modifying the winning
dispatcher's state or audit. Unexpected SQLite failures remain storage failures.

The admitted execution keeps its ownership lease through post-handoff error handling.
If shutdown admission rejects `RequireScheduledReconciliation` with
`execution-ledger-stopping`, the coordinator rethrows the original execution failure
with its stack preserved. It logs that reconciliation was **not persisted** and leaves
the durable receipt and Running occurrence for restart recovery. It never reports
that occurrence as a known failure or claims a reconciliation transition committed.

Schedule edits, disablement and tombstones before handoff are checked again under
the immediate transaction. After handoff the existing execution owns its receipt;
later revisions cannot reclaim its `(schedule_id, scheduled_ticks)` instant.

## Stage 4: hosted discovery and serialized dispatch

`HostedScheduler` replaces the inert worker registration with a dedicated .NET
`BackgroundService`. It shares the existing `ExecutionHistoryStore`, ownership
handle, `IScheduleRepository`, Stage 1 evaluator and Stage 3 coordinator. There is
no new database, execution engine, authorization system or schema version.
`IScheduleDiscovery` is an internal, host-only identity paging interface implemented
by the same store. It adds no cross-owner HTTP access or management API.

### Startup, shutdown and recovery

Resolving the hosted service first constructs the shared ledger. Its constructor
finishes native schema initialization, M6 receipt/notification recovery and Stage 3
scheduled occurrence recovery before the dispatcher can be initialized.
`StartAsync` verifies ledger ownership and sets the initial observation point to
the current injected UTC clock **after recovery**. The first poll is delayed by
the configured interval. No occurrence at or before that startup point is eligible,
including an occurrence just before startup that still lies in the one-minute
Stage 3 window. Every restart establishes a new observation point; downtime is
never scanned for replay. Claimed occurrences from a prior lifetime are not
submitted to the coordinator. Recovery remains idempotent and never contacts a
remote service.

The loop links its token to both `BackgroundService` cancellation and
`IHostApplicationLifetime.ApplicationStopping`, so it stops admitting new claims
when shutdown begins, rather than waiting for its hosted-service stop order.
Cancellation is checked at discovery, between schedules, before claim and before
dispatch; repository cancellation is also checked before claim commit. A claim
admitted before cancellation may remain Claimed if dispatch has not begun. It is
not retried on restart. An admitted coordinator call is awaited with the same
token. Standard hosted-service stopping waits until completion or the host shutdown
deadline. That deadline does **not** bound subsequent synchronous service-provider
disposal: ledger disposal must still wait for admitted leases, as explained below.
There are no fire-and-forget dispatch tasks.

### Shutdown deadline boundary and unresolved operational limitation

The Stage 4 O1 review finding remains an architectural limitation: a managed
in-process execution that ignores cancellation can prevent graceful process shutdown
indefinitely. The scheduler's `BackgroundService.StopAsync` honors the host's stop
token/deadline, but `Program` uses `app.RunAsync()`, which subsequently disposes the
host and DI provider. `ExecutionHistoryStore.Dispose()` calls
`ExecutionLedgerOwnership.Dispose()` synchronously. That call closes execution
admission and waits until every execution/mutation lease has ended before disposing
the canonical-path ownership handle.

The ownership wait intentionally remains unbounded. Adding a timeout and closing
the handle would permit a second process to recover and execute while the old
execution could still submit torrents or notifications. Keeping only the handle
alive while returning from ledger disposal is insufficient: the DI provider could
then dispose the ledger and other resources still being used by admitted work.
Throwing on timeout or abandoning an awaited disposal task does not make that
resource lifetime safe. The host deadline cannot revoke arbitrary managed code's
ability to execute. No timeout-based lock release, thread abortion, forced disposal
or false completion/reconciliation transition has been introduced.

The smallest safe lifetime correction is an **external supervisor around the whole
existing API process** (for example its container/service supervisor), rather than
an in-process timeout in the ledger. Its grace budget must allow the configured
host shutdown timeout and a finite drain allowance, then enforce any hard deadline
at the process boundary. It must wait for actual process exit before considering
the old executor stopped or restarting it. Only the OS ending the process can
revoke an unresponsive executor's ability to run while also releasing its ownership
handle. Another process is still refused ownership until the old handle closes.
This is a proposed deployment/lifetime correction; this change does not add a
production process-termination mechanism or claim that graceful shutdown is bounded.

If the API must stay available while an executor is independently stopped, the
larger architectural alternative is a supervisor-owned execution process holding
the ledger lock and running the existing coordinator. The parent must never take
that worker's lock away. Such isolation must preserve the same receipt engine,
ownership, grants and recovery contracts; it is not part of this correction or
Stage 5 management.

Cooperative executions release their leases, permit DI disposal to finish and close
the lock normally. Until an uncooperative execution ends or its process exits,
ownership and resources remain retained and competing processes are excluded.
An admitted execution may still persist evidence while disposal waits; cancellation
alone proves neither remote failure nor success. After actual process exit or drain,
the next owner runs normal M6 and scheduled recovery. A pending/submitting outcome
remains uncertain, its reservation is retained, an interrupted notification is
never redelivered automatically, and a Running occurrence becomes audited
ReconciliationRequired. Nothing is marked Finished merely because shutdown began.

Regression tests use independent real host processes, explicit cancellation and
deadline barriers, and real SQLite ledgers. They demonstrate cooperative drain,
an execution deliberately ignoring cancellation after `StopAsync` returns, continued
admitted ledger access with ownership exclusion, eventual drain or abrupt process
exit, and idempotent receipt/notification/occurrence recovery. Pending-effect
evidence in these tests is injected; no remote outcome is invented. Watchdog timeouts
only fail a stuck test; elapsed wall-clock time does not decide the assertions.

### Polling, bounds and deterministic order

`FLEXGET_SCHEDULER_POLL_SECONDS` is an integer from 1 through 30, with a default
of **10 seconds**. Invalid values fail startup with
`scheduler-poll-interval-invalid`. `Task.Delay` uses the injected `TimeProvider`;
there is no `Thread.Sleep`, periodic tick accumulation or separate execution queue.
The next delay begins after the current page, including its executions, completes.

Each poll reads at most **100** `(schedule ID, owner)` identities in ordinal
schedule-ID order using a primary-key keyset cursor. Disabled definitions and
tombstones consume page positions, keeping both returned data and database row
visits bounded. Their current state is checked before evaluation. The cursor wraps
after the last page (an exact multiple of 100 takes an additional empty poll).
New IDs behind the cursor become visible on the next round; IDs ahead of it can
be observed in the current round. One malformed revision cannot prevent other
identities in the page from being read.

Memory is bounded by one page, one current definition and one admitted dispatch.
There is no dictionary or pending list growing with schedule or occurrence count.
Large installations trade timeliness for this bound: a round takes at least
`ceil(schedule count / 100)` polls, plus execution time and any final empty poll.
Ticks that become too old while waiting for their turn are not queued or claimed.

Only one coordinator call runs at a time. Simultaneously due schedules are
considered in ordinal schedule-ID order across all owners, not discovery race order.
Manual and scheduled operations still share Stage 3's global execution gate and
five-second contention policy. The host does not bypass reservations, source
validation, receipt handoff or notification durability.

### Occurrence selection and clocks

The dispatcher retains constant-size observation metadata: the start of the
previous completed discovery round, the current round's start, a keyset cursor and
a nondecreasing UTC high-water mark. The initial reference is startup time.
For each current enabled definition it computes an exclusive lower bound:

```
max(previous round start, current revision modification time, now - one minute)
```

It calls Stage 1 `GetNextOccurrence` once with that reference. A result is eligible
only when it is due and younger than one minute. Supported triggers cannot produce
more than one instant in this half-open minute: interval periods and cron
resolution are at least 60 seconds. Historical occurrences are jumped over before
evaluation, never enumerated and never represented by manufactured claims.
Interval anchors, cron parsing, IANA zones and DST behavior all remain Stage 1
semantics.

Ordinary polling jitter is tolerated because the reference is the previous round's
start, rather than the current poll's instant. Long execution or a forward clock
jump discards expired history but may admit the single fresh tick in the current
window. There is no missed-tick backlog. While UTC is behind the high-water mark,
discovery is deferred; observations do not move backward. Durable cross-revision
uniqueness additionally prevents repeated instants from authorizing execution.

The one-minute lower edge is intentionally exclusive, slightly stricter than the
Stage 3 store's inclusive maximum age, so polling never claims an already-expiring
request. Time is checked again immediately before claiming. Time spent waiting on
SQLite or the execution gate can still expire an admitted request; Stage 3 then
records its existing skipped/blocked outcome without external effects.

### Changes, claims, authorization and diagnostics

Every page identity is resolved through the authoritative owner-scoped repository.
Definitions are validated with Stage 1, then re-read immediately before claim. A
revision, fingerprint, enabled-state or tombstone change causes that candidate to
be abandoned. New and reenabled schedules use the current revision modification
time as an additional lower bound; an old revision does not authorize a past tick.
The host calls `IScheduleRepository.ClaimDueOccurrence`, a due-only entry point
sharing the exact Stage 2 `ClaimOccurrence` transaction implementation. The general
Stage 2 method retains its explicit historical/future reservation contract.
The shared transaction checks revision, owner/task binding and fingerprint against
the head, covering changes after the re-read. The due-only entry point additionally
checks the live clock after acquiring the write lock and again before commit. A
request expiring during contention or transaction work rolls back occurrence and
audit together with `schedule-dispatch-expired`, logged as an ordinary skipped
candidate. Owner/task bindings remain immutable; rebinding needs a new definition.

Only `ScheduleClaimStatus.Claimed` reaches
`ExecuteScheduled(new ScheduledExecutionOwner(persistedOwner), claim, token)`.
Existing and all other claim observations are diagnostics, not permission to run.
There is no automatic retry of a claimed, blocked, finished or unresolved instant.
Stage 3 reloads active YAML, checks readiness and fingerprint, verifies standing
authorization twice, and performs its atomic receipt handoff. Removed/invalid YAML,
revocation and unapproved Transmission settings retain Stage 3 outcomes.

**Stage 4 shipped with production scheduled execution denied pending standing
grants; Stage 5A below supplies them.** The hosted service discovers, evaluates and
claims due ticks; the production verifier blocks dispatch without a valid grant. There is no
allow-all verifier, hardcoded owner, browser confirmation or automatic consent.

Startup and shutdown are informational logs. Routine empty polls are not errors.
Claim observations (Existing, Disabled, revision/fingerprint conflicts, etc.) and
definition changes are debug diagnostics. Invalid definitions and evaluation
failures are warnings carrying evaluator diagnostic codes. Repository, claim and
dispatch exceptions are errors with phase/category and stable code or exception
type, never exception text, URLs, raw YAML, credentials or notification payloads.
Per-schedule diagnostics include schedule ID, owner, revision and occurrence ID
when available. Authorization, busy and uncertainty outcomes carry the persisted
Stage 3 state and reason. One failing definition does not stop later identities;
a failed page read is logged and discovery is attempted again next poll. This is
discovery retry, not execution replay.

Stage 5 must still provide authenticated schedule management and identity-scoped
grant creation/revocation, bind standing grants to current revisions, and implement
operator recovery controls, including retirement of acknowledged occurrences from
the active recovery queue while retaining audit. No management API, frontend
schedule controls, missed-occurrence replay or distributed coordination is added.


## Stage 5A: authenticated management and durable standing consent

Stage 5A supersedes the historical always-deny verifier described in Stages 3/4.
The scheduler and execution engine are unchanged. `ScheduledExecutionAuthorization`
now verifies the existing ASP.NET Core Identity account (existence and lockout) and
queries durable grants in the same native execution ledger. Missing consent still
fails closed. Creating or enabling a schedule grants no permission to execute.

### API contract

All routes are under `/api/schedules`, require the existing authenticated cookie,
and inherit the application's CSRF validation for mutations. Responses use
`Cache-Control: no-store`. The server derives the owner exclusively from Identity's
`NameIdentifier`; it also checks the account still exists and is not locked out.
There is no new role system: authenticated users manage only their own schedules.
Unknown JSON members, including `owner`, are rejected using the existing bounded
JSON reader (4 KiB). No endpoint accepts a browser-selected owner or fingerprint.
The existing read-only dashboard projections were not replaced in Stage 5A;
Stage 5B below integrates their backend projections. New management clients should
use these routes. The frontend remains Stage 5C work.

| Method and route | Contract |
| --- | --- |
| `GET /api/schedules` | Owner-scoped, non-deleted schedules. Optional `afterId`, `limit` (1 through 100, default 100). |
| `GET /api/schedules/{id}` | Current definition/revision, trigger, fingerprint and timestamps; includes an owned tombstone. |
| `POST /api/schedules` | `{task, enabled, trigger}`; creates a server-generated schedule ID at revision 1 after reloading/expanding the existing YAML task. |
| `PUT /api/schedules/{id}` | `{expectedRevision, enabled, trigger}`; re-reads current YAML and stores its fingerprint. Task and owner binding cannot be changed. |
| `DELETE /api/schedules/{id}` | JSON `{expectedRevision}`; writes the existing disabled tombstone revision and invalidates active consent atomically. |
| `GET /api/schedules/{id}/revisions` | Immutable revision history, optional `afterRevision`, `limit`. |
| `GET /api/schedules/{id}/occurrences` | Relevant durable occurrence history, optional `afterId`, `limit`. No missed ticks are manufactured. |
| `GET /api/schedules/{id}/occurrences/{occurrenceId}` | Owned occurrence, transitions and `authorizationGrantId` when a Stage 5A receipt recorded one. Historical admissions without evidence return null. |
| `GET /api/schedules/{id}/authorization` | Current authorization `version`, `activeGrant`, and effective scope indicator. Changed/unavailable YAML makes the scope ineffective. This indicator is not execution permission or a readiness guarantee. |
| `GET /api/schedules/{id}/grants` | Historical grant states and immutable scopes, optional `afterId`, `limit`. |
| `POST /api/schedules/{id}/grants` | `{expectedRevision, expectedAuthorizationVersion, requestId, authorize:true}`. Explicit authenticated standing-consent action. `requestId` must be a new 32-digit GUID in `N` format for a new action. |
| `POST /api/schedules/{id}/grants/{grantId}/revoke` | `{expectedAuthorizationVersion}`. Explicit revocation; retrying an already revoked grant is an idempotent observation. |
| `GET /api/schedules/{id}/grant-transitions` | Owner-scoped consent audit, optional `afterSequence`, `limit`. |

An interval trigger is `{kind:"interval", intervalSeconds:60, anchorUtc:"2026-01-01T00:00:00Z"}`.
A cron trigger is `{kind:"cron", expression:"*/5 * * * *", timeZoneId:"Europe/Bucharest"}`.
Fields from the other trigger kind must be omitted. The Stage 1 evaluator validates
all interval, cron and IANA/DST rules; no parser or timezone policy is duplicated.
Successful mutation responses are 200 JSON, matching existing management conventions.
Enums in the new API responses are strings. Pagination is stable keyset pagination;
follow the last item's ID/revision/sequence. Unknown filters and invalid limits are
400, rather than accepting an arbitrary owner filter.

Owned schedule/consent conflicts return 409 with `{error: stableCode}`; malformed
input/definition returns 400 (definition errors also carry safe evaluator diagnostics).
A missing or foreign schedule/grant/occurrence returns 404, without confirming another
owner's records. Authentication is 401; invalid CSRF is rejected by existing middleware.
Unreadable configuration or SQLite/I/O failure returns a fixed 503 diagnostic.
Raw YAML, feed credentials, URLs and exception messages are never returned.

### Consent scope, retries and invalidation

A grant is bound to the existing Identity owner, stable schedule ID, immutable task
binding, exact revision and exact authoritative YAML-byte SHA-256 fingerprint.
Creating consent reloads YAML, enforces the existing task limit and readiness checks,
and validates the approved Transmission configuration without making remote requests.
If YAML differs from the schedule snapshot, the caller must first update that schedule
and then explicitly authorize its new revision. Enabling alone never authorizes.

The conservative scope policy uses the entire active YAML file, including templates,
comments and other tasks. Every changing schedule update, disable, reenable, deletion
or persisted fingerprint change invalidates active grants in the SAME transaction
as the revision write. An exact no-op update preserves the original revision and
scope. Task/owner rebinding requires a new schedule, with new consent. A changed YAML
file cannot execute under an old fingerprint even before a management refresh; the
coordinator independently reloads and checks it. Restoring exactly the previously
authorized bytes restores that same scope if its grant was not revoked or invalidated.

The states are Active, Revoked and Invalidated. State changes append explicit actor,
time, reason, grant ID and per-schedule authorization sequence. This sequence is the
optimistic `expectedAuthorizationVersion`; revocation or invalidation advances it.
There is at most one Active grant per schedule, enforced by a partial unique index.
A new grant must use the current sequence, so a concurrent stale grant request cannot
undo a completed revocation. Two concurrent creation requests at one version can
produce only one effective grant.

Accepted creation requests use a server-derived HMAC identity of owner, schedule
and request ID for durable idempotency. Repeating a request returns the ORIGINAL
grant and its current state, including Revoked/Invalidated. It never reactivates it.
Reauthorization needs a new request ID, current schedule revision, current sequence
and another explicit `authorize:true` action. Reusing a key for a different revision
or fingerprint is a conflict. Revoking an old already-revoked grant does not revoke
or modify a newer grant. Audit history and receipt references are retained indefinitely
in this stage; no grant reset, history deletion or automatic consent is implemented.

### Atomic admission and revocation boundary

The production verifier checks persisted authority twice through the existing
coordinator and performs fresh Identity account checks. Those boolean checks alone
are not sufficient to authorize effects. `BeginScheduledExecution` checks the active
grant AGAIN inside its existing immediate SQLite receipt transaction, on the SAME
connection as the receipt, notification registration, Running transition and audit.
It compares owner, schedule, task, revision, fingerprint, grant state, enabled state
and non-deletion. It also records the admitted grant ID alongside the execution ID.
A missing/inconsistent grant rolls back the entire handoff, producing no receipt,
reservation, acquisition, RPC or notification.

**The commit of that transaction is the execution admission boundary.** Revocation
uses the same SQLite immediate-write serialization domain. If revocation commits
first, admission cannot succeed even when a previous verifier check returned true.
If admission commits first, revocation blocks subsequent admissions but does not
cancel or erase the admitted execution. Its ordinary receipt, reservations and
notification uncertainty rules continue to apply. Revocation does not undo remote
effects and does not make an uncertain outcome safely retryable. Schedule edits
and deletion use the same ordering rule. Grant evidence remains linked to the
receipt after its grant is revoked.

Identity is still stored in its existing separate Identity database. Account
existence/lockout checks are fresh immediately before handoff, but are not a distributed
transaction with the execution ledger. For the strict linearized execution cutoff,
revoke the standing grant through this API. No instantaneous cross-database account
lockout/deletion guarantee or remote effect cancellation is claimed.

### Native migration and recovery

Native schedule schema version **3** upgrades supported versions 1 and 2 inside the
existing transactional initialization. The version-1 unique-instant conflict check
still runs and refuses conflicting evidence without deleting it. New tables are:

| Table | Purpose and constraints |
| --- | --- |
| `schedule_grants` | Immutable grant ID/scope and explicit state/timestamps. Composite FK to owner/task schedule binding, FK to immutable revision, canonical digest and state checks; one Active grant per schedule. |
| `schedule_grant_transitions` | Append-only consent audit keyed by schedule/sequence, with grant reference, prior/new state, reason, Identity actor and monotonic per-schedule audit time. |
| `schedule_execution_authorizations` | Durable execution-to-admitted-grant reference, inserted only inside the receipt handoff transaction. |

Migration creates NO grants for existing schedules and does not rewrite receipts,
occurrences, notification evidence or reservations. Failed DDL rolls back the schema
version and all new DDL together. Unknown future schema versions fail closed. Read-only
receipt access to old ledgers remains available; scheduling/grant operations on an
unupgraded read-only ledger report `schedule-schema-upgrade-required` and never migrate.
Grant and authorization-version state is not cached in the scheduler or verifier. Restart reads the same
durable grant/revocation evidence and preserves existing no-replay recovery behavior.

The Stage 4 shutdown limitation above remains unchanged: the host stop deadline does
not bound synchronous DI disposal while an admitted lease ignores cancellation.
Ownership is never released early. A hard termination deadline remains the external
supervisor's responsibility; unresolved work retains its normal recovery semantics.

Stage 5A deferred operator recovery and legacy projections to Stage 5B below.
At Stage 5A, the frontend was deferred to Stage 5C (now implemented below).
That stage introduced no frontend, automatic replay, remote outcome evidence,
grant cache or new execution pipeline.

## Stage 5B: operator recovery and audit

Recovery reuses the native execution ledger, schedule transition audit, ASP.NET Core
Identity owner and existing CSRF protection. There is no administrator bypass.
Foreign occurrence IDs return the same 404 as missing IDs. Writes require an active
authenticated account and the normal CSRF token; all recovery responses are no-store.

| Endpoint under `/api` | Contract |
| --- | --- |
| `GET /schedules/recovery?afterId=&limit=100` | Active unresolved occurrences, ordered by occurrence ID. Use the last returned ID as the exclusive cursor. Maximum 100. |
| `GET /schedules/recovery/{occurrenceId}` | Historical or active recovery metadata, acknowledgement, receipt summary, reconciliation reason/time, notification status counts and reservation count. |
| `GET /schedules/recovery/{occurrenceId}/audit?afterSequence=0&limit=100` | Append-only occurrence audit, ordered by sequence with an exclusive cursor. |
| `GET /schedules/recovery/{occurrenceId}/reservations?afterEntryId=&limit=100` | Reservation evidence grouped and ordered by entry ID, with an exclusive cursor. |
| `POST /schedules/recovery/{occurrenceId}/acknowledge` | Explicit, versioned retirement from the active queue; no execution action. |
| `GET /execution/history/{executionId}/schedule-recovery` | Owner-scoped historical recovery sidecar; direct execution receipt shapes remain unchanged. |

Recovery summaries omit entry titles, notification payloads/details, credentials,
configuration values, reservation identity keys and endpoint URLs. Reservation evidence
contains entry IDs, identity counts and only canonical hash/endpoint digests when
available. Receipt summaries report native status, timestamps and entry count.
The separate bounded audit and reservation endpoints avoid embedding unbounded evidence.

Inspect the queue and its evidence before acknowledging. Read `version` from the
recovery detail, then submit, for example:

```json
{
  "expectedVersion": 3,
  "requestId": "0123456789abcdef0123456789abcdef",
  "reason": "investigating-externally",
  "acknowledge": true
}
```

`requestId` is a GUID in N format. Allowed reasons are `operator-review`,
`investigating-externally` and `no-replay-requested`; none asserts a remote outcome.
The version is the occurrence's current maximum audit sequence, not its schedule
revision. Stale versions return 409 without changes. An exact retry with the same
occurrence, request ID, expected version and reason returns the original acknowledgement.
A conflicting request ID/payload or a different acknowledgement returns 409.
Missing explicit consent or invalid input returns 400. Running occurrences are
visible but cannot be acknowledged while execution remains admitted. Claimed,
Interrupted and ReconciliationRequired occurrences can be acknowledged.

One immediate SQLite transaction validates ownership/version/state, appends a same-state
`OperatorAcknowledged` transition and inserts a durable retirement record with actor,
timestamp, reason, request ID and audit reference. It does not rewrite the occurrence,
its original recovery timestamp/reason, receipt, reservations or notification evidence.
Acknowledgement expresses operator review only: uncertainty remains uncertain, and
ReconciliationRequired never becomes Finished. It cannot release a reservation,
retry a notification, or dispatch execution. The handoff transaction rejects retired
claims; the dispatcher continues to admit only newly claimed occurrences.

Acknowledged items disappear from both the active HTTP queue and native recovery
inspection. Detail, audit, occurrence history and execution history remain accessible.
Repeated startup does not restore retired items or append duplicate acknowledgement
events. Running work interrupted by process termination still follows the existing
receipt-based reconciliation rules, with no automatic replay or invented remote evidence.

### Persistence and compatibility

Native schedule schema **4** transactionally upgrades versions 1–3 using the existing
initialization path. `schedule_recovery_acknowledgements` has one row per occurrence,
composite owner/occurrence and audit foreign keys, reason checks, actor and idempotency
metadata. Indexes support owner/cursor recovery and execution/entry reservation reads.
DDL or migration failure rolls back the version and schema together. Read-only old
ledgers retain receipt access; recovery writes/queries require native schema upgrade.

Existing Stage 3 same-state acknowledgements are backfilled from their original audit
events without adding events or deleting history. Their reason is
`LegacyOperatorAcknowledgement`; actor and request ID are null because that evidence
was not recorded. The original non-acknowledgement audit supplies recovery reason/time.
The old unversioned in-process acknowledgement method now rejects with
`schedule-recovery-explicit-action-required`; callers must use the versioned contract.

Legacy management status now reports the hosted scheduler capability and whether
controlled execution is enabled, while explicitly requiring standing authorization.
The existing management schedule envelope/item fields remain and project current owned
definitions plus shared authority evaluation from Stage 5A. Additive fields distinguish
enabled configuration, next calculated occurrence, effective consent and terminal/stale
grant status. Its schedule query is bounded and exposes `nextAfterId`; configured-task
placeholders are limited to 50. `nextExecution` is null without effective authorization
and server execution enablement. This is a calculation, not an execution guarantee.
History summary/detail add `scheduledRecovery` without altering native outcome/status;
acknowledgement is observable there after retirement. Management worker logs project
sanitized hosted-scheduler lifecycle events. No authoritative state is duplicated.

Revoking any already terminal grant, including Invalidated, observes its existing state
without changing timestamps/version or appending a misleading Revoked event. Historical
grant records and admitted authorization links remain intact.

The accepted Stage 4 shutdown limitation is unchanged: cancellation is cooperative,
DI disposal may wait indefinitely for an unresponsive admitted lease, and ownership is
never released while that execution can still work. A supervisor must enforce any hard
process termination deadline; restart then identifies unresolved durable receipts.
At Stage 5B, the scheduling/recovery frontend was deferred to Stage 5C (now implemented
below). No automatic retry, remote-outcome resolution, reservation release or
notification-redelivery operation is introduced by these management stages.


## Stage 5C: scheduling operator interface

The existing Schedule navigation now opens the native scheduling management view.
React, TypeScript, MUI, React Router and the existing authenticated same-origin API
conventions are retained. There is no separate application, execution engine, owner
selector, role bypass or client-side scheduling evaluator.

| Frontend route | Operator workflow |
| --- | --- |
| `/schedule` | A page of up to 20 definitions; create from current YAML tasks; inspect interval/cron, timezone, enabled state, revision, current standing consent, readiness warnings, last execution and next eligible estimate. |
| `/schedule/:id` | Edit interval/cron and IANA timezone, enable/disable, delete, deliberately grant/revoke consent, and page through occurrences, grant audit, standing grant history and immutable revisions. |
| `/schedule/recovery` | Page through the active owner-scoped recovery queue. |
| `/schedule/recovery/:occurrenceId` | Inspect historical or active lifecycle, receipt summary, reconciliation reason/time, notification status, reservation evidence, admitted grant, audit and acknowledgement; explicitly acknowledge eligible quiescent records. |

Creation defaults to disabled and never creates consent. Interval anchors are UTC
instants; cron accepts an IANA timezone, with common choices offered as suggestions.
The browser checks basic input shape, interval bounds and timezone availability;
the server remains authoritative for cron syntax, YAML availability, limits and
readiness. The UI does not edit YAML or expand supported scheduling semantics.
A missing/deleted YAML task or changed configuration may cause a safe server rejection.

Enabled configuration, effective consent and readiness are displayed separately.
The next time is an estimate, displayed only when the server projection provides it,
server execution is enabled, standing consent is effective, and current readiness is
ready. Missing consent, disabled execution, missing task readiness or missing calculation
has a visible explanation. This is not a guarantee of a future admission: configuration,
Identity, grants and readiness are checked again by the coordinator. The mixed state
of a running hosted scheduler and disabled server execution is valid and supported.
The last-execution projection can include manual execution of the same task and carries
its existing bounded-history truncation warning.

Every edit/toggle/delete captures `expectedRevision`. Consent captures the definition
revision, authorization version, `authorize:true` and a cryptographically generated
request ID before confirmation. Revocation confirms the existing grant and authorization
version. Acknowledgement captures the occurrence audit version, a supported neutral
reason, `acknowledge:true` and its own request ID. Confirmation explains automatic
execution for grants, revocation's lack of retroactive cancellation, and acknowledgement's
review-only meaning. No action implies remote success or failure, and Finished is
explicitly a local lifecycle state requiring receipt/notification evidence.

Only one request can run from a confirmation dialog. No mutation retries automatically.
After any mutation attempt, the UI refreshes authoritative state before allowing the
operator to close and review or take another action. If refresh fails, the dialog remains
locked with a refresh action and sign-in guidance. Conflicts require renewed review;
no silent overwrite or consent renewal occurs. On an uncertain grant/acknowledgement
response the operator may explicitly retry the same captured body and request ID,
AFTER a successful refresh. Revocation retries retain the same grant/version. The
logical request exists in the open dialog, not durable browser storage: navigating
away or reloading requires reading server state and starting a new deliberate action.
Creation/edit/delete offer no replay button because they have no request-key contract.

Acknowledgement never changes receipt evidence, releases reservations, retries execution
or sends notifications. Acknowledged records leave the active queue and remain accessible
through occurrence history and direct recovery links. Running work cannot be acknowledged.
The UI includes no replay, resend, reservation release or remote-outcome resolution controls.

`schedulingApi.ts` parses unknown JSON into explicitly allowlisted typed records. It
validates enums, required/nullable fields, safe integer bounds, timestamps, digest shapes,
version relationships, resource binding, retirement eligibility, and strictly advancing
exclusive cursors. All lists/audits/reservations use pages of 20 with First/Next controls;
pages replace one another rather than accumulating unbounded state. Secrets and unknown
properties are discarded; HTTP bodies and backend exceptions are never rendered. Mutation
requests acquire the existing CSRF token and send only the expected contract fields.
The UI supplies no owner ID; authentication and owner isolation remain enforced by the API.

The existing admission-reference endpoint also returns an embedded, non-paginated audit
array. The client ignores that array and displays audit from Stage 5B's paginated endpoint;
its native response payload itself retains that pre-existing backend limitation. The next
eligible estimate comes from the existing management projection, not an invented browser
calculation. Browser timezone suggestions are not an exhaustive server timezone catalog.
The UI intentionally does not provide remote outcome evidence beyond the ledger.

No backend endpoint, grant admission rule, scheduler algorithm, acknowledgement persistence,
SQLite schema or migration changes in Stage 5C. Dashboard, Tasks and History keep their
existing routes, receipt semantics and validators, with stricter cross-field checks for
guaranteed runtime/authorization relationships. The accepted Stage 4 shutdown limitation
remains: unresponsive admitted work retains ownership until process termination, and a
supervisor must enforce any hard deadline; unresolved receipts recover without replay.
