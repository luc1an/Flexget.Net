# Aspire development AppHost

Aspire is an optional development launcher. Production continues to use the existing
Dockerfiles and Compose configuration. Stage 2 provides API/Vite orchestration,
Dashboard resources, health and console logs. Stage 3 adds optional sanitized request
traces, HTTP/runtime/process metrics and structured Serilog OTLP logs. Production
telemetry export remains disabled by default; Stage 4 scheduler/execution spans and
custom metrics are not included.

Requires the .NET 10 SDK selected by `global.json`, Node/npm and network access for
the initial package restore and `npm ci`. The AppHost pins Aspire SDK, hosting and
JavaScript integration to 13.6.5. Its `DnxPinned` launch uses the matching CLI bundle,
rather than the older globally installed Aspire CLI. No Aspire 9.x NodeJS integration
is used. The SQLite fixture uses the same SQLitePCLRaw bundle as native persistence.

From the repository root:

```powershell
dotnet run --project tools/FlexGet.AppHost/FlexGet.AppHost.csproj
```

Open the local Dashboard URL printed by the launcher, then the `web` resource URL.
The default API/Vite ports are 5080/5183; Dashboard uses 15888, with local OTLP and
resource-service listeners on 15889/15890 and an HTTP/protobuf OTLP receiver on 15891.
Treat the Dashboard login URL as a secret.
The Dashboard can show a short-lived `web-installer` resource while npm restores.

The AppHost starts one native API without its existing browser/HTTPS launch profile.
It explicitly selects Development in both hosting environment variables. The API
requires an effective Development environment before honoring the isolation marker;
Production, Staging, custom environments, missing environment declarations and
conflicting non-Development declarations fail before storage or credentials are
accessed. Hosting precedence is inspected without loading application files. The
marker cannot silently change the environment, and API command-line overrides are
rejected in isolated mode. Without the marker, normal production startup and its
configuration loading remain unchanged.
It explicitly binds `ASPNETCORE_URLS` to the API HTTP endpoint. Vite still runs
`npm run dev`, proxies relative `/api` requests through `FLEXGET_API_URL`, and uses
strict port binding. No CORS or cross-origin authentication is added. API readiness uses
`/healthz`; `/api/health` and `/api/version` remain authenticated. Vite health checks `/`.

Aspire uses `FlexGet.Aspire.<instance>.Auth` and `FlexGet.Aspire.<instance>.Csrf`
cookies; HTTPS adds the existing `__Host-` prefix. Compose keeps its existing cookie
names. Separate instances can sign in within the same browser profile without
overwriting sessions or CSRF cookies. Sign in as `aspire-admin` using the generated password
in `.artifacts/aspire-dev/default/bootstrap-password.txt`. The password is never printed
by the AppHost. These are development credentials only; protect the directory and do
not copy its files into release reports or production.

To run another instance, choose its name and unused API/Vite ports before launching:

```powershell
$env:FLEXGET_ASPIRE_INSTANCE = 'work-two'
$env:FLEXGET_ASPIRE_API_PORT = '55080'
$env:FLEXGET_ASPIRE_WEB_PORT = '55183'
dotnet run --project tools/FlexGet.AppHost/FlexGet.AppHost.csproj
```

Concurrent AppHosts also require distinct Dashboard/listener settings: use a separate
launch profile with explicit `ASPNETCORE_URLS`,
`ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL`, `ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL` and
`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL`, with `ASPIRE_ALLOW_UNSECURED_TRANSPORT=true`.
The CLI run hook may apply a launch profile
even when the outer `dotnet run` uses `--no-launch-profile`; verify the reported
Dashboard/listener settings. Port conflicts fail rather than silently moving Vite.

Each instance uses absolute paths beneath `.artifacts/aspire-dev/<instance>/`:

| Directory | State |
| --- | --- |
| `data` | `auth.sqlite`, `executions.sqlite`, `state.sqlite`, `private-trackers.sqlite` and ledger lock |
| `keys` | Data Protection keys; preserve with Identity and encrypted tracker data |
| `installation` | `installation.json`, the identity of the databases in `data` |
| `sources` | Synthetic `config.yml` and empty supported legacy SQLite fixture |
| Instance root | Storage ownership marker and bootstrap password |

A new instance without any data is provisioned by a short-lived `api-provision` resource, which
runs `--provision-installation` before the API starts. Nothing else is provisioned: an instance
that has data but no identity file, such as one created before this requirement, is refused with
`identity-missing`. Choose a new instance name, or delete the instance directory if its
development data is not needed. See [installation storage](installation-storage.md).

Restarting the same instance preserves databases, keys and password. Instance storage
is owner-only: Windows uses an explicit protected owner ACL, and Linux uses private
directory/file permissions. Reused directories and files with foreign access grants
are rejected, rather than silently changing existing permissions. If an older instance
fails this check, preserve it and choose a fresh instance or explicitly repair its
permissions yourself. Other platforms fail closed until equivalent file-identity and
permission checks are implemented. Native uploads
remain unavailable: `FLEXGET_SOURCE_UPLOAD_DIR` is empty and the native process is not
represented as a container. No Compose volumes, imported sources or existing credentials
are reused. The synthetic task has no feeds or notification destinations. Changed YAML,
unowned instance directories, symbolic links, junctions, hard-linked files and Vite
dotenv files are rejected. All existing files under the instance are checked, including
SQLite journals/WAL/SHM files, ledger locks and Data Protection keys. Unknown file
identity fails closed. Concurrent initialization is rejected by an instance mutex.
Initialization has four states: empty/unclaimed, claimed/incomplete, published/owned,
and unrecognized. Before creating any temporary marker file, an empty directory is
claimed with an atomically created, zero-length `.development-initializing-v1` file.
That versioned ownership claim has no partially written payload. On restart, a claimed
but unpublished directory may contain only the journal and recognized temporary
ownership-marker files with valid names and marker-prefix contents. The complete
set must pass owner/ACL/link/identity validation before any such temporary file is
removed and marker publication is retried. Unknown artifacts or malformed journals
are rejected without cleanup. After `.development-instance` is published, the journal
is removed and normal idempotent initialization resumes. Existing valid instances
remain compatible. Orphan temporary files from older versions without a journal are
still unowned and are never adopted automatically.
Text fixture, ownership-marker and password writes use private temporary files and
an atomic move to their final names; SQLite fixture initialization is idempotent.
Interrupted initialization can resume if its ownership marker and completed
files are valid; invalid/truncated passwords and changed configuration fail closed.

Inherited `FLEXGET_*`, SMTP, webhook and tracker environment settings are cleared in
the child resources before required development settings are applied. Execution is
always disabled with `FLEXGET_TRANSMISSION_ENABLED=false`. Inherited Kestrel/Serilog
overrides in colon or double-underscore form, content/web-root redirects, connection
strings, logging configuration, hosting startup assemblies, runtime hooks/profilers,
alternate port/forwarded-header settings and Node startup options are rejected with
the setting name, never its value. The child API independently validates storage and
rebuilds its effective configuration using only the validated instance, port and
private fixture/password files. The isolated path uses `WebApplication.CreateEmptyBuilder`:
JSON files, user secrets, inherited application environment settings and reload
providers are never installed, so even malformed `appsettings.json` and
`appsettings.Development.json` cannot abort isolated startup. Only validated in-memory
settings are added, alongside explicit Kestrel, routing and development DI validation.
The framework's in-memory hosting settings and host lifecycle remain present. The
normal builder's application defaults are not loaded and then discarded. See the
[.NET builder initialization sequence](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/DefaultBuilder/src/WebApplicationBuilder.cs).
The listener is explicitly local HTTP;
development Serilog configuration permits only console output. The bootstrap password
is read inside the child and is not passed through Aspire's resource environment.
Do not place live configuration in the development files or grant standing consent.
The scheduler still starts under its existing rules; this AppHost changes no admission,
authorization, migration, reservation, notification or recovery behavior.

Stop the AppHost before rebuilding/running the solution tests on Windows, where its
native executable may otherwise be locked. Run `dotnet test FlexGet.NET.slnx` and
`npm.cmd test` from `web` (or `npm test` where PowerShell policy permits).
Shutdown remains cooperative: unresponsive admitted work may retain the ledger lock
until process termination. Never remove that lock to force another writer to start.

Storage checks protect against pre-existing aliases and access by other ordinary
accounts. The checkout, launching account and its running processes remain trusted:
this is not a sandbox against same-account file replacement, administrators, or code
already injected into the launcher before managed startup. Localhost cookies still
travel to other services on the same hostname; distinct names prevent collisions,
not access by an untrusted local server. HTTP development cookies retain the existing
SameAsRequest policy, HttpOnly and SameSite=Strict; CSRF validation remains required.

Focused regression checks:

```powershell
dotnet test tests/FlexGet.Api.IntegrationTests/FlexGet.Api.IntegrationTests.csproj --filter "FullyQualifiedName~AppHostEnvironmentTests|FullyQualifiedName~AspireProcessTests|FullyQualifiedName~AspireCookieTests|FullyQualifiedName~AspireInitializationTests"
```

The process tests cover effective listener/configuration, failed startup, occupied API
ports, real login/CSRF cookies, shared-browser instance separation, persisted sessions,
and empty execution/grant/notification stores. Filesystem tests cover Windows ACLs,
inaccessible storage, links, restart and interrupted/concurrent initialization.
Process tests also verify Production startup without the marker, rejection of
non-Development and conflicting environments before any state is created, malformed
application files in isolation, and actual IPv4/IPv6 loopback listener addresses.
Initialization subprocesses are forcibly terminated before the ownership claim,
before/after temporary file creation, and before/after marker publication. Concurrent
fresh-process contention and recovery after owner termination use the actual mutex.
New Windows directory owner, protected DACL and inherited file permissions are asserted.

This check uses the normal pinned CLI and Dashboard launch profile; its Dashboard
ports must be free, while API/Vite ports are selected dynamically. Aspire infrastructure itself uses
its normal user-profile key/certificate stores; the API's keys remain per-instance.

Stage 3 telemetry uses explicit package versions: OpenTelemetry.Extensions.Hosting,
OpenTelemetry.Exporter.OpenTelemetryProtocol and OpenTelemetry.Instrumentation.AspNetCore
1.20.1, plus Serilog.Sinks.OpenTelemetry 4.2.0. These stable packages target frameworks
compatible with .NET 10. HTTP and runtime/process measurements use .NET 10's built-in
`Microsoft.AspNetCore.Hosting` and `System.Runtime` meters; no process/runtime polling
package, HttpClient instrumentation, ServiceDefaults, service discovery or resilience
policies are added. `System.Net.Http.EnableActivityPropagation=false` is preserved.

Open the Dashboard's **Traces**, **Metrics** and **Structured logs** pages and select
`api`. Sign in through Vite or request an authenticated API route to generate traffic.
Health probes are excluded from request traces. HTTP duration metrics include health
traffic and use seconds. Runtime measurements include process CPU time/working set,
GC, thread pool, assembly count, exceptions and JIT measurements supported by .NET.
Select a structured log's TraceId to find its request trace; logs generated outside
requests have no artificial parent. The pinned CLI also supports `aspire otel logs api`
and `aspire otel spans api`; `aspire export api` includes a Dashboard telemetry snapshot.
Interactive Dashboard presentation and backend telemetry receipt are separate checks.

The existing Serilog pipeline is retained. Its global routine-read-request filter
still runs before console, ManagementLogs and OTLP branches. Consequently successful
routine GET/HEAD/OPTIONS request logs remain filtered, even though their request spans
may be exported. Console logs retain their existing formatting and structured properties.
ManagementLogs retains its separate bounded safe-message projection. Neither console
nor ManagementLogs is assumed to sanitize another branch's output. The new OTLP branch
creates a fresh event with a fixed message and an allowlist of operation category,
route template, bounded method/status/duration, scheduler poll interval from existing
logs, and a coarse error category. Original message templates, rendered messages,
exceptions, arbitrary properties, task/user/schedule/execution identifiers and raw
request paths never enter its queue. This deliberately sacrifices free-form log text
to avoid exporting configuration, credentials or notification contents. TraceId and
SpanId are captured before asynchronous export. There is no Microsoft.Extensions.Logging
OpenTelemetry log provider and no second copy of log events exported through one.

Serilog's standard OTLP sink has built-in batching, but its retry/drain lifecycle does
not provide the shutdown policy required here. Stage 3 instead uses that sink's
synchronous audit exporter only inside a dedicated single-consumer bounded channel.
Emit uses TryWrite and never waits for network I/O; overflow and failed sends are
dropped. There is no retry spool or persistent telemetry storage. Disposing the sink
cancels transport and drops its remaining queue, waiting at most one second for the
worker. Trace batching is also bounded; HTTP exporter operations have explicit
timeouts, response limits and stop cancellation. Collector failure never removes
console or ManagementLogs sinks. Diagnostic delivery is best effort, not a durable
execution record. Exporter loss counters are internal diagnostics tested in Stage 3,
not new scheduler/execution metrics.

The service name is fixed to `api`, version comes from compiled build metadata, and
deployment environment is bounded to development/production/staging/other. No default
host, process-name or environment resource detectors survive registration. Only
Aspire's validated resource UID may add `service.instance.id`. HTTP metric dimensions
are method, registered route template and bounded status; runtime dimensions are
removed. Metric views bound cardinality, and the exporter rejects unexpected names
or dimensions. The trace export boundary rebuilds the span name and attributes from
trusted request metadata and strips raw URLs, queries, headers, baggage, vendor
tracestate, exception details and status descriptions. W3C trace/parent/span IDs are
preserved. Spans with unexpected custom events or links are omitted rather than
exporting immutable potentially sensitive contents. Health spans are omitted.

The AppHost writes an owner-restricted `.dashboard-telemetry.json` approval inside
the existing instance directory. It approves only its configured loopback HTTP OTLP
listener. The API compares the actual injected endpoint with that approval and accepts
only the Dashboard API-key header. Inherited OTEL settings are cleared by the launcher;
inherited service/resource names cannot replace the approved resource metadata.
Aspire's broad retry, unredacted-query and AI-content defaults are neutralized. Unknown
nonempty SDK environment switches (including persistent retry/certificate paths and
per-signal endpoint overrides) disable telemetry. They cannot introduce storage or
connections outside the explicit configuration. HTTP redirects and proxy inheritance
are disabled for exporter traffic. These rules apply only to telemetry transport.

To disable export when launching Aspire, set `FLEXGET_ASPIRE_TELEMETRY_ENABLED=false`
before startup. The API remains usable with the Dashboard disconnected or without
approval. A standalone isolated Stage 2 API without the private approval remains
telemetry-disabled. Invalid telemetry configuration disables telemetry, not the API.

Outside Aspire the normal production configuration path is unchanged. OpenTelemetry
can be used with another collector through explicit application configuration, but
generic `OTEL_*` variables alone never enable export. No Docker or Compose settings
have been added. The narrowly scoped settings are:

| `FlexGet:Telemetry` key | Behavior |
| --- | --- |
| `Enabled` | Boolean true required; absent/invalid is disabled |
| `Endpoint`, `ApprovedEndpoint` | Same canonical absolute root URL required; HTTP only on loopback, otherwise HTTPS |
| `Traces`, `Metrics`, `Logs` | Independently `true`/`false`; default true when approved |
| `Sampling` | Parent-based root probability, 0–1; default 1 |
| `TimeoutMs` | 100–2000; default 500 |
| `IntervalMs` | 200–30000; default 2000 |
| `QueueCapacity` | 16–1024; default 256 for log and trace queues |
| `DashboardApiKey` | Optional restricted header value; never a resource attribute/log property |

In isolated mode these values come from the approval mechanism, not arbitrary YAML,
dotenv files or inherited application configuration. Do not copy the Dashboard key or
bootstrap credentials into production configuration or diagnostic reports.

Run observability tests with `dotnet test tests/FlexGet.Api.IntegrationTests/FlexGet.Api.IntegrationTests.csproj --filter FullyQualifiedName~Observability`.
They inspect real HTTP/protobuf OTLP bodies for traces, measurements, resource metadata,
correlation and synthetic secret exclusion; cover disabled/invalid configuration,
collector loss, slow response bodies, queue saturation and bounded ownership release;
and start real isolated API processes to test endpoint approval and unsafe SDK defaults.

The pinned Dashboard telemetry API and ZIP export expose logs and spans, but do not
include metric measurements. The smoke script separately checks the authenticated
Metrics page response for instrument names; a false result is inconclusive because
the page can return only its Blazor shell. It does not prove metric receipt or chart
rendering. Verify HTTP and runtime charts in the live browser separately. Stage 3's
local collector tests verify actual exported metric measurements, independently of
Dashboard UI presentation.
