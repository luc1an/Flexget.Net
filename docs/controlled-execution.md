# Controlled torrent submission

This is an opt-in add-only capability, separate from the general Python task
runtime. Simulation retains its existing effects-disabled behavior. The scheduler
runs, but submits only what an owner authorized, see [scheduling](scheduling.md).
No imported Python SQLite database is written.

[Acquisition and authority](acquisition-authority.md) is the overview for operators.
This page has the details of each step.

## Deployment

The existing application data volume stores `executions.sqlite` beside the auth
database. No torrent staging volume is needed: metainfo is acquired and validated
in bounded memory, then sent as Base64 to RPC. Back up this application ledger
with the application data volume; deleting it loses native duplicate reservations.
The complete set is described under [back up and restore](installation-storage.md#back-up-and-restore).

Configure connection defaults in the ignored `.env`:

```dotenv
FLEXGET_TRANSMISSION_RPC_URL=http://transmission-host:9091/transmission/rpc
FLEXGET_TRANSMISSION_USERNAME=your-rpc-account
FLEXGET_TRANSMISSION_PASSWORD='your-rpc-password'
FLEXGET_TRANSMISSION_TIMEOUT_SECONDS=15
FLEXGET_TRANSMISSION_ENABLED=false
```

Keep `ENABLED=false` until an operator explicitly authorizes live submission.
The implementation/tests do not change the user's local setting or contact the
real daemon. After authorization, enabling it requires updating the deployment
environment and recreating the API container. Keep existing TLS and media mount
overrides when running Compose.

`FLEXGET_TRANSMISSION_USERNAME_FILE` and `FLEXGET_TRANSMISSION_PASSWORD_FILE`
support credentials mounted as Docker secrets. A nonempty `_FILE` setting takes
precedence over the corresponding environment secret. An operator-supplied Compose
override can declare secrets and mount them under `/run/secrets`; no credential
belongs in committed Compose YAML. The RPC URL must not contain user information,
query parameters or a fragment. TLS certificate verification is always enabled.

Expanded YAML `transmission.host`, `port`, `username`, `password` override connection
defaults. The resulting origin must match the operator-approved environment RPC
origin. This intentionally permits a private NAS RPC address without allowing RSS
entries or API callers to select local-network targets. YAML `path`, `labels`,
`add_paused` and `action` are task behavior; environment defaults never replace them.
Only `action: add` and literal labels are supported. Unknown options, an unusable
download directory and disabled Transmission block the execution plan. A required
notification plugin is a secondary effect: it keeps the complete eligibility
preview, it never blocks the confirmed execution, and the message is delivered
only after the confirmed execution, once the receipt is durable. If no pause setting
exists, use the daemon's
`start-added-torrents` preference. Task-detail/general-runtime endpoints retain
their old unavailable-runtime contract; controlled submission has its own status.

The origin comparison is scheme, host and port; the path and the credentials are
excluded, and a hostname is never equal to an address. A task whose origin is not
the approved origin keeps the **complete** eligibility preview and reports
`transmission-origin-not-approved` as its `executionBlocker`. The preview never
contacts the origin of the task, and that origin never replaces the approved one
and never receives credentials. The confirmed execution is rejected with the same
code before the execution ledger, a reservation, an acquisition or a Transmission
submission exists. A preview that was already blocked stays blocked, even when the
configuration is corrected afterwards; only a new preview authorizes the
submission.

A plan carries at most one `executionBlocker`. When several conditions apply at
once, the origin blocker is reported first, because the task could not reach the
approved daemon at all. Every blocker is enforced independently at confirmation,
so the reported code never weakens a check and never discards one.

The confirmation guard validates the Transmission configuration completely, both
for the previewed task and for the task configuration that is current at that
moment. An unusable configuration is never accepted: a disabled task, an
unsupported action or option, an invalid connection, an unusable label or
download directory and an unreadable secret are rejected with their own stable
code, before the execution ledger, the native state, a reservation, an
acquisition or a Transmission request exists. A specific configuration error is
never replaced by the generic origin error, and the guard reports the same code
as the preview reports for the same configuration.

## Templated download directory

`transmission.path` may be a template with exactly two placeholders:
`{{series_name}}` and `{{series_season}}`. The upstream configuration

```yaml
transmission:
  path: /volume2/series/{{series_name}}/S{{series_season}}/
```

is supported. The template is rendered once per accepted candidate, from that
candidate's verified series identity, so a batch can resolve to different
directories. The values come from the matched series rule and its parsed season;
they are never guessed from the release title. A release of a numbered (sequence)
series has no season: as in FlexGet, its `{{series_season}}` is the current UTC year.
The year is no part of what is reserved, and a submission that is concluded later stays
in the directory it was sent to. A literal absolute path keeps its
current meaning and is submitted unchanged.

The rendered path is validated before the reservation:

* The path must be absolute and must anchor a fixed literal root directory.
* Only the two supported placeholders are accepted; an unknown placeholder
  blocks the task with `transmission-directory-unsupported`.
* An unresolved placeholder blocks that candidate with
  `transmission-directory-unresolved`. The candidate is not acquired, reserved
  or submitted.
* The series name is sanitized into exactly one directory name, using the same
  rules as the manual add. A separator or a traversal cannot escape the root.
* The rendered path stays beneath the configured root, contains no traversal or
  control characters and stays within the length limits.

The directory is interpreted by Transmission on the NAS, not by the API process.
It is never created, probed or required to exist in the container. The readiness
report distinguishes a syntactically valid template
(`transmission-directory-template`, informational) from a resolved destination,
which is only known while a candidate is planned. The rendered directory is not
returned by the API.

Supported daemons: Transmission 3.00 (RPC 16) and Transmission 4.0.x (RPC 17).
Newer protocols are rejected until verified. Unlike Python's initial-pause-then-start
sequence, NET supplies the final pause policy directly to torrent-add; there is
no start/stop RPC in this implementation. Labels on RPC 16 use `torrent-set`
only for a torrent newly created by this attempt. Duplicate torrents are never
changed, moved, stopped, renamed or removed. A failed post-label operation remains
reconciliation-required; hash presence alone does not prove the labels succeeded.

## Workflow and modes

1. In Settings, **Test Transmission connection** performs only `session-get`.
   It works while execution is disabled. Status/errors omit URLs and credentials.
2. In Tasks, **Preview execution** opens the dry-run workflow. Fetch configured
   RSS and run the existing native decision engine against current SQLite/NAS
   evidence. No torrent acquisition, RPC calls or legacy writes occur. Plans are
   private to the signed-in owner, expire after ten minutes, and disappear on restart.
   At most twenty plans are retained. Dry runs do not create durable execution rows
   or pollute simulation history. The application ledger may initialize on first use.
3. Review release statuses. Content checks that need torrent filenames are explicitly
   deferred in this execution-only planning context. A dry-run eligibility observation
   is conditional, not a claim that metainfo or remote settings have been validated.
4. With execution enabled, check the explicit confirmation box and submit. Only an
   opaque server-created plan ID is accepted; no caller URL, credentials, magnet,
   prior decision or payload can be injected. The server re-evaluates sources before
   acquisition, validates metainfo, supplies its filename list to the same native
   pipeline, and re-evaluates again immediately before the RPC mutation. The
   confirmation first validates the current authoritative task configuration: the
   configuration path, the file, the task and its template expansion must all be
   usable, otherwise the request is rejected with `execution-configuration-unavailable`
   before the execution ledger, a reservation, an acquisition or a Transmission
   submission exists. The Transmission origin of that configuration must also be the
   approved origin; a task that resolves to another origin is rejected with
   `transmission-origin-not-approved` at the same point, and so is a preview whose
   task origin was not approved when it was created. The execution-only context
   follows Python's current-pass
   output ordering: an unrelated content rejection may request a later rerun but
   cannot invalidate a fully checked accepted release. After a content rejection the
   same execution turns to another release; see below.
5. Inspect per-entry outcomes and **Transmission submission history** in Activity.
   These are durable receipts, separate from temporary simulations, imported legacy
   downloads.

### Content fallback: what a confirmation authorizes

For a task with a content filter, a selected release can turn out to hold the wrong
files only after it was fetched. The preview says so, and marks the releases that may
then be taken instead: other releases of the same episode that were set aside only
because one was selected. Confirming authorizes the selected releases **and** these
candidates. The execution takes them from the feed the preview captured (no new feed
is read), in at most five further rounds, and the receipt names each one it turned to
and what it stood in for. A rejected release is remembered until the task
configuration changes. A torrent that cannot be fetched or read is a failure, not a
rejection, and starts no fallback.

### When an outcome stays uncertain

Reconcile first: it looks for the torrent and never adds. If Transmission no
longer has it, the episode stays reserved until a listed recovery operator records
under **Settings → Advanced and Diagnostics → Acquisition recovery** that it did or did not happen.
"Did not happen" asks Transmission once more, releases only that submission's
reservation and retries nothing.

If it later turns out that it did happen, record that over the first decision.
It is accepted whatever was submitted since: protection is restored without
taking anything from another submission, and where something was submitted in
between, the series is marked contradictory for native history.

### Store pairing

The execution ledger (`executions.sqlite`) and the state database
(`state.sqlite`) are bound to each other. **Back them up and
restore them together, from the same moment.** S2B retires runtime parity storage.
Existing `shadow.sqlite` files are left untouched and may be archived as historical
comparisons; current execution does not open or require them.

If they do not belong together, nothing is submitted: confirmations, schedules,
manual additions and recovery decisions are refused with
`database-pairing-...`, and `GET /api/management/pairing` (installation operator)
shows what was expected and what was found. Put the right pair back. An empty or replaced database is
never paired with a used one, and databases where one refers to what the other does
not hold are never paired. Only where nothing contradicts and consistency cannot be
shown may an installation operator (`FLEXGET_INSTALLATION_OPERATOR_IDS`) compare
the databases with Transmission and the history and record that they belong
together. That record is a statement, not proof (architecture §45.2).

Pairing tells apart a missing or replaced database and one database restored from
before the last submission. It **cannot** tell that both were restored from one
older backup, and so it will not stop you: **after restoring an older pair, keep
execution disabled** until every later submission has been checked against
Transmission and the files, as below.

### Rolling back

Downgrading the application alone is not supported: this build upgrades the state
database to a version earlier builds refuse, and after a recovery decision or an
authority record the ledger is refused too. Restoring older databases forgets what
has been submitted since the backup, so it can download again. Nothing below is
automatic.

1. Stop new work: set `FLEXGET_TRANSMISSION_ENABLED=false`, and disable every
   schedule.
2. Wait until no execution is running. Treat any `reconciliation-required` or
   uncertain entry as possibly sent.
3. Copy the current ledger and state databases aside, together. Keep them: they
   are the only record of what happened.
4. In that copy, list what is newer than the backup you intend to restore: every
   execution, submission intent and recovery decision.
5. Check each submission against Transmission and the downloaded files. **A
   torrent that is absent does not show it was never sent**: it may have been
   removed.
6. For each one, work out what the backup lacks (its reservation and claims, so it
   could be submitted again) and what the backup would bring back (a reservation
   that a decision had released).
7. Restore the ledger and state databases **as a pair from the same moment**, and
   only if every submission from step 5 stays protected by something: the
   backup's reservations, the legacy library's history, or a record made there by
   hand. If one cannot be protected, do not enable execution.
8. Start the old build with execution still disabled. Confirm it opens both
   databases and that the task preview rejects the releases from step 5.
9. Enable execution only when all of this holds.

Keep execution suspended when any submission cannot be established either way,
when no paired backup exists, when the releases from step 5 would be accepted by
the preview, or when the backup predates a retired source generation and you
cannot reimport.

### Installation authority and recovery after native activation

`POST /api/management/installation/transition` moves the whole installation from
the Python library to native execution once (`activate`), for the account whose
library it imports; native execution is refused to every other account. The
execution ledger records the authority: `legacy`, `activating` or `native`, and with
`native` the last submission intent sequence before it. `activating`, left by an
interrupted transition, refuses every new acquisition: task and scheduled
executions, prepared plans and manual additions. `rollback` returns to `legacy`
only while no submission intent was recorded after that sequence.

Store pairing tells apart **one** store restored or replaced on its own: every
acquisition is then refused with `database-pairing-...`. It **cannot** tell that
both stores were restored together from an earlier backup: such a pair is
consistent, it simply does not know what was acquired after the backup, and it may
even predate the activation and read as `legacy` again. Neither pairing adoption nor
a new activation recovers that evidence: adoption only states that two stores
belong together, and an activation imports the Python library, which never held the
native acquisitions.

1. Stop new work: set `FLEXGET_TRANSMISSION_ENABLED=false` and disable schedules.
2. **Preserve the latest ledger and state store.** Copy them aside before
   restoring anything; they are the only record of native acquisitions.
3. If only one store was lost, restore the other from the same moment as the
   preserved one, or put the preserved pair back. Do not adopt a pairing to get
   past a mismatch.
4. If both must come from an earlier backup, list from the preserved ledger every
   submission intent and execution after the backup, and reconcile each with
   Transmission and the downloaded files. A torrent that is absent does not show it
   was never sent.
5. Establish the authority the restored ledger records. If it predates the
   activation, the installation reads `legacy`: do not resume execution from the
   Python library unless every acquisition from step 4 is protected there.
6. Enable execution only when every acquisition since the backup stays protected.
   Otherwise keep it disabled.

### Per-series authority of release 0.11.0

Release 0.11.0 could prepare single series. That workflow, its page and its operator list were
removed. Its records are kept: while any is outstanding, every acquisition is refused with
`series-authority-outstanding` until it is settled with that release.

### Logs and diagnostics

Each execution logs its start, feed capture, candidate counts, every submission outcome and a
summary, correlated by execution id, without credentials. Logs are diagnostic; durable
execution and submission outcomes remain in the ledger. S2C retires operational validation
and its database; ordinary execution requires no validation session or operational approval.
See [operational-logging.md](operational-logging.md).

### Ordering of the preview and of the submission

The preview accepts an optional `orderingMode`. The supported identifiers are
`python-compatible` and `quality-first`; an unknown value is rejected with
`ordering-mode-not-supported` (400) before any evidence is read. An absent value
is `python-compatible`.

* `python-compatible` lists the candidates in the RSS source order. This is the
  order of the Python FlexGet 3.22.6 compatible pipeline and the order of the
  previous releases.
* `quality-first` lists the candidates by descending parsed quality, then by
  descending proper count, then by their source position. A candidate without a
  known quality keeps its relative source order and is listed after the ranked
  candidates, so a rejected, blocked or unsupported candidate stays visible.

The mode never changes a candidate identity, an eligibility decision, a reason
or a provenance trail. The receipt carries the effective mode.

**Consequence of a quality-first plan.** The mode is a presentation order only.
A confirmed execution still acquires and submits the candidates in the numeric
source order of the feed, so a candidate is never submitted earlier because the
preview listed it first, and a duplicate reservation is always won by the
candidate of the lowest source position. The default mode keeps the previous
behaviour, so the default behaviour is unchanged. The per-candidate
reservation, the ledger ownership, the transmission origin authorization and the
notification delivery are unchanged: every one of them is bound to the identity
of the candidate, not to its position. The receipt keeps the presentation order
of its preview, and every outcome stays with its own candidate. A
re-evaluation of a plan resolves every candidate by its identifier and by its
source position, never by the position of an array, so an ordering mode can
never attach the evidence of one candidate to another candidate.

All API actions require the existing authenticated application session. POSTs
require CSRF. One execution per process is permitted. An operating-system ownership
lock permits only one writable execution ledger instance at a time; SQLite uniqueness
then atomically reserves the full identity set and torrent hash. Source leases stay on one worker thread
through a batch, preventing uploaded source-pair activation during submission.
Configuration/database fingerprints detect external changes. Filesystem evidence
is re-enumerated by the existing bounded adapter; it is a point-in-time observation,
not a filesystem transaction.

The ledger owner opens `<canonical ledger path>.owner.lock` before creating or
initializing SQLite, running recovery, or allowing execution mutations. Windows
uses a `FileShare.None` file handle; Linux uses nonblocking exclusive `flock` on
an open handle. Absolute paths, parent symbolic links/junctions and ledger-file
symbolic links resolve to the same lock location. Separate ledger files have
independent ownership. The lock file contains no PID or ownership token and is
never deleted during release: only the live operating-system handle proves ownership.

The DI singleton retains that handle until disposal. Execution, submission and
reconciliation scopes pin it; disposal stops new executions and waits for active
scopes, including receipt persistence, before releasing it. Initialization failure
closes the handle. Process termination releases it automatically. No SQLite
transaction spans a network request. After obtaining ownership, startup recovery
can safely release pre-submission reservations; uncertain submissions retain their
reservations and require the existing read-only Transmission reconciliation.

Another writer fails with `execution-ledger-ownership-unavailable` (503), before
recovery or ledger mutation. Explicit `ExecutionHistoryStore(..., readOnly: true)`
instances can inspect an existing initialized ledger using SQLite read-only mode;
they never run recovery and cannot reserve, save, reconcile or submit. The API does
not automatically become a read-only follower when ownership is unavailable.
Submission also acquires an ownership scope and verifies ownership immediately
before `Add`. Disposed stores cannot start another execution or mutation.

Ledger ownership is required for task execution, manual submission, reservation
mutation, startup recovery and reconciliation, including reconciliation's receipt
and native-state updates. The authenticated, read-only Transmission connection
test (`POST /api/execution/connection-test`) is an intentional exception: it calls
`Verify` without ledger ownership to inspect connectivity and RPC capabilities.
It does not acquire reservations, run recovery, change receipts or submit torrents.
Ownership failure therefore blocks execution RPC paths, not this diagnostic RPC.

Supported storage is a stable local filesystem on Windows or Linux, including a
Docker named volume on one host that preserves native locking. All writers must
use this ownership protocol. NFS, SMB/CIFS, distributed/replicated volumes and
multi-host sharing are unsupported: lock behavior depends on the server/mount and
does not provide the contract required here. Do not delete, replace, rename or
retarget the ledger, its directory or its lock file while an owner is alive. Hard-link
aliases and distinct bind-mount aliases to the same ledger are unsupported; use one
canonical location in every process. Keep the ledger directory application-owned
and private. These restrictions apply to native execution storage, not to the
separately mounted read-only legacy database. Schema, durable keys and receipts
are unchanged; no lease database or coordination service is introduced.

## Acquisition and recovery

HTTP(S) entry URLs use public-only DNS-pinned transport on ports 80/443, at most
five validated redirects, no HTTPS downgrade, proxies or cookies, a ten-second
fetch deadline and a one-MiB decoded response limit. Download credentials are not
borrowed from feed or RPC authentication. Metainfo has canonical bounded bencode,
v1 pieces/length consistency, unique safe filenames, at most 128 files, depth 24
and 16,384 nodes. The v1 info hash uses original info bytes. v2-only metainfo is
unsupported. Magnets require one valid v1 btih hash (hex or Base32); they are sent
unchanged. Tracker/peer metadata is not resolved by the application. Consequently,
strict content rules cannot authorize a magnet without required file metadata.

RPC uses a direct DNS-pinned HttpClient to the approved configured origin, no
redirects/proxies/cookies, bounded replies, timeout/cancellation and a bounded 409
session-ID handshake. There is no automatic retry of an uncertain `torrent-add`.
Safe acquisition/pre-add failures and explicit RPC/authentication rejections can
be retried with a fresh preview; their unused reservation is released. RPC 409
negotiation resends only as specified by Transmission's session protocol.

The ledger reserves both endpoint+hash and endpoint+canonical-series+episode before
add. Non-series entries use a private keyed identity. It stores no torrent bytes,
feed URLs, passkeys, RPC credentials or raw configuration. Stored titles are the
same explicitly visible titles shown in the execution preview. SHA-256 HMAC keys
for native identities persist privately in the app ledger. Successful submission
and duplicate reservations survive restart and prevent accidental replay.

Durable `submitting` precedes the RPC add. A crash/cancellation/lost response after
that point is **reconciliation required**. **Reconcile with Transmission** uses
`session-get` and `torrent-get` by the stored hash, verifies the same approved
target, and never adds anything. A found hash resolves receipt uncertainty; an
absent hash stays unresolved. No absence-triggered retry or reservation deletion
is performed. Interrupted acquisition before a durable submitting state is safe
to mark failed and releases its unused reservation on restart.

## Learning boundary and remaining gaps

`submitted` means Transmission confirmed receipt, not that video download finished.
Every record declares `learning=not-implemented-legacy-read-only`: the imported
Python database is never written. What FlexGet.NET *does* keep is its own native
state, in a separate application database (`state.sqlite` next to the other
application stores, `FLEXGET_STATE_DB` overrides the path).

A confirmed submission is remembered there: the release title and any movie
identifier are stored as match keys, so the next simulation recognizes the episode
or the movie as already submitted and does not submit it again. Only a receipt
with the status `submitted` or `already-present` is remembered. A failed add is
stored as a retryable failure, and only when the original URL cannot carry a
credential. An **uncertain** outcome is never remembered as accepted: it waits for
its reconciliation, and the reconciliation then completes the same state update
exactly once. The state is owner-scoped, idempotent and survives a restart; a
crash between the receipt write and the state write is repaired by replaying the
owner's receipts on the next execution.

Under `legacy` authority the native state supplements the imported history. A legacy
match still wins, and a native row is only added when the legacy history does not
already match the same entry, so an overlapping history never becomes ambiguous.
Under `native` authority the native history is the only one used, and the Python
database is not read. In both cases Python-compatible learning is still not implemented: the legacy `seen`,
`series` and `failed` tables are only read. There is no UI override to erase
uncertain reservations. This prevents stale imported history from silently
causing repeated submissions; it does not claim Python tracking parity.

Other unsupported behavior: arbitrary download auth/headers, alternate URL fallback,
netrc, rendered labels, file selection, renaming, ratio/speed/queue controls,
existing torrent mutation, remove/purge/stop and general runtime plugins.
Unsupported required rules remain blockers. Beyond the two
supported directory placeholders, no other template is rendered.
