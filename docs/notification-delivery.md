# Notification delivery

A notification is a **secondary effect** of a controlled execution. It never
changes an entry, it never authorizes an execution, and its failure never
changes the outcome of an execution that already happened.

This document describes the notification architecture of FlexGet.NET, the
configuration that it accepts, the delivery outcomes that it reports, the
security controls that it applies, and the boundaries that separate it from
the preview and from the submission.

## Scope and boundary

| Concern | Rule |
| --- | --- |
| Delivery point | Only inside a confirmed execution (`POST /api/execution/confirm`), after the receipt, the native state and the reservation are durable. |
| Preview (`/api/execution/plan`) | Never delivers a message and never contacts a notifier. |
| Simulation (`/api/simulation/run`) | Never delivers a message and never contacts a notifier. |
| Entry decisions | A notification never accepts, rejects, un-decides or reorders an entry. |
| Authorization | A notification never bypasses the confirmation, the source lease, the fingerprint check or the Transmission origin approval. |
| Repeat | A repeated confirmation returns the stored receipt unchanged and never delivers a second message. |
| Retries | There are none. A failed delivery is reported, never retried, and an interrupted attempt is recovered as interrupted and never retried either. |

The delivery happens in `TaskExecutionCoordinator.Execute`, after the receipt has
been saved and the native state has been remembered, and after the source lease
has been released:

```text
confirm -> acquire -> submit -> receipt -> native state -> lease released -> notify
```

The notification configuration that is used is the configuration that the
confirmation read from the authoritative source. It is never the configuration
of the preview: a configuration change between the preview and the confirmation
is caught by the fingerprint of the plan, and the entry stops with
`execution-sources-changed` before anything is acquired or submitted.

## Configuration

The configuration is the upstream `notify` configuration of FlexGet 3.22.6. The
reader reproduces the upstream schema: the same sections, the same options, the
same defaults and the same closed set of properties.

```yaml
tasks:
  fixture_task:
    notify:
      entries:
        what: [accepted]
        title: '{{title}}'
        message: '{{series_name}} season {{series_season}} episode {{series_episode}}'
        via:
          - email:
              to: someone@example.com
              smtp_host: mail.example.com
              smtp_port: 587
              smtp_username: fixture-user
              smtp_password: fixture-password
              smtp_tls: true
      task:
        always_send: false
        title: 'Task {{task}}'
        via:
          - flexget_webhook:
              url: https://hooks.example.com/flexget
              secret: a-shared-secret
```

### Sections

| Section | Meaning | Upstream options |
| --- | --- | --- |
| `entries` | One message per selected entry. | `title`, `message`, `template`, `what`, `via` |
| `task` | One message for the whole run. | `title`, `message`, `template`, `always_send`, `via` |
| `abort` | Fires when a task aborts. A controlled execution has no abort event, so the section is reported and never delivered. | `title`, `message`, `via` |

`what` selects the upstream entry containers `entries`, `accepted`, `rejected`,
`failed` and `undecided`; the default is `[accepted]`. `always_send` is
accepted in the `task` section only. `via` is required in every section and
accepts one notifier per list item.

A `template` option names a template file of the upstream template store. This
runtime has no such store, so such a section is reported as
`notification-template-file-unsupported` and is never delivered.

### Placeholders

A title or a message may contain the upstream placeholders
`{{series_name}}`, `{{series_season}}`, `{{series_episode}}`, `{{title}}` and
`{{task}}` (also `{{task_name}}` and `{{task.name}}`). The template engine is
deliberately limited to the `{{name}}` construct: a Jinja statement block is
rejected instead of being delivered with its markup visible. An unknown
placeholder, and `{{series_episode}}` of a release of a numbered series, which has
none, renders as an empty value. FlexGet 3.22.6 instead reports an error and sends the
template text unrendered. A template that is malformed, too long or uses an unsupported
construct is reported as `notification-template-malformed`,
`notification-template-too-long` or `notification-template-unsupported` and is
never delivered.

## Supported mechanisms

Two mechanisms are delivered. Every other notifier of the upstream notification
framework is reported as `notification-mechanism-unsupported` and is **never**
counted as delivered.

### `email` (upstream SMTP notifier)

The upstream email notifier and its options are reproduced exactly: `to`,
`from`, `autofrom`, `smtp_host`, `smtp_port`, `smtp_username`, `smtp_password`,
`smtp_tls`, `smtp_ssl` and `html`. The defaults are the upstream defaults:
`flexget_notifer@flexget.com`, `localhost` and port `25`.

The dependent options of the upstream schema are enforced:

| Condition | Code |
| --- | --- |
| `smtp_username` without `smtp_password`, or the other way round | `notification-email-credentials-incomplete` |
| `autofrom: true` | `notification-email-autofrom-unsupported` |
| An option outside the closed upstream set | `notification-email-options-unsupported` |
| A placeholder inside any option of the notifier | `notification-email-options-templated` |

The inspection of the options is **recursive**: a placeholder inside a nested
sequence (a list of recipients, for example) or inside a nested mapping is
refused exactly like a placeholder in a top-level option. A recipient such as
`{{recipient}}@example.com` inside a `to` list is never sent as a literal
address. The refusal happens before the transport is bound and before the
server is contacted, so a rejected configuration never opens a connection and
never delivers part of a list.

`smtp_tls` and `smtp_ssl` are **independent flags**, exactly as they are in the
upstream runtime: `smtp_ssl` selects the implicit TLS transport and `smtp_tls`
selects the explicit `STARTTLS` handshake. The upstream schema declares
`smtp_ssl` as dependent on `smtp_tls`, but the upstream validator injects the
schema defaults into the configuration before it evaluates that rule, and the
default of `smtp_tls` is `false`. The rule is therefore always satisfied
upstream, and `smtp_ssl` on its own is a valid upstream configuration. This
runtime reports the same configurations as the upstream and refuses the same
ones.

The requirement that a credential is only ever written to a protected session is
a **transport security policy**, not a schema rule, and it is enforced by the
transport:

| Condition | Code |
| --- | --- |
| A credential is configured and neither `smtp_tls` nor `smtp_ssl` is set | `notification-smtp-tls-required` |

The transport performs the SMTP conversation itself: the greeting, `AUTH PLAIN`,
the optional `STARTTLS` upgrade with full certificate verification, `MAIL FROM`,
`RCPT TO`, `DATA` and `QUIT`. A server that does not advertise `STARTTLS` while
`smtp_tls` is requested is reported as `notification-smtp-starttls-unsupported`;
an untrusted certificate is reported as `notification-smtp-tls-failed`.

The credential is only ever written to a session that protects it:

- The implicit TLS handshake of `smtp_ssl` happens immediately after the TCP
  connection and **before** the greeting of the server is read.
- The explicit `STARTTLS` handshake of `smtp_tls` happens **before** the
  authentication.
- A configuration that asks for a credential without a TLS option never
  contacts the server at all, so no credential is ever written in the clear.

A message is delivered when the server acknowledges it after `DATA`. The `QUIT`
and the disposal of the connection are best effort: a server that closes the
connection after the acknowledgement has already accepted the message, and the
delivery is reported as `delivered`.

### `flexget_webhook` (native extension)

The webhook notifier is a **native FlexGet.NET extension**. It has no
counterpart in the upstream FlexGet 3.22.6 notification framework, and upstream
FlexGet would reject the notifier as unknown. The name is namespaced so that it
can never collide with an upstream notifier.

Its options are `url`, `secret` and `timeout_seconds` (default `10`, maximum
`60`). One JSON object is posted per message:

```json
{"task":"fixture_task","entry":"E1","title":"...","message":"...","html":false}
```

The target is bound by the same address rule as a configured RSS feed: the host
is resolved, and a private, reserved or loopback address is refused with
`notification-webhook-address-not-allowed`. Redirects, proxies and cookies are
disabled, and the connection uses only the validated addresses. An address that
is mapped into IPv6 is mapped back to IPv4 first, so an IPv4-mapped IPv6 address
never reaches a private address.

**The delivery of a webhook always uses HTTPS.** A webhook whose address is not
`https` is refused with `notification-webhook-tls-required` before the remote
service is contacted, whether or not a secret is configured. The secret is the
most obvious reason, but the payload itself names the task, the title and the
message of the notification, and a private address is refused, so a webhook that
was delivered in the clear would have sent its content to a public host without
any benefit. There is therefore no documented reason to support an
unauthenticated HTTP webhook, and none is supported.

A placeholder inside a notifier option is reported as
`notification-webhook-options-templated` before the remote service is
contacted. A template expression is never sent as a literal address or a literal
credential.

## Delivery outcomes

Every attempt produces exactly one outcome. The outcome is explicit: a
mechanism that could not be delivered is never reported as delivered.

| Status | Meaning |
| --- | --- |
| `delivered` | The transport handed the message over and the peer acknowledged it. |
| `failed` | The transport refused or failed to deliver the message. |
| `timed-out` | The transport exceeded its bounded timeout. |
| `skipped` | The configuration asked for no message at this point. |
| `unsupported` | The configuration asks for a mechanism or an option that this runtime does not deliver. |
| `interrupted` | The outcome of the attempt is **unknown**: the process stopped after the attempt had begun and before its outcome could be recorded durably. |

An interrupted attempt is never reported as `delivered` and never as definitely
`failed`. The remote service may or may not have accepted the message, and this
runtime does not guess.

The outcomes of one execution are stored on the execution receipt as the
`notifications` array. Every entry carries the identity of the notifier, the
mechanism, the status, a stable code, an optional detail and the identifier of
the entry the message belongs to:

```json
{"identity":"entries.0","mechanism":"email","status":"failed","code":"notification-smtp-connection-failed","detail":null,"entryId":"E1"}
```

A code never names a host, an address, a task, a plugin, a value or a
credential.

Notifier mechanism names use a bounded lowercase identifier with digits,
underscores and hyphens. Unknown names such as `custom-notifier` remain visible as
unsupported outcomes in confirmation and history. Invalid names produce a generic
configuration outcome rather than an invalid receipt.

### Identity of a notifier

The identity of a notifier is stable and is derived from the section and the
ordinal of the notifier inside it:

| Identity | Notifier |
| --- | --- |
| `entries.0` | The first notifier of the `entries` section. |
| `task.0` | The first notifier of the `task` section. |
| `abort.0` | The first notifier of the `abort` section. |
| `abort` | The `abort` section without a notifier. |
| `notify` | The `notify` configuration itself, when it cannot be used. |

The identity never contains a destination, a credential or a token. Every
notifier of a section is reported on its own: a template that cannot be
rendered never hides the outcome of another notifier of the same section, and
an unsupported notifier never hides the outcome of a notifier that could be
delivered.

### Durable lifecycle

The lifecycle of a notification is durable. Every step of it is written to the
ledger of the execution before the next step begins:

| Step | Durable state | Written |
| --- | --- | --- |
| The execution starts and requests a notification. | The registration is opened (`pending`). | Before the receipt of the execution is written. |
| The execution completes. | The receipt, the registration of the complete expected set and the `pending` state of every notifier of that set. | **One transaction**, before any notifier is contacted. |
| The notifier is contacted. | `in-progress` | Before **that** notifier is contacted. |
| The outcome of the notifier is known. | `delivered`, `failed`, `timed-out`, `skipped` or `unsupported` | After the delivery of **that** notifier, on its own. |

The registration of the notifications is the durable record of the **complete
expected set** of the notifiers of an execution. It is written in the same
transaction as the receipt of the execution, so a completed execution always
carries either the complete registration of its notifications or the explicit
record of an interrupted registration. There is no window in which a completed
execution exists without the record of its notifications, and there is no
window in which the registration of a part of the expected set is durable.

The ledger (`notification_attempts` in the execution ledger) is the only source
of truth of a reported outcome. The receipt is rebuilt from it on every read,
so an outcome that was not persisted is never reported.

A failure of the persistence never changes the outcome of the execution, never
repeats a Transmission submission and never claims an outcome that was not
written. An attempt whose outcome could not be persisted stays `in-progress`
and is reported as `interrupted`.

A registration that could not be written is not hidden: the receipt and the
interrupted registration are written instead, every notifier of the expected set
is reported as `interrupted` with the code
`notification-registration-interrupted`, and **no notifier is contacted**,
because a notifier without a durable intent has no outcome that could be
recorded.

### Registration states

The registration of the notifications of an execution has exactly one of these
states:

| State | Meaning |
| --- | --- |
| `pending` | The execution asked for notifications and has not completed yet. The registration is open. |
| `registered` | The completion transaction wrote the receipt and the complete expected set of the notifiers. |
| `interrupted` | The registration could not be completed, or the process stopped while it was open. |

A registration in the state `pending` is never read as a completed
registration, and a missing notification is never read as a delivered one.

The transition to `interrupted` and the creation of the interrupted attempts
that report it are written in **one transaction**. A registration in the state
`interrupted` therefore always has the attempt that reports the interruption,
and a registration that lost it is repaired by the next start.

### Bounds

The number of notifiers and the number of outcomes of one execution are
bounded, and the bound is enforced **before** the execution:

| Bound | Value | Reason |
| --- | --- | --- |
| Notifiers in one section | 8 | The upstream schema of the notification configuration is read with the same bound. A section with more notifiers is refused with `notification-configuration-invalid`. |
| Entries in one execution | 100 | The parser of a feed produces at most this many entries. |
| Notification outcomes in one execution | 816 | 100 entries × 8 notifiers of the `entries` section, plus 8 notifiers of the `task` section and 8 notifiers of the `abort` section. |

A plan whose outcomes exceed the bound is refused with
`notification-outcome-limit-exceeded` before the execution starts, and a plan
whose notifiers cannot be read is refused with `notification-plan-failed`. The
bound is the same on the server and on the client, so a receipt that the server
produces is always a receipt that the client accepts.

### Crash and recovery semantics

When the process starts, it recovers the attempts of the processes that are
gone: an attempt that is still `pending` or `in-progress` becomes
`interrupted`. It is never reported as `delivered` and never as definitely
`failed`, and it is **never retried automatically**. The receipt of the
execution is the receipt of the interrupted attempt, and a repeated confirmation
of the same plan returns it unchanged.

The registration of the notifications is recovered the same way. The recovery
of one registration is **one transaction**: the transition of the state of the
registration and the creation of the interrupted attempts that report it either
both become durable or neither of them does. A crash or a persistence failure
between the two operations can therefore never remove the receipt-visible
warning of an interrupted registration.

A registration that is still `pending` when the process starts belonged to an
execution whose completion never happened, so it becomes `interrupted` and the
receipt of that execution carries the outcome `interrupted` with the code
`notification-registration-interrupted`. A registration that is `registered` but
carries fewer attempts than it names is completed: every notifier of the
expected set that has no attempt is reported as `interrupted` with the same
code.

The recovery is **repeatable**. It never relies on the state of the
registration being `pending`: a registration that is already `interrupted` and
that lost its expected interrupted attempt is **repaired** by the next start,
so the interruption stays observable through the receipt however the previous
process died. Every attempt is written with `ON CONFLICT DO NOTHING`, so a
recovery never duplicates an attempt and never replaces an outcome that is
already durable. A recovery that failed is rolled back as a whole and is
repeated by the next process, and it never contacts a notifier, never
resubmits a Transmission operation and never resends a notification.

The expected set of the notifiers may be empty or incomplete, because the
process may have stopped before it was written. A registration that was not
completed and whose expected set is empty is reported with the identity
`notify`, the identity of the plugin, because the notifiers of the execution are
unknown. A registration that is `registered` and whose expected set is empty
asked for no notification at all, so it carries no attempt. The identity of an
interrupted attempt is stable and is never replaced by a later recovery.

Malformed registration metadata (including null elements or missing notifier
identities/mechanisms) is recovered as an interrupted registration with a generic
`notify` outcome. Existing terminal outcomes are preserved. The invalid expected
set is cleared transactionally so repeated recovery remains idempotent.

These crash windows cannot be eliminated without an external idempotency
protocol, and they are documented rather than hidden:

| Window | What is known | What the runtime reports |
| --- | --- | --- |
| The process stops after the intent was persisted and before the notifier was contacted. | The notifier was never contacted. | `interrupted`. |
| The process stops after the remote service accepted the message and before the outcome was persisted. | The remote service may hold the message. | `interrupted`. The message is **not** sent again, because the remote service may already have it. |
| The process stops while the outcome is being persisted. | The outcome may or may not be durable. | `interrupted`, or the durable outcome if the write completed. |
| The outcome write fails without stopping the process. | The outcome is not durable. | `interrupted`. The execution result is unchanged. |

The delivery of a notification is a secondary effect and it is never repeated
by the recovery. A message that was interrupted before its delivery is not sent
again by the same execution, and an execution whose receipt already exists
never delivers a second message.

### Diagnostic codes

| Code | Meaning |
| --- | --- |
| `notification-configuration-invalid` | The `notify` configuration exists but does not follow the upstream schema. |
| `notification-mechanism-unsupported` | The notifier is not one of the delivered mechanisms. |
| `notification-abort-unsupported` | The task requests an abort notification, which a controlled execution never fires. |
| `notification-template-file-unsupported` | The section names a template file of the upstream template store. |
| `notification-no-matching-entries` | The section selected no entry, so no message was sent. |
| `notification-cancelled` | The delivery was cancelled. A cancelled delivery is never reported as delivered. |
| `notification-delivery-failed` | The transport failed in an unexpected way. |
| `notification-message-too-large` / `notification-message-invalid` | The message cannot be delivered as it is. |
| `notification-template-malformed` / `-too-long` / `-unsupported` | The title or the message cannot be rendered. |
| `notification-email-configuration-invalid` / `-options-unsupported` / `-credentials-incomplete` / `-autofrom-unsupported` / `-options-templated` | The email notifier configuration is unusable. |
| `notification-smtp-tls-required` | A credential was configured without a protected session. The server was never contacted. |
| `notification-smtp-connection-failed` / `-timeout` / `-tls-failed` / `-starttls-unsupported` / `-authentication-failed` / `-recipient-rejected` / `-command-failed` | The SMTP conversation failed. |
| `notification-webhook-configuration-invalid` / `-options-unsupported` / `-options-templated` | The webhook notifier configuration is unusable. |
| `notification-webhook-tls-required` | The webhook address is not `https`. The endpoint was never contacted. |
| `notification-webhook-host-unresolved` / `-address-not-allowed` / `-connection-failed` / `-status-error` / `-timeout` | The webhook delivery failed. |
| `notification-registration-interrupted` | The registration of the notifications of the execution was interrupted. The outcome of the notification is unknown and the notifier was never contacted. |
| `notification-outcome-limit-exceeded` | The plan would carry more notification outcomes than the contract allows. The execution was refused before it started. |
| `notification-plan-failed` | The notifiers of the plan could not be read at all. The execution was refused before it started. |

## Security controls

- **No secret is ever logged or exposed.** The SMTP password and user name
  never appear in a receipt, in the execution history, in a diagnostic, in a log
  line or in a delivered message. The webhook secret travels only as a
  `Bearer` authorization header and never appears in the payload, in the URL or
  in a diagnostic.
- **A credential is only ever written to a protected session.** A credential
  without `smtp_tls` and without `smtp_ssl` is refused before the server is
  contacted. The implicit TLS handshake happens before the greeting of the
  server is read, and the explicit `STARTTLS` handshake happens before the
  authentication.
- **The certificate of the server is validated.** The SMTP transport validates
  the certificate of the server against the trust store of the machine and
  never weakens that validation. A certificate that cannot be validated ends
  the delivery.
- **A webhook is only delivered over HTTPS.** A webhook whose address is not
  `https` is refused before the endpoint is contacted.
- **No release address is disclosed.** A notification carries the title of the
  entry, the verified series identity and the identifiers of the task and the
  entry. It never carries the torrent address of an entry.
- **Bounded timeouts.** Every external operation has a bound: the SMTP
  conversation uses a total timeout, and the webhook delivery uses its own
  `timeout_seconds` bound, which starts before the name of the endpoint is
  resolved. A slow peer is reported as a timeout and never as a delivered
  message.
- **Cancellation support.** Every transport honors the cancellation token. A
  cancelled delivery is recorded as `failed` with `notification-cancelled` and
  is never reported as delivered.
- **No process-global mutable state.** A transport is created for one
  configured notifier, is used for one message at a time, keeps no connection
  between deliveries and holds no static mutable state.
- **Bounded recipients.** A notifier accepts at most 32 recipients, a section
  at most 8 notifiers, a `what` list at most 8 containers and a URL at most
  2048 characters.
- **Private addresses are refused.** A webhook cannot be used to reach a
  private, reserved or loopback address.
- **No destination in an identity.** The identity of a notifier names the
  section and the ordinal of the notifier, and never a destination, a
  credential or a token.

## Failure semantics

A notification is a secondary effect. The rules are:

- The outcome of the execution is preserved. A failed, timed-out, unsupported or
  interrupted notification never turns a successful Transmission submission
  into a failed one, and it never hides a failed execution.
- The failure of a notification is recorded **separately**, in the
  `notifications` array of the receipt, next to the unchanged outcome of the
  execution.
- A Transmission submission is never repeated because of a notification.
- There is no automatic retry. A delivery is attempted once per confirmed
  execution; the idempotency of the confirmation (the stored receipt of an
  already executed plan id is returned unchanged) is the deduplication
  mechanism. An interrupted attempt is never retried either.
- A cancelled delivery is never reported as successful.
- A failure of the persistence of an outcome never changes the outcome of the
  execution, and the outcome is never claimed when it could not be written.
- A registration of the notifications that could not be written is reported, not
  hidden. The receipt and the interrupted registration are written instead, and
  no notifier is contacted.
- A plan that exceeds the bound of the outcomes is refused before the execution
  starts; the bound is the same on the server and on the client.

## Reporting

The receipt carries the outcomes in the `notifications` array, and the web
client keeps them:

- The execution contract of the client retains the outcomes of every
  notifier, with their identity, their mechanism, their status, their stable
  code, their optional detail and the entry they belong to.
- The notification status is displayed **separately** from the Transmission
  execution status. A notification never replaces, merges with or changes the
  status of the submission, and a failed notification never hides a submitted
  entry.
- A known diagnostic code has its own operator message. A message never names a
  host, an address, a task, a value or a credential.

## Readiness

A notification never blocks a task. The readiness report therefore reports a
notification problem as a **warning** with the impact `none`:

| Code | Context |
| --- | --- |
| `notification-configuration-invalid` | `notify` |
| `notification-abort-unsupported` | `notify` |
| `notification-template-file-unsupported` | `notify` |
| `notification-mechanism-unsupported` | `notify` |

The readiness of the task stays `ready`, and the simulation is never blocked by
a notification. The former blocker `execution-notifications-unsupported` is
retained as a constant for the callers of the API contract, but it is no longer
emitted.

## Known limitations

- Only the `email` and the `flexget_webhook` mechanisms are delivered. Every
  other notifier of the upstream framework is reported as unsupported.
- The `abort` section is never delivered: a controlled execution has no abort
  event.
- A template file of the upstream template store is not read; only inline
  titles and messages are rendered.
- There is no automatic retry and no delivery queue. A failed delivery is
  visible in the receipt of the execution and is delivered again only by a new
  confirmed execution.
- An interrupted attempt is not retried either. The message is left to the
  operator, because the remote service may already hold it.
- The `html` option of the upstream email notifier is accepted and carried in
  the message, but the rendered message is plain text.
- The upstream notification framework renders every string of a notifier
  configuration against the entry context before the delivery. This runtime
  delivers the notifier options literally, so a placeholder inside a notifier
  option is **not** substituted. Such a notifier is reported as unsupported
  before the remote service is contacted, so a template expression is never
  sent as a literal address, a literal host name or a literal credential.
- The upstream default message of an entry notification names the series
  identifier and the episode name of the entry. This runtime has no such
  identifiers, so the default names the verified series or the title of the
  entry.
