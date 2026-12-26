# Installation authority and acquisition

This is the operator's reference for what FlexGet.NET may send to Transmission, from which history it decides, and what it does when it cannot tell. The steps for moving an installation from Python FlexGet are in [upgrading](upgrading.md). Request and response details are in [controlled execution](controlled-execution.md).

## What allows an acquisition

All of these must hold at the moment of the submission:

| Condition | Who decides it |
| --- | --- |
| The storage belongs to this installation | Checked at startup ([installation storage](installation-storage.md)) |
| The two databases belong together | Checked before every submission |
| `FLEXGET_TRANSMISSION_ENABLED=true` | Deployment setting, off by default |
| The authority is `legacy` or `native`, not `activating` or suspended | Recorded in the execution database |
| The account is the execution owner, under native authority | Recorded at activation |
| The Transmission origin of the task is the approved one | Deployment setting and task configuration |
| The history of the series is usable | Read for every evaluation |
| A person confirmed the plan, or the owner granted the schedule standing authorization | The operator |

None of these follows from another. In particular:

* **An import is not an authorization.** It fills the history that later decisions read.
* **Readiness is not an authorization.** It checks configuration and stored evidence. It never reports that Transmission, a feed, the media folders or a mail server can be reached.
* **An enabled schedule is not an authorization.** An enabled schedule without a valid grant is recorded as blocked when it falls due, and nothing is submitted.
* **Activation is not an authorization.** It selects the history. Execution settings and grants stay as they were.

## Installation authority

The execution database records one authority for the whole installation.

| Recorded | Decisions are made from |
| --- | --- |
| `legacy` (also when nothing is recorded) | The copied Python database, with native submissions added to it |
| `activating` | Nothing. Every acquisition is refused until the transition ends |
| `native` | The native history. The Python database is not read for decisions |

A missing Python database never changes the recorded authority. Under `legacy` it suspends execution.

Read it under **Settings → Installation Migration**, or with `GET /api/management/installation`. Both need an account listed in `FLEXGET_INSTALLATION_OPERATOR_IDS`. `authority` in the answer is the effect now, `recorded` is what was recorded, and `reason` says why an installation is suspended.

### Activation

Activation imports the Python library a last time and then records native authority. The operator states that Python FlexGet has stopped and that backups were taken. **The application cannot verify either statement.**

It imports the library of the signed-in account, and only that account can execute afterwards.

It is refused, and nothing changes, when:

| Code | Meaning |
| --- | --- |
| `transition-statements-required` | One of the two statements is missing |
| `transition-unsafe:schedules-not-quiescent` | A scheduled occurrence is not settled |
| `transition-unsafe:submissions-unresolved` | A submission is uncertain. Reconcile it first |
| `transition-unsafe:database-pairing-…` | The databases do not belong together |
| `transition-python-library-unavailable` | The configured Python database is missing |
| `transition-final-import-…`, `transition-shared-history-…` | The last import did not complete |
| `transition-source-changed` | The configuration or database changed meanwhile |
| `installation-already-native` | It was activated before |

The result lists how many series are `executable` and which are `withheld`, with a reason for each. `executable` means only that the history can be read.

If the process stops during activation, the authority stays `activating` and everything stays suspended. Activate again, or roll back.

### Rollback

Rollback records `legacy` again. It is possible only while no submission was started after activation. Once one was, it is refused with `rollback-would-lose-native-acquisitions`, because the Python database does not know about it. There is no way around this refusal, and restoring an older database is not one.

Rollback does not start Python FlexGet, and it needs the copied Python database. After that copy was [retired](upgrading.md#5-retire-the-python-database), rolling back leaves execution suspended until a configuration and database pair is uploaded again.

## Historical completeness

Every series has a history state:

| State | Meaning | Automatic acquisition |
| --- | --- | --- |
| `Complete` | Fully imported | Possible |
| `InitializedEmpty` | A reviewed baseline states what is known | Possible while the baseline applies |
| `None`, `Pending` | Registered or not yet imported | Withheld |
| `Incomplete` | Something could not be imported | Withheld |
| `Conflicted` | Evidence contradicts itself | Withheld |

A series without history is never treated as new. Registering a series gives it an identity and no history.

A **frozen history** comes from the per-series authority of release 0.11.0. Its imported records cannot be changed, and while any remain the whole installation is suspended with `series-authority-outstanding`. This build never creates a freeze and never removes one. Settle it with the build that recorded it, before upgrading.

### Initialize a baseline

Use a baseline for a configured series that Python never recorded. It states what is known up to a date, for each source that could hold an earlier download. It does not state that nothing was ever downloaded.

A recovery operator does this on the history page of the series, opened from **Settings → Advanced and Diagnostics → History diagnostics and series registration**. The server checks the sources it can read. What it cannot read needs a specific statement by the operator. Known contradictions and unresolved submissions cannot be overridden.

A baseline can stop applying when a source changes. The series is then withheld until it is assessed again.

## From release to receipt

1. The release is evaluated against the history.
2. The torrent is fetched and checked, and the release is evaluated again.
3. One transaction writes the **reservation** (the torrent and the episode, movie or number) and the **intent** to submit.
4. The evidence is checked a last time, and the torrent is sent once.
5. The outcome is recorded in the receipt and in the history.

The reservation is what prevents a second submission, also after a restart, from another task or by hand. It is tied to the address of the Transmission service, see [changing it](deployment-preparation.md#changing-the-transmission-address).

### Uncertain outcomes

If the answer of Transmission is lost, or the process ends after the intent was written as sending, the outcome is **uncertain**. The reservation stays. Nothing is sent again automatically.

1. Choose **Reconcile with Transmission** on the receipt. It only looks for the torrent. If it is there, the submission is complete.
2. If it is not there, the outcome stays uncertain. An absent torrent may have been sent and then removed.
3. A recovery operator can then decide under **Settings → Advanced and Diagnostics → Acquisition recovery** that it did or did not happen. "Did not happen" asks Transmission once more and releases only that reservation. A later run may then submit the release again.

**Acknowledge operator review** under Schedule only records that somebody looked. It changes no outcome and releases nothing.

Stopping the process before the intent is written as sending leaves nothing reserved.

### Repeated downloads of one quality

Some histories hold an episode that was downloaded twice in the same quality, for example an original and its proper. With `FLEXGET_REPEATED_DOWNLOAD_EXECUTION_ENABLED` off, which is the default, **every** release of a task with such a history is withheld with `repeated-download-history-withheld`. Previews still show the decisions.

Only the exact value `true` turns it on. Review the previews first. It changes neither the quality rules nor the proper rules.

Note that the first proper FlexGet.NET acquires creates such a history itself.

## Numbered (sequence) series

Releases that are numbered without seasons are supported with the rules of Python FlexGet 3.22.6: import, begin, quality, propers, duplicates, controlled, scheduled and manual acquisition.

* `010` and `10` are the same number. Numbers are compared as numbers.
* A subscription with a begin and **no downloads yet** is authorized only by native history whose source was verified at the import. Before activation it is refused with `sequence-begin-only-requires-native-history`. It is never turned into an empty baseline.
* A numbered series that has neither downloads nor a begin is withheld.
* `{{series_season}}` is the current UTC year in the download folder. The year is not part of the reservation.
* Series identified by date or by a custom id are not supported for acquisition.

Manual addition of a number has limits:

* It needs native authority.
* The torrent metadata must show one number of exactly one numbered series. Magnets are refused, and the number cannot be typed or chosen.
* A number that was already acquired is refused, also as a proper.
* A number below the begin is accepted, because the begin is a rule for tasks.

## Without Python FlexGet

Under native authority neither Python nor its database is needed for decisions, scheduling, manual addition, recovery or restarts. The status page then shows the Python database as `not-required`. The steps are in [upgrading](upgrading.md#5-retire-the-python-database).

FlexGet.NET never writes to the Python database, so Python FlexGet does not learn what FlexGet.NET acquired. **Never run both against the same feeds and Transmission.**
