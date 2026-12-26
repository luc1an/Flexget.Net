# Native series management UI and operator workflows

> S2D update: the normal Series list/detail API uses owner-scoped native state under native installation authority, with opaque native IDs and known acquisition history. Legacy authority retains numeric IDs and Python reads. Qualification, Python-dependency, certificate, parity and operational validation fields/workflows described in historical sections/screenshots below are retired. Series, Native Series maintenance and Native History recovery remain separate until S3; this stage does not redesign navigation or themes.

> Current navigation: `/native-series` and `/native-history` only redirect. The pages are under Series and **Settings → Advanced and Diagnostics**, see [management UI](management-ui.md). This page is a stage record.

Baseline: commit `a34a0704`. Stage 8 adds an integrated management workspace for the native
historical evidence of Stages 1 to 7. It presents evidence and guides the supported
operator workflows; the backend evidence policy, admissibility rules, qualification
thresholds and authority protections are unchanged. **Native acceptance authority remains
unimplemented, and no control in this workspace activates anything.**

## 1. Navigation and page structure

The existing application shell, navigation, component library (MUI) and visual language are
reused; no new shell, framework or design system was introduced. The library series page
(`/series`) is unchanged and not duplicated.

| Route | Page | Purpose |
| --- | --- | --- |
| `/native-series` | Native series (new, *System* group, before *Native history*) | Overview of every configured and historical native series, summary, filters, search, pagination, registration |
| `/native-series/:id?tab=…` | Native series details | Progressive detail of one series in tabs: Overview, Historical evidence, Reference and qualification, Baselines, External evidence, Unsupported history, Certificates |
| `/native-history?tab=readiness\|recovery\|shadow\|authority` | Native history (existing) | Readiness, recovery conflicts, parity (shadow) and authority; now opens the named tab directly; the Authority tab also lists pending certificate changes |
| `/operational-validation` | Operational validation (existing, extended) | Session status vocabulary, corrected approval lifecycle, session historical context |

Every native-series page carries direct links to the related workspaces: Native series,
Native readiness, Parity evidence, Recovery conflicts, Authority and certificates, and
Operational validation. Existing navigation behaviour is preserved (verified by a test that
every earlier entry is still present and reachable).

The information hierarchy begins with the series: the overview row shows identity, history,
reference, applicability, qualification, gaps and the next supported action; the detail
discloses evidence progressively by tab, and large collections are paged ten at a time.
Nothing is loaded for a tab before it is opened, except the evidence and reference of the
series (one request each).

## 2. Operator workflows

| Workflow | Where | Backend (existing unless marked) | Required policy |
| --- | --- | --- | --- |
| Registration of a configured series | Overview row *Register…*, or *Register a configured series…* | GET/POST `/api/management/native-series/registration` (preview extended, §6) | series import operator |
| Audited baseline (preview, confirmation) | Detail → Baselines → *Establish an audited baseline…* | POST `/api/management/native-baselines/preview`, `/confirm` (preview extended, §6) | recovery operator |
| Reassessment | Detail → Baselines → *Reassess* | POST `/api/management/native-baselines/{seriesId}/reassess` | recovery operator |
| Supersession | Detail → Baselines → *Supersede the challenged baseline…* | POST `/api/management/native-baselines/supersession/preview`, `/confirm` | recovery operator |
| External episode evidence | Detail → External evidence | POST `/api/management/external-episode-evidence/preview`, `/confirm`, `/filesystem/preview`, `/filesystem/confirm`, `/status` | recovery operator |
| Reconciliation of unsupported history | Detail → Unsupported history | GET representation (**new**, §6); POST `/api/management/historical-reconciliation/preview`, `/confirm` | recovery operator |
| Certificate reconciliation | Detail → Certificates; Native history → Authority | GET changes (**new**, §6); POST `/api/management/authority/certificates/reconcile` (existing) | authority operator |
| Operational session context and approval | Operational validation | GET `/sessions/{id}/historical-context` (**new**, §6); existing session endpoints | recovery operator |

### 2.1 Registration

The dialog reads the registration preview, lists the configured names, and for the selected
name shows the tasks naming it and the alternate names its rules declare, bound to the
configuration digest of the preview. It states that registration establishes identity only:
it does not establish historical coverage (not even empty coverage), import missing releases,
resolve contradictions, qualify the series or enable native acceptance. Confirmation needs an
explicit acknowledgement. A reused identity is reported as reused ("no second identity was
created"). A stale configuration is refused and the preview must be read again; the new
preview is never confirmed by itself. The overview is read again after success.

### 2.2 Audited baseline

A guided form, not a JSON editor:

* **Cutoff.** Explicit, never defaulted. The entered wall time is read as browser local time
  or UTC (operator's choice) and shown as the exact ISO-8601 UTC instant that is sent. The
  page states that the baseline concerns acquisitions strictly before that instant, and that
  later confirmed application activity is preserved; a baselined series is never described as
  empty.
* **Coverage, per channel.** The six standard channels (Python historical sources,
  application execution ledger, original application activity, historical manual
  acquisitions, external media, other channels), each with its own disposition, historical
  availability, applicable scope, reviewed references, basis of knowledge, technical
  limitation, known limitations and contradictions. Further channels the server requires
  (earlier historical sources, server technical sources) are added from the preview's
  `requiredChannels`, unselected. Nothing is preselected. *Technical* coverage is explained
  as established only by a server-owned source; a selection is never evidence, and the
  preview reports whether a server source exists for the channel. Operator attestation
  requires two explicit checkboxes per channel: making the server's exact required statement
  (shown verbatim, sent only when checked) and having sufficient knowledge.
* **Exclusions.** Structured: the exact execution and entry (offered from the retained
  historical receipts, or entered), basis, references, the exact exclusion statement and
  sufficient knowledge. The page states that an exclusion resolves applicability only and
  cannot clear reservations, settle uncertain outcomes, contradict verified attribution or
  establish chronology.
* **Preview.** Shows eligibility, refusals, cutoff, coverage basis per channel (technical,
  attested, attested not applicable, unknown) with the server's inspections, dependence on
  attestation, exclusions and technical findings. A refused preview never offers
  confirmation.
* **Confirmation.** Bound to the exact previewed proposal and revision; any input change
  marks the preview outdated and hides confirmation; a separate final acknowledgement is
  required.

### 2.3 Baseline chain, reassessment and supersession

The chain is shown in historical order with every member: identity, confirmation time,
operator (the owner), cutoff and its semantics, coverage basis per channel, attestation
dependence, limitations, recorded challenges, supersession relationship and how a
replacement resolved each challenge. The current member is marked; superseded members are
"kept, never current again", never presented as deleted. Reassessment is presented as not a
read (it may record a durable invalidation) and needs its own acknowledgement. Supersession
is offered only when the current member has a recorded challenge; it reuses the baseline
workflow plus one resolution per challenge and a reason, requires a fresh eligible preview,
and explains the precautionary-fence rule without inferring it from reason strings: the
server's preview alone decides whether the same interpretation may be re-established.

### 2.4 External episode evidence

Recorded evidence shows episode, kind (filesystem presence, operator attested presence,
operator attested acquisition), recorded time, acquisition time ("unknown (not established)"
when absent), quality and proper count ("unknown" when absent, attested values marked by the
attribute basis), reference, current status and full status history. Filesystem inspection
offers only the configured task scopes the backend reports for the series (no path input, no
file browser), shows unambiguous presence, gaps (ambiguous identity or episode, unavailable
media) and provenance, and states that absence is not established and a missing directory is
unavailable, not empty. The operator evidence form validates the canonical episode form and
an opaque source reference, requires the operator's own statement and a reason, marks
quality and proper count as attested and optional, and offers no acquisition time (the
server refuses one). Status changes (disputed, withdrawn, superseded by other evidence of the
same episode) need a reason and acknowledgement and use the evidence's status revision.
There is no deletion.

### 2.5 Unsupported history (reconciliation)

The original representation is shown apart from any interpretation: original source identity,
stored and effective identification, begin representation, import run, original and current
source fingerprints, whether the original source is verified, source generation, rows and
release rows, import diagnostics, then each original episode row with its release rows
(quality, proper count, downloaded, title digest only). The operator may propose per row only
the backend interpretations: canonical episode, not an acquisition, unresolved (unaddressed
rows stay unresolved). The preview shows the server's outcome, per-row outcome, attributes
still unknown and reasons, external presence (presence only), historical manual receipts
(classifications, never history), limitations and contradictions. Only an eligible preview
can be confirmed; the page states that a confirmed reconciliation changes neither the history
state nor qualification. No interpretation is computed in TypeScript.

*Since the final corrections (§15, R3):* the form also offers the optional bounded coverage
assessment the backend accepts (cutoff, per-channel coverage and historical exclusions, with
the same inputs as an audited baseline). It is off by default, and the preview reports the
server's coverage refusals, channel bases and technical findings. Coverage never establishes a
baseline, never changes the history state and never qualifies the series.

### 2.6 Certificates and pending changes

Authority operators see the open certificate changes (sequence, cause, recorded time, scope
as installation / your series / another owner, and whether the mutation is executing), an
explanation of the protocol (an open change makes earlier certificates unverified; it is not
an approval; an executing change belongs to its mutation; a change left open is resolved only
conservatively), and the certificates of the series on request (validity, recorded and
detected-not-recorded invalidations, unverified reasons including a pending change, the
historical reference revision it rests on). The only action is the existing authorized
operator reconciliation. There is no dismissal, resolution, editing, deletion or replacement
control.

### 2.7 Operational validation

* The recorded session status is shown with its exact value. *Approval pending verification*
  is stated as not an approval, never applicable and never upgraded automatically; only a new
  explicit approval, checked again by the server, approves.
* An approved indicator is shown only when the status is `operator-approved` **and** the
  current assessment's `approvalApplicable` is true. An approved session whose approval no
  longer applies keeps the approval visible but says it cannot be relied upon. An invalidated
  session offers no approval and no reactivation.
* The historical context panel shows the recorded and the current context per configured
  series (kind, revision, eligibility, applicability), the server's change per series with
  its meaning, configuration change, and explains an unreadable initial context (permanently
  ineligible), a session of an earlier schema, and a temporarily inconsistent current
  context. Missing and ambiguous identities stay listed.
* Mutating actions run one at a time; after any failure the authoritative state is read
  again; nothing is retried. Approval is never presented as permission to activate.

## 3. Status vocabulary

Every label is of an exact backend value (`web/src/nativeSeriesPresentation.ts`). An unknown
value is shown as *Unrecognized: …* with a warning tone and never as a success.

| Domain | Backend values |
| --- | --- |
| Identity | `registered`, `missing-identity`, `ambiguous-identity`, `historical-only` |
| History state | `none`, `complete`, `incomplete`, `conflicted`, `initializedempty` |
| Reference kind | `verified-python-import`, `audited-native-baseline`, `reviewed-reconciliation`, `unsupported`, `incomplete`, `inapplicable` |
| Applicability | `applicable`, `superseded`, `unsupported`, `unavailable`, `baseline-inapplicable`, `baseline-context-changed`, `baseline-evidence-unavailable`, `baseline-audit-unavailable`, `baseline-audit-invalid`, `outdated:*`, `contradictory:*`, `invalid:*`, `unverified:*`, `source-evidence-*` |
| Qualification (overview, on request) | `qualified`, `blocked`, `incomplete`, `not-compared`, `unavailable` |
| Coverage basis | `technical-established`, `operator-attested`, `operator-attested-not-applicable`, `unknown` |
| Reconciliation outcome | `unsupported-retained`, `mapping-insufficient`, `placeholder-accounted`, `episode-identity-established`, `episode-presence-established`, `ordered-release-evidence`, `coverage-established`, `contradictory` |
| External evidence kind | `filesystem-presence`, `operator-presence`, `operator-acquisition` |
| Certificate validity | `valid`, `unverified`, `invalidated` |
| Session status | `collecting`, `insufficient-evidence`, `conditions-failed`, `eligible-for-review`, `approval-pending-verification`, `operator-approved`, `invalidated`, `closed` |

### 3.1 Next supported action

Derived by the server overview from typed fields only (and mirrored for the detail page by
`nextActionFor`, tested against the same cases). It is guidance; the endpoint of the action
still decides and may refuse.

| Condition | Action |
| --- | --- |
| configured name without identity | `register-identity` |
| configured name with several identities | `resolve-configured-identity` |
| reference unreadable | `evidence-unavailable` |
| no history (`incomplete` reference) | `establish-history` (`none-not-configured` when not configured) |
| unsupported history | `review-unsupported-history` |
| inapplicable baseline with a recorded challenge | `supersede-baseline` |
| inapplicable baseline, change not yet recorded | `reassess-baseline` |
| inapplicable baseline, evidence unavailable (TD1) | `evidence-unavailable` |
| reconciliation applicable | `none-reconciled-history-cannot-qualify` |
| reconciliation outdated or contradictory | `review-reconciliation` |
| imported history or baseline not applicable | `review-source-evidence` |
| applicable, external evidence unordered | `review-external-evidence` |
| applicable, qualified (when assessed) | `none-qualified-activation-not-implemented` |
| applicable otherwise | `review-qualification-evidence` (`none-not-configured` when not configured) |

### 3.2 Overview summary counts

Each count has one meaning; categories overlap and are never added together. Unknown counts
(configuration unreadable, qualification not assessed) are shown as *unknown* or *not
assessed*, never zero. The final corrections (§15, R2 and R6.2) separate imported provenance
from current applicability, add primary indicators and move the other counts into a
disclosure; the table below is the Stage 8 original, kept for comparison, and §15.2 is current.

| Count | Meaning |
| --- | --- |
| Configured series | distinct configured series names (several tasks naming one count once); null when the configuration is unreadable |
| Registered identities | configured names with exactly one native identity |
| Missing / ambiguous identities | configured names with no / several native identities |
| No longer configured | native series no configured task names |
| Verified imported histories | rows whose reference is a verified Python import, applicable or not |
| Applicable audited baselines | rows whose reference is an audited baseline that applies now |
| Unsupported histories | unsupported imported histories not reconciled |
| Without historical reference | registered identities with no history |
| Reconciled histories | reviewed reconciliations, applicable or not; never qualifying |
| Inapplicable references (now *References requiring review*) | references that exist and do not apply now |
| Evidence unavailable | references that could not be read or verified now |
| Qualified / qualification incomplete | only when qualification is assessed (existing parity evaluation); qualification is not authority |
| Outstanding operator actions | rows whose next action is not `none-…` |

## 4. Evidence provenance presentation

Distinct sections never merge sources into an apparently verified release record: imported
historical releases, original application observations (with their original sequences),
application outcomes, historical manual receipts, external evidence, the baseline chain,
reconciliation records, and evidence gaps / ordered history refusals. Unavailable quality,
proper count, title digest, acquisition chronology, discovery order and episode attribution
are written "unknown". A confirmed Transmission handoff is always "Confirmed handoff (not a
completed download)". Filesystem presence is never an acquisition, and operator attestation is
labelled as such, never as technical verification. The contract parser itself rejects an
evidence answer that marks a handoff as a completed download or external evidence as an
ordered release.

## 5. Authorization

The backend remains the security boundary; the page reflects it:

* `GET /api/management/native-series/capabilities` (**new**) reports which existing
  operator policies admit the caller (recovery, series import, authority, installation). It
  names nobody else and grants nothing.
* Recovery operators read the overview and evidence and perform historical mutations.
  Series import operators register identities (and see only that action when they are not
  recovery operators). Authority operators read certificates and pending changes and run the
  operator reconciliation. A mutation control is not offered without its policy; read access
  is kept where authorized; a 403 is reported as *Not authorized*, never as a session problem.
* Every POST uses the existing antiforgery token (`X-CSRF-TOKEN` from `/api/auth/csrf`) and
  same-origin credentials. Nothing is logged to the browser console and nothing is written to
  browser storage (both asserted by the detail tests).

## 6. API contracts

Typed contracts: `web/src/nativeSeriesApi.ts`. Values are passed through as stated; every
answer is validated; an answer that claims native authority, a registered identity without a
series id, a missing identity with one, an eligible preview with refusals, a reconciliation
that changes the history state, a handoff as a completed download or external evidence as an
ordered release is a contract failure.

### 6.1 New read endpoints

All are owner scoped, read-only (no write, reconciliation or invalidation from GET), `no-store`,
bounded, with no titles, credentials or tracker addresses, and covered by
`NativeReleaseEventTests.Stage8.cs` (contract and authorization).

| Endpoint | Policy | Contract | Why it is needed |
| --- | --- | --- | --- |
| GET `/api/management/native-series/capabilities` | authenticated | own policy admissions | the page must not offer mutations a user cannot perform |
| GET `/api/management/native-series/references?page&perPage(≤100)&filter&query&qualification` | recovery operator | `state`, `configuration`, `qualification`, `assessedAt`, `summary`, `total`, `filtered`, `items[]` (row: name, normalized, configured, tasks, identity, seriesId, canonicalName, lifecycle, historyState, identification, origin, reference, referenceProblem, qualification, gaps, nextAction, categories, filesystemScopes) | the overview: one bounded read (one reference description per series, as the operational context reads them) instead of one request per series; no persistent cache |
| GET `/api/management/historical-reconciliation/{seriesId}/representation?page&perPage(≤100)` | recovery operator | the original Python rows of the series, titles as digests, plus run, fingerprints, verification, diagnostics | the preview only returns outcomes, not the original rows an operator must review |
| GET `/api/management/authority/certificates/changes?page&perPage(≤100)` | authority operator | open changes: sequence, cause, recorded, scope (`installation`, `this-owner`, `another-owner`), executing | pending changes were only visible as `certificate-change-pending` inside certificates |
| GET `/api/management/operational-validation/sessions/{id}/historical-context` | recovery operator | recorded state, recorded and current context (without owner), current problem, changes, configuration change | the recorded context was not readable per series, and current context not at all |

### 6.2 Additive fields of existing endpoints

* Registration preview: `series[]` (name, tasks, alternateNames).
* Baseline and supersession previews: `requiredChannels` (every channel the policy requires
  of the proposal) and `technicalSources` (channel, disposition, availability, through). Not
  part of any audit (`[JsonIgnore]`), verified by test.
* Factual evidence: `canonicalName`, `lifecycle`, `beginIdentifier`, `aliases`,
  `configuredTasks` and `filesystemScopes` (null when the configuration cannot be read), and
  per baseline chain member: `current`, `auditReadable`, `cutoff`, `cutoffSemantics`,
  `dependsOnAttestation`, `reason`, `channels`, `coverage`, `exclusions`,
  `supersededInvalidations`, `supersessionReason`, `resolution`, read from the member's own
  audit (null when unreadable).

No schema changed: native state 11, authority ledger 3 and operational store 3 are unchanged.

## 7. Preview, confirmation, stale and uncertain outcomes

* A preview binds the exact proposal; any input change marks it outdated and removes the
  confirmation control. Confirmation sends exactly the previewed proposal and revision.
* A request identity is created per previewed proposal and revision and reused for the same
  pair (the backend's idempotency); a different pair gets a new identity.
* One confirmation at a time: the control is disabled while active and a guard ignores any
  further click.
* *Stale* (`*-stale`) and *concurrent* (`series-import-busy`, `*-evidence-changed`) answers
  clear the preview: nothing is confirmed with newer evidence by itself.
* A network failure, a server error (5xx), a cancellation (408) or an unreadable answer to a
  confirmation is an **unknown outcome**: the page says the request may or may not have been
  recorded, disables confirmation, and offers only *Read the current state*, after which a new
  preview is needed. Nothing is ever retried automatically. A refusal with a stated reason
  (4xx with a code) recorded nothing and says why.

## 8. Error presentation

`FailureAlert` distinguishes authentication (sign in again), authorization (not authorized;
other operators may be), contract (the server answered in another form; not a sign-in
problem), unavailable (unavailable, not empty), network, refused (with reason code), stale,
concurrent, resource limit (TD1 is named for `history-evidence-limit`), cancelled, not found,
input not accepted and unknown outcome. A single non-conforming record in the new workspace
is a contract failure of that read, reported as such, never as an authentication error.

**Activity submission history (separate maintenance item, not changed).** The Activity
submission list (`web/src/SubmissionHistory.tsx`) reports every failure, including a client
contract validation failure of a single record (`executionApi.record`), as "Submission
history unavailable. Check your session." This mechanism was established from source: one
record outside the client's accepted vocabulary (entry status, reason or provenance pattern,
ordering mode, origin) makes the whole list unavailable with a misleading session message.
The production record that caused the earlier report was not inspected (no production
access), so which field caused it is not established. It does not affect the Stage 8
workflows, which use their own contracts and error presentation, so it was left unchanged.
*Since corrected* by a separate maintenance change: the production cause was the 64-digit
configuration digest that scheduled executions record as their source generation.

## 9. Performance

Synthetic R4 installation (`NativeReleaseEventTests.HistoricalPerformance.cs`, shared helper):
171 native series (165 imported Python series with 2,475 releases, 5 native-born series with
audited baselines, 1 reconciled unsupported sequence series), 76 configured series, one shared
media inventory, and N retained observations and N retained receipts. Measured over HTTP
through the full application pipeline by the conditional case
`Stage8Performance_ManagementWorkspaceMeasurement` (a no-op unless
`FLEXGET_HISTORICAL_PERF_OUT` is set), in an explicit run on one workstation with no other
test running: `.artifacts/s91-stage8/performance/` (3 passed, 3 min 25 s). Two repetitions;
the table gives the first / second. Allocation is cumulative for the request in the test
process; the peak working set of the process stayed at 492-505 MB.

| Operation | N = 100 | N = 1,000 | N = 10,000 | Response |
| --- | --- | --- | --- | --- |
| Overview, first page (25 of 171) | 1,856 / 1,920 ms, 36 MB | 1,920 / 2,051 ms, 86 MB | 2,590 / 2,292 ms, 84 MB | 20 KB |
| Overview, a filter (inapplicable references) | 2,020 / 1,991 ms | 1,919 / 1,870 ms | 2,141 / 2,160 ms (5 rows: the 5 baselines, TD1) | 0.6-5.7 KB |
| Overview, a filter (evidence unavailable) | 1,916 / 1,830 ms | 1,998 / 1,967 ms | 2,097 / 2,124 ms (5 rows, TD1) | 0.6-5.7 KB |
| Overview, a search | 1,886 / 1,884 ms | 1,921 / 1,938 ms | 2,276 / 2,142 ms | 8 KB |
| Overview, page 3 of all | 1,844 / 1,952 ms | 1,997 / 1,926 ms | 3,307 / 2,133 ms | 19 KB |
| Overview with qualification | 6,649 / 6,489 ms, 122 MB | 7,334 / 7,337 ms, 526 MB | 8,036 / 6,800 ms, 1,281 MB | 22 KB |
| Factual evidence, a baselined series | 188 / 185 ms | 314 / 303 ms | 422 `history-evidence-limit` (TD1) in 23 / 28 ms | 3.9 KB |
| Reference descriptor, a baselined series | 108 / 107 ms | 143 / 138 ms | 137 / 126 ms | 0.9 KB |
| Factual evidence, an imported series | 82 / 54 ms | 171 / 117 ms | 422 (TD1) | 4-8 KB |
| Factual evidence, the unsupported series | 68 / 63 ms | 110 / 106 ms | 422 (TD1) | 1.8 KB |
| Original representation, the unsupported series | 31 / 36 ms | 29 / 30 ms | 58 / 32 ms | 1 KB |
| Capabilities | 1 ms | 1 ms | 2-7 ms | 0.1 KB |

Findings:

* **Requests.** The overview issues 2 requests on first load (capabilities, overview page);
  each filter, search or page change is one more request, re-read on the server (no
  persistent cache of applicability or qualification decisions). Opening a series issues 3
  (capabilities, evidence, reference), plus the light authority overview for authority
  operators; every other tab loads only when opened. There is no per-series request pattern.
* **Overview cost** is about 2 s at every N: one reference description per series in one
  coherent reading. It does not grow with retained records because baseline applicability
  fails closed at TD1 before reading them.
* **Qualification** is opt-in: it runs the existing parity evaluation of every series and
  costs 4.5-6 s more, allocating up to 1.28 GB at N = 10,000 (TD2). It is never loaded by
  default.
* **TD1.** At 10,000 retained records every baseline is `baseline-evidence-unavailable` and
  the factual view answers `history-evidence-limit`; the page shows *Evidence unavailable*
  and names TD1. It is never shown as an empty library.
* **Frontend.** The workspace is code-split: `NativeSeries` 14 kB and `NativeSeriesDetail`
  55 kB (minified) load on first visit only; the main chunk is 971 kB (1,039 kB before
  splitting; the pre-existing size warning remains). Large collections are paged ten (detail)
  or 25 (overview, rows, changes) at a time. In the browser journeys on the small synthetic
  installation a filter change took under 2 s end to end.
* The baseline form re-renders only the edited channel (memoized); without it, filling the
  six channels was measurably slow in the component tests.

## 12. Operator guide

**Register a configured series.** Native series → filter *Missing native identity* →
*Register…* on the row. Check the tasks and alternate names, acknowledge that registration
establishes identity only, and register. A reused identity is not a second one. History
stays *No history*.

**Establish an audited baseline.** Open the series → Baselines → *Establish an audited
baseline…*. Enter the cutoff and choose how it is read; check the instant shown. For every
channel choose a disposition and availability, describe the scope, give at least one
reference; for an attestation give your basis and technical limitation, and only if true make
the required statement and confirm sufficient knowledge. Add an exclusion only for an exact
execution and entry you know does not concern the series. Preview; resolve every refusal;
review the summary; confirm.

**Inspect historical evidence.** Open the series → Historical evidence. Each source is
separate; "unknown" means unknown; a confirmed handoff is not a completed download.

**Record supported external evidence.** Open the series → External evidence. Inspect a
configured task scope (presence only), or record operator presence or acquisition with your
own statement. Change a status with a reason; nothing is deleted.

**Review unsupported history.** Open the series → Unsupported history. Review the original
rows, propose an interpretation per row, preview, and record only an eligible
reconciliation. It does not change the history state or qualify the series.

**Request a bounded coverage assessment with a reconciliation (optional).** On the same tab,
check *Also request a bounded historical coverage assessment*. Enter the cutoff and choose how
it is read, then complete every channel exactly as for an audited baseline. Make a statement
only when it is true. Add an exclusion only for an exact retained receipt that you know
concerns another series. Preview: the coverage block states whether the server established
coverage, its refusals and its technical findings. The server requires every original row
accounted for, no original row recording a download, and no external presence without
chronology. Any change to a row, the cutoff, a channel, an exclusion or a statement makes the
preview outdated; preview again. Coverage is not an audited baseline. It leaves the history
state unchanged and qualifies nothing.

**Read imported histories correctly.** *Imported Python history* names provenance only. Whether
it applies now is the *Applies now* column (overview) or *Current applicability* (detail).
*Imported histories that do not apply* are imported histories whose source evidence is
contradicted or cannot be established; they also count among *References requiring review*.
An import that a later supported import found replaced in place is no longer an imported
history at all; it is counted as unsupported history.

**When the overview says "Changed meanwhile".** An input (configuration, Python source, native
evidence, a historical reference or the store identity) changed while the overview was
assembled. Nothing of that reading is shown. Rows still on the page are the previous reading,
marked as such, and offer no action. Read again once the change has finished.

**Reassess or supersede an invalidated baseline.** Open the series → Baselines. *Reassess*
records a challenge when evidence changed. With a recorded challenge, *Supersede…*: resolve
each challenge, complete a fresh assessment, preview and confirm. Earlier members stay.

**Understand qualification limitations.** The Reference and qualification tab says whether the
reference may take part in qualification and why not; qualification itself is decided by
parity evidence; reconciled histories cannot qualify; qualification is not authority.

**Review operational historical context.** Operational validation → Historical context of the
session: recorded against current, per series; a change requires a fresh session.

**Interpret pending certificate changes and approval states.** An open certificate change makes
earlier certificates unverified until verification; it is not an approval and cannot be
dismissed. *Approval pending verification* is not an approval; an approval that no longer
applies cannot be relied upon; neither is permission to activate native acceptance, which is
not implemented.

## 13. Remaining limitations

* **TD1 historical ledger scalability: open.** The fixed historical ledger limit is unchanged;
  at 10,000 retained records historical assessments fail closed and the UI reports evidence
  unavailable and names TD1. Must be resolved before S10.
* **TD2 readiness processing and allocation: open.** The opt-in qualification column uses the
  existing parity evaluation (up to 1.28 GB allocated at N = 10,000); no general performance
  redesign was made.
* **TD3 residual evidence consistency: unchanged.** External file changes undone before any
  observation, coordinated restoration of every database, and the interval between the final
  operational context verification and the persistence of the approved status remain. The UI
  resolves none of them and relies on no approval for authority.
* Reconciled historical series remain ineligible for independent qualification.
* Installations without a Python source cannot establish the required final copy.
* The intermittent compatibility parser timeout (50 ms regular expression limit under load)
  remains documented.
* The overview re-reads every series for each page, filter and search (about 2 s on the
  synthetic installation); there is deliberately no cache.
* ~~The reconciliation form does not offer the optional bounded coverage assessment.~~
  Resolved by the final corrections (§15, R3).
* The next action of the detail page mirrors the server's overview rules in TypeScript
  (`nextActionFor`, tested case by case); it is guidance only.
* Pending approval, approval applicability after a real approval, and a standing certificate
  becoming unverified were not exercised in a browser (§10).
* The Activity submission history message was a separate maintenance item (§8), since
  corrected.
* ~~The floating sign-out control of the existing shell can cover content.~~ Resolved by the
  final corrections (§15, R6.1).
* Two existing frontend files (`TaskSummaryCard.tsx`, `ordering.ts`) were already not
  Prettier-formatted at the baseline and were left unchanged.
* Native acceptance authority remains unimplemented; no control activates it.
