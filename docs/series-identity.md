# Verified series identity

The imported Python FlexGet library is the only source of series identity. This
document describes how a configured series name is resolved against it, and what
happens when the evidence is missing.

## The problem

Python FlexGet stores every series it has seen in the `series` table of its own
SQLite database, with a canonical `name`, a normalized `name_lower` and the
`identified_by` mode the series was last stored with. Configurations normally name
a series with a plain string:

```yaml
tasks:
  shows:
    rss: https://example.invalid/feed
    series:
      - Wardens
```

That configuration means `identified_by: auto`. Python FlexGet resolves the name
against the database and uses the stored identification:

* `flexget/components/series/series.py` looks the name up in `db.Series` and passes
  the stored `identified_by` into `parse_series`.
* An `auto` identification is derived from the stored episode history by
  `db.auto_identified_by`: the episode type locks in at two seen episodes, a single
  known type locks in at three episodes and any type locks in at five episodes.

Before this milestone FlexGet.NET could not verify that evidence. A plain series
name was parsed with the automatic mode only, and a series that existed only under a
legacy alternate name was reported as unsupported
(`legacy-series-alias-resolution-unsupported`). The task then stayed undecided.

## The resolution

`src/FlexGet.Api/Simulation/LegacySeriesIdentities.cs` resolves the configured names
against the imported library. It is read only: no series is created, renamed or
migrated, and the database is never written.

* A name matches the series with the same normalized canonical name, or the series
  that owns the legacy alternate name with that normalized name.
* A name that more than one series claims is **ambiguous**. No series is selected;
  the entry reports `ambiguous` and the task stays undecided with
  `legacy-series-identity-ambiguous`.
* The identification of the resolved series is the stored one when it is concrete.
  An automatic or missing stored value is derived from the stored episode history,
  exactly like `db.auto_identified_by` does. A tie is broken deterministically by
  the type name, where Python depends on the row order of its query.
* The resolved identity is carried into the plan as evidence
  (`DecisionPreviewRequest.SeriesIdentities`). The pure decision engine never reads
  a database.

## What the identification changes

Only the **episode** identification is applied to the parser. It is the one
identification whose history this runtime can evaluate, and it makes the parse
identical to Python FlexGet for an episode-identified series: a release that is
numbered by date is no longer accepted for a series that is stored as episodes.

Any other stored identification keeps the automatic mode and the existing
fail-closed behaviour. The task stays undecided with
`legacy-series-identification-unsupported`, because the episode history of such a
series cannot be verified here. The resolved identification is still reported, so
the reason is visible.

An explicit `identified_by` in the configuration always wins over the stored one,
exactly like Python FlexGet, where the configured value is only replaced when it is
`auto`.

## Reported status

Every simulation entry carries a closed `seriesIdentification` status:

| Status | Meaning |
| --- | --- |
| `ep`, `date`, `sequence`, `id` | The identification that was used. |
| `auto` | The identification is still automatic; there is not enough history. |
| `ambiguous` | More than one legacy series claims the configured name. |
| `unsupported` | The stored identification is not recognized. |
| `unverified` | The name has no legacy identity at all. |
| `not-evaluated` | No series was matched. |

The status never contains a legacy identifier, a name or a path.

## Remaining limits

* A series that is identified by date or sequence is not evaluated; the runtime
  supports episode-identified series only.
* A configured name that differs from the canonical name is matched against the
  release title, so the release titles must use the configured spelling. The legacy
  alternate names of the *library* are used to find the history, not to match
  titles.
* Identity and history are read from one private, bounded standalone copy per
  simulation. Both reads are read only and describe the exact bytes used for the
  source fingerprint. The mounted source is checked for changes after copying and
  reading. A SQLite read lock protects copying. WAL databases and nonempty journal
  sidecars are rejected because sidecars are not imported.
* Resolver errors block every candidate, including explicit identifications.
* Episode reservation keys use the canonical legacy name; destination templates
  continue to use the configured subscription name.
* The identity resolution uses the same normalized spelling as Python FlexGet
  (`normalize_series_name`), implemented once in `SeriesReader.NormalizeName`.
