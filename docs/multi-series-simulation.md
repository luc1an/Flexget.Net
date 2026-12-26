# Multi-series captured RSS preview

This checkpoint extends the existing native pipeline, not a second task runner.
The captured RSS API now compiles actual expanded subscriptions into immutable
per-series rules, matches captured entries, evaluates relevant copied history and
selects the best eligible release using the existing `QualityValue` ordering.
Execution, downloads, RSS fetching, Transmission, notifications, scheduling and
legacy writes remain disabled. Full T2/runtime parity is not claimed.

## Supported configuration

The captured-input profile accepts:

- Multiple string subscriptions: `series: [Wardens, Northern Harbor]`.
- Mapping entries within the list, with per-series `identified_by: ep`, `quality`,
  boolean `upgrade`/`propers`, canonical episode `begin`, `alternate_name`, `exact`
  and `from_group`. Existing parse-only identification options remain available.
- Advanced grouped configuration with `settings` and identifier-style named series lists. Scalar
  per-series settings override group values. Overlapping container settings are
  blocked until their merge behavior has its own verified profile.
- Default season-pack rejection. Explicitly enabling pack selection stays unsupported.

No individual show name is hardcoded in production. Subscriptions are normalized
and deduplicated conservatively. Reverse alphabetical matching and automatic exact
matching for prefix-related configured names follow the inspected Python helpers.
Aliases parse into their canonical configured subscription and share its history
and release competition. A parseable title outside subscriptions remains undecided
with `series-not-subscribed`, rather than becoming an accepted episode.

The API enables this profile through the internal `PreferBestSeriesRelease` request
context. Existing CLI/differential profiles retain their prior supplied-order
configuration semantics unless explicitly opting into the new context. The YAML is
never rewritten into a one-show projection or stripped of unsupported options.

`auto` string subscriptions require an existing legacy series whose identification
is `ep` or unresolved (`auto`, empty or NULL). Unresolved identification supports the
episode preview only after validating that all stored episode rows use valid `ep`
identifiers; an empty history is allowed. Conflicting or mixed identification still
blocks acceptance. The copied identification is never updated. A missing legacy
series remains an explicit history blocker for auto subscriptions. Explicit `identified_by: ep` supports a
verified empty series query. Non-episode acceptance, multi-episode releases, target/
timeframe/multiple-quality policies, convenience quality-named groups, duplicate
normalized declarations, arbitrary regex/options and broader tracking remain blocked.
`end` is not silently treated as a Python series option. Configured begin currently
requires canonical `SxxExx` syntax; stored unpadded placeholders are handled separately.

## Selection and Python differences

After existing seen/retry and task-level quality filters, per-series quality
restrictions remove ineligible candidates. Candidates group by canonical subscription
and single episode, then order by the existing five-component quality model,
proper count and stable captured ordinal. There is no separate resolution score.
The model provides the requested resolution preference and existing source/codec
comparisons. Complete series-scoped history and the existing acceptance evaluator
then gate duplicates, upgrades, propers and begin/tracking behavior.

The requested preview policy intentionally differs from raw Python `series`:

| Behavior | Pinned Python 3.22.6 | Captured preview policy |
| --- | --- | --- |
| Competing episode releases | `process_series` selects the first acceptable entry in supplied order | Evaluate the highest eligible quality first, then reject inferior eligible candidates once a winner exists |
| Per-series quality mismatch | `process_quality` removes the entry from further series processing without rejecting it | Return an explicit quality-prohibited rejection |
| History/upgrade/proper/begin checks | Source methods determine eligibility | Reuse the native source-verified evaluator; never override a duplicate/history rejection to manufacture a winner |

These differences implement the user's requested preview behavior; they are not
claimed as unconfigured Python runtime parity. The API sets `sourceVerified=false`
and adds a fixed policy trace for affected ranking/rejection decisions. Supported
single-candidate source branches keep their separate evidence status. A winner
still becomes undecided if any required configuration/content/history fact is
unsupported. A final acceptance never means a real download occurred.

The pure evaluator preserves supplied order; sorting is confined to this explicit
pipeline profile. Episode snapshots are immutable and series-scoped. No decision
learns from earlier simulated entries, and histories for equal episode/quality keys
in different series do not collide. Existing limits and cancellation remain active.

## Legacy evidence

The existing read-only bridge retrieves histories only for subscriptions matched
by the captured entries. Seen/retry facts remain task-wide. Required selected-series
schema, parent links, identity, quality, proper and downloaded flags are validated;
missing or ambiguous evidence cannot imply empty history. Total state/row limits
remain bounded. One incompatible required scope currently blocks the shared preview
state conservatively rather than guessing independent partial transactions.

Stored and configured canonical episode begin boundaries apply before per-series quality,
proper and upgrade decisions. The bridge follows two concrete source findings:

- `db.set_series_begin` preserves an identifier's original zero padding, while
  `Episode.__lt__` compares season/number fields. An unpadded, unreleased begin
  placeholder may therefore be represented canonically after validating its fields
  and parent. Unpadded rows with releases are **not** merged into canonical entities;
  their ORM lookup identity remains unverified and they block acceptance.
- `Season.completed` and `get_latest_season_pack_release(downloaded=True)` consult
  downloaded release flags. A proven empty/non-downloaded historical season does
  not exclude episode candidates. Missing season-release schema, invalid flags or
  downloaded pack history still blocks the ep-only profile. No season-pack acceptance
  is implemented.

These are read-only representations. The database is never repaired, migrated,
checkpointed or rewritten. Fixed history-error families identify the failing evidence
category without returning private values.

## API and UI

Existing request fields and authentication/CSRF remain unchanged, including explicit
`showTitles` opt-in. Defaults withhold actual titles, extracted names, URLs, private
configuration values and legacy identifiers. Title visibility is included in the
opaque run identity so redacted and opted-in requests do not share a report ID.

Each entry adds closed-vocabulary fields:

| Field | Examples |
| --- | --- |
| `subscription` | `matched`, `unmatched`, `not-evaluated` |
| `eligibility` | `eligible`, `ineligible`, `quality-prohibited`, `season-pack-disabled`, `not-subscribed`, `unknown` |
| `ranking` | `best-eligible`, `inferior-eligible`, `not-ranked` |
| `history` | `downloaded`, `upgrade-allowed`, `proper-replacement`, `before-begin`, `no-downloaded-match`, `unknown`, `not-required` |

Existing parsed episode/quality, optional visible titles/names, downloaded count,
final reason and bounded trace remain available. These fields do not suppress final
unsupported blockers. The UI displays them separately and labels preview-policy
evidence. Its typed decoder accepts missing additive fields from older backends and
rejects unknown/private status strings. No new app shell or input import is added.

## Subsequent SQLite/filesystem correction

The earlier local review above used mounted copies. The subsequent investigation
verified the running **uploaded** active pair read-only, with ignored local evidence.
The public-example replay now reports complete per-series SQLite history and
source-verified rejections independently of `exists_series`. The known task-independent
`web_server` root no longer blocks this captured profile. Unknown roots and all
remaining unsupported rules still block. Quality-first selection remains a labeled
preview policy; missing filesystem evidence cannot be bypassed by that policy alone.
