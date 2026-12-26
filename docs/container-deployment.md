# Two-container deployment

To upgrade or to move from Python FlexGet, follow [upgrading](upgrading.md). The decisions that
come first are in [deployment preparation](deployment-preparation.md).

The default is **HTTP on port 5050**, with no certificate requirement and no automatic
HTTPS redirect. Nginx serves the React UI and relative `/api/` requests on the same
origin; the .NET API/worker stays private on port 8080. The two existing service and
container names are preserved. The volume `auth_data` (`FLEXGET_DATA_VOLUME`) holds Identity SQLite,
the execution ledger, the native state database and Data Protection keys. `imported_sources`
(`FLEXGET_SOURCES_VOLUME`) holds uploaded configuration and database copies. Both are external:
Compose never creates them. The copied Python SQLite and sanitized YAML are mounted read-only.

Nothing here authorizes an acquisition. That needs server enablement, a usable history and an
explicit confirmation or standing grant, see [acquisition and authority](acquisition-authority.md).

## Direct HTTP (default)

Use HTTP only on localhost or a trusted network. HTTP does not encrypt passwords,
session cookies or CSRF tokens in transit. Do not forward port 5050 from the Internet.
Use direct TLS or a TLS-terminating proxy for access across untrusted networks.

Copy `.env.example` to an ignored `.env` and configure:

```dotenv
FLEXGET_LEGACY_DIR=/absolute/path/to/offline-copy
FLEXGET_DATA_VOLUME=flexget_data
FLEXGET_SOURCES_VOLUME=flexget_sources
FLEXGET_IDENTITY_DIR=./installation
FLEXGET_BOOTSTRAP_ADMIN_USERNAME=admin
FLEXGET_BOOTSTRAP_ADMIN_PASSWORD='replace-with-a-strong-unique-password'
FLEXGET_HTTP_PORT=5050
FLEXGET_BIND_ADDRESS=127.0.0.1
FLEXGET_TLS_ENABLED=false
```

Place a copied `db-config.sqlite` and sanitized `config.yml` in the offline directory.
Use `FLEXGET_BIND_ADDRESS=0.0.0.0` (the default) for trusted LAN access and restrict the
port with the host firewall. Host paths on Windows can use forward slashes, for example
`D:/FlexGet/offline-copy`. A host `FLEXGET_LEGACY_DB` variable is not a container mount.

The API starts only on databases that match the installation's identity file. Create both
volumes and the identity directory, and provision a new installation once:

```sh
docker volume create flexget_data
docker volume create flexget_sources
mkdir installation
docker compose build
docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --provision-installation
docker compose up -d
```

An installation that existed before this requirement keeps its volumes and is adopted instead.
[Installation storage](installation-storage.md) has both procedures, the restore procedure and
the meaning of every refusal. Never include `compose.admin.yaml` in `up`.

Open `http://localhost:5050` (or the Docker host's trusted LAN address). The build helper
adds the same Git/tag/build stamp to both images; plain `docker compose up -d --build`
also works with fallback version metadata. See [versioning](versioning.md).

The bootstrap password is required only for the first account, with at least 12
characters, uppercase/lowercase letters, digit and special character. Remove it from
`.env` after successful initialization. Single-quote literal `$` characters in `.env`.
Never place credentials in URLs, examples, source control or shared command output.
`docker compose config --quiet` validates without dumping resolved credentials.

## Direct HTTPS (explicit opt-in)

Set these values in `.env` and include the TLS override file:

```dotenv
FLEXGET_TLS_ENABLED=true
FLEXGET_TLS_CERT_PATH=/absolute/path/to/fullchain.pem
FLEXGET_TLS_KEY_PATH=/absolute/path/to/private-key.pem
FLEXGET_HTTPS_PORT=8443
FLEXGET_HTTP_PORT=5050
FLEXGET_BIND_ADDRESS=0.0.0.0
# Optional, after the hostname is permanently served over valid HTTPS:
FLEXGET_HSTS_ENABLED=true
```

```sh
docker compose build
docker compose -f compose.yaml -f compose.tls.yaml config --quiet
docker compose -f compose.yaml -f compose.tls.yaml up -d
```

Open `https://flexget.example.invalid:8443`, using a hostname covered by your certificate.
The HTTP port now redirects to that HTTPS port and preserves the request URI. Use the
same two `-f` arguments for later `up`, `restart`, `logs` and `down` commands. The base
file intentionally publishes no HTTPS port and mounts no certificates.

Certificate and key variables are **host file paths** in Compose. They are bound
read-only to `/etc/nginx/certs/tls.crt` and `/etc/nginx/certs/tls.key`; Nginx receives
those internal paths. In a manually launched web image the same variable names refer
to absolute container paths (ASCII letters/digits, `_`, `-`, `.`, `/`). Host paths with
spaces are supported by Compose. For existing installations, `FLEXGET_TLS_DIR` remains
a fallback for `tls.crt`/`tls.key` if the two explicit host paths are absent.

TLS startup fails with a clear, fixed diagnostic if files are missing/unreadable, PEM
is malformed, the certificate is expired/not yet valid, the private key is encrypted
or invalid, or the key does not match. `nginx -t` validates the final configuration.
Private material and full OpenSSL diagnostics are never printed. These startup checks
do not certify public CA trust or DNS hostname coverage: use a correctly issued full
chain and validate it with the importer below. TLS is never silently downgraded to HTTP
when enabled. Missing host bind files can also fail earlier in Docker with a missing
source-path error; Compose does not create directories in place of certificate files.

HSTS is off by default. When explicitly enabled, it is emitted only on direct HTTPS
or a request carrying HTTPS from a trusted proxy. It uses `max-age=31536000` without
preload or includeSubDomains. Enable it only for a permanent HTTPS hostname; browsers
can retain it after you later disable TLS. Plain HTTP never emits HSTS.

### Certificate renewal

Replace the certificate and key files, then recreate only the web container:

```sh
docker compose -f compose.yaml -f compose.tls.yaml up -d --force-recreate flexget-web
```

## HTTPS termination at Synology DSM (recommended for the NAS)

Keep the FlexGet containers in HTTP mode, with no certificate mounted in the web
container. DSM owns the public certificate and forwards to the HTTP port. For DSM 7,
open **Control Panel > Login Portal > Advanced > Reverse Proxy**. For DSM 6.2, use
**Control Panel > Application Portal > Reverse Proxy**. These paths and the
source/destination model are described by [Synology's reverse proxy guide](https://kb.synology.com/en-af/DSM/tutorial/Quick_Start_Synology_SSO).

Create a hostname rule:

| Setting | Example |
| --- | --- |
| Source protocol / hostname / port | HTTPS / `flexget.example.invalid` / `443` or `8443` |
| Destination protocol / host / port | HTTP / Docker host LAN IP / `5050` |
| When containers move to the NAS | Prefer destination `127.0.0.1:5050`, with the published port bound to localhost if DSM can reach it |
| Request header `X-Forwarded-Proto` | Set/overwrite with `https` |
| Request header `X-Forwarded-Host` | Set/overwrite with `flexget.example.invalid` (append `:8443` for that public port) |
| WebSocket support | DSM Custom Header > Create > WebSocket, if later needed |

Assign the valid certificate to this reverse-proxy hostname in DSM's certificate
settings. DNS must resolve to the NAS; forward only the chosen public HTTPS port to
DSM. Do not forward the backend HTTP or private API port. A full hostname at `/` is
supported; subpath hosting is not introduced by this change. Keep the forwarded
protocol a single lowercase value and host a single hostname/optional port, not a
client-supplied list. The proxy must overwrite these headers, not append them.

Configure the web container to trust the actual DSM socket peer:

```dotenv
FLEXGET_TLS_ENABLED=false
FLEXGET_HTTP_PORT=5050
FLEXGET_TRUSTED_PROXIES=192.0.2.10
# Enable here OR at DSM only after HTTPS is permanent:
FLEXGET_HSTS_ENABLED=true
```

`192.0.2.10` stands for the LAN address of your NAS. Docker NAT can instead present a bridge/gateway IP,
especially on Docker Desktop or when DSM and containers share the NAS. Inspect the
first field of the web access log after a known DSM request to determine the actual
peer. Trust only that explicit IP (or the narrowest necessary CIDR). If multiple
clients are collapsed behind the same gateway, restrict backend-port access with the
host firewall to DSM or localhost **before** trusting the gateway. Otherwise Nginx
cannot distinguish DSM from an untrusted client behind the same NAT. Do not trust an
entire LAN or `0.0.0.0/0`/`::/0`. The backend HTTP port should be reachable only by DSM
in a proxy-only deployment. Recreate `flexget-web` after changing trust settings.

There is no application HTTP-to-HTTPS redirect in proxy mode, which avoids proxy
redirect loops. Configure public HTTP redirects at DSM if desired. Verify browser
login and the authentication cookie's Secure flag through the public HTTPS hostname.
A secure auth cookie is named `__Host-FlexGet.Auth`; an HTTP session cookie is named
`FlexGet.Auth`. A missing trust entry shows up as an HTTP cookie and must be corrected.

### Other Nginx proxies

Use a dedicated hostname and valid certificate on the outer proxy, restrict backend
network access, and configure its socket IP in `FLEXGET_TRUSTED_PROXIES`:

```nginx
location / {
    proxy_pass http://DOCKER_HOST:5050;
    proxy_set_header Host $http_host;
    proxy_set_header X-Forwarded-Host $http_host;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

Terminate HTTPS at that proxy and forward the full origin. The frontend uses relative
API URLs throughout; no frontend URL rebuild is required for any of these modes.

## Trust, authentication, logs and health checks

Web Nginx uses the connection peer (`$remote_addr`) for its explicit trusted-proxy
list, not a client-supplied X-Forwarded-For value. This follows the
[Nginx geo module's address semantics](https://nginx.org/en/docs/http/ngx_http_geo_module.html).
Untrusted or malformed forwarding headers are ignored. Nginx constructs one canonical
protocol/host/peer header set for the API; it does not pass a client forwarding chain.
The API processes one hop only from `FLEXGET_TRUSTED_PROXY_NETWORK`, explicitly set by
Compose to the private backend subnet. No loopback proxy is implicitly trusted, and
without a configured network the API disables forwarded-header processing entirely.
This follows [ASP.NET Core's trusted proxy guidance](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-10.0).
Keep the API unpublished, attach only trusted containers to that network, and do not
use the broad `ASPNETCORE_FORWARDEDHEADERS_ENABLED` deployment shortcut.

Authentication and CSRF remain mandatory. Cookies are HttpOnly, SameSite=Strict,
host-only and Secure when the effective request is HTTPS. HTTP and HTTPS authentication
cookies have separate names, preserving existing HTTPS sessions and preventing an HTTP
cookie from overwriting the secure host-prefixed cookie. Changing access scheme may
require signing in again. CSRF cookies also have separate names: `FlexGet.Csrf` for HTTP and
`__Host-FlexGet.Csrf` for HTTPS. An HTTP cookie/token does not replace the HTTPS token. Authorization, lockout and CSRF
validation on login/logout and other API mutations are preserved.

`/healthz` shows that the API is running and requires no login. The API does not run on storage
that failed its identity check, so a healthy API has passed it; authenticated `/api/health`
keeps its contract. Both containers have readiness checks; web readiness also probes
the API. The web service waits for initial API health and continues resolving Docker
DNS across API recreation. Readiness is available on HTTP even when the UI redirects
in direct TLS mode, so health checks do not need certificate exceptions or credentials.

Serilog writes structured API request events without bodies, query strings, cookie or
CSRF values. Web access logs contain only peer, method, normalized path and status.
Nginx error logging is limited to critical errors because upstream error-level messages
can include raw query strings. Startup diagnostics are fixed messages. Never put
credentials or tokens in URLs; protect access to logs and `.env`.

Auth directories use mode 700 and API umask 077; existing volumes retain permissions.
Back up the complete native data and source-upload volumes while all application
writers are stopped and the old process has exited. This includes Identity, execution,
state and private-tracker databases, Data Protection keys, active imported-source metadata
and uploaded copies. Back up `installation.json` with them: it is part of the same restore set
([installation storage](installation-storage.md#back-up-and-restore)). Preserve configuration,
credentials and secret files separately.
Managed source storage also requires its installation association (`.flexget-sources`),
durable `active` pointer and the generation contents as one set. Existing managed volumes
need explicit association upgrade, even if an external identity file already exists.
Never discard source generations after a missing-pointer refusal; follow
[offline source recovery](installation-storage.md#recover-a-missing-or-damaged-active-pointer-offline).
Keys are not encrypted at rest by this configuration. Existing Identity `EnsureCreated`
behavior and the root container user are unchanged; native schedule migrations are
transactional on startup. Never mount active legacy SQLite or live unsanitized YAML.
Controlled execution and scheduling require server enablement, fresh readiness and
explicit authorization; legacy SQLite stays read-only.

## Stopping the API

The API does **not** guarantee bounded graceful shutdown if an admitted execution
ignores cancellation. The .NET host stop deadline does not bound subsequent ledger
disposal: the ownership lock remains held until admitted work drains or the process
exits. See the [scheduling shutdown limitation](scheduling.md#shutdown-deadline-boundary-and-unresolved-operational-limitation).

`Dockerfile.api` uses `exec dotnet FlexGet.Api.dll "$@"`, making the API the container's
PID 1 so it receives the stop signal. Docker normally sends `SIGTERM`, waits for the
configured grace period, then uses `SIGKILL` if the process has not exited. That
process-level fallback bounds termination; the application does not release its
ledger lock early. Choose a finite grace period that allows the host stop budget
and execution drain time; Compose supports `stop_grace_period`, and `docker stop`
supports `--timeout`. See [Docker's stop documentation](https://docs.docker.com/reference/cli/docker/container/stop/).

Wait for the old process to exit before starting its replacement. On the next
start, ledger recovery preserves uncertain submissions and interrupted notifications
for reconciliation; it does not automatically replay executions or notifications.
Non-container deployments need an equivalent supervisor-enforced stop deadline.

## Request logging preference

Routine successful GET/HEAD/OPTIONS requests are not logged by Nginx or the API.
This includes UI pages/assets, health checks, UI API reads and ordinary redirects.
Errors and write/audit actions such as login and source-copy uploads remain logged;
application warnings/exceptions and worker lifecycle events are preserved. Query
strings, credentials and raw uploaded content remain excluded. Rebuild/recreate both
images to apply the policy; it does not purge previously collected logs.

## Operational logs

The API writes daily rolling log files to `/app/data/logs` on the data volume: a readable file
always, a structured JSON file with `FLEXGET_LOG_JSON_FILE=true`. Each is capped at 50 MB per day and
kept 14 days; if the folder cannot be written the API continues and counts what it could not write.
Credentials are removed before any line is written. Nothing needs an observability container; OTLP
export stays off unless configured. See [operational logging](operational-logging.md).

`compose.yaml` passes only `FLEXGET_LOG_CONSOLE_FORMAT` and `FLEXGET_LOG_JSON_FILE` from `.env`. To change
`FLEXGET_LOG_TEXT_FILE`, `FLEXGET_LOG_MAX_FILE_MB`, `FLEXGET_LOG_RETAINED_DAYS` or
`FLEXGET_SCHEDULER_POLL_SECONDS`, add them to the environment of `flexget-api` in your own override file.
Setting them in `.env` alone has no effect.

`operations.sqlite` and `shadow.sqlite` in the data volume come from 0.11.0 and are no longer opened.
Archive them if you want to keep them.

**Filesystem dependencies.** At start the API checks, in the background and bounded, that each
folder a task reads with `exists_series` is mapped by `FLEXGET_SERIES_MOUNTS` to a mount that is
present and readable inside the container. A correct mapping is not enough: the folder must also
be attached to the `flexget-api` container. With SMB media this means starting with both Compose
files, `docker compose -f compose.yaml -f compose.media-smb.yaml up -d`. A missing mount shows in
`GET /api/management/filesystem-dependencies` (recovery operators) as `directory-missing` and in the log
as `Filesystem.DependencyUnavailable`; the API still starts, mounts nothing, and the task's
candidates stay withheld until the folder is there. Share credentials are removed from what is
shown and logged.

## Optional TMDb credentials

In the ignored `.env`, set either `FLEXGET_TMDB_READ_TOKEN` (TMDb API Read Access
Token) or `FLEXGET_TMDB_API_KEY` (legacy v3 API key). Leave the other blank.
If both are nonblank, the read token takes precedence. Invalid credentials return
optional-metadata fallbacks; a failed Bearer request does not retry using the key.
With neither configured, movie feed IDs still work and artwork uses placeholders.

Both variables are passed only to `flexget-api`, never the web container. The
shared TMDb transport sends the read token as an Authorization header or the API
key as the encoded `api_key` query parameter to the fixed HTTPS TMDb API origin.
Poster URLs contain no credential. Do not share rendered `docker compose config`
output or outbound request traces, since API-key requests necessarily contain the
key in their backend query string. Use `docker compose config --quiet` to validate
without printing resolved environment values.

To reuse a key from your local Python FlexGet installation, activate its existing
Python environment (or run inside its existing container), then locate the package:

```sh
python -c "import flexget; print(next(iter(flexget.__path__)))"
```

This prints only the package directory. Open its `components/themoviedb/api_tmdb.py`
file in a local editor; installation versions may place the TMDb client in another
file under that component. Find the API-key assignment (`api_key`/`API_KEY`) and
manually copy its value into `FLEXGET_TMDB_API_KEY` in your private FlexGet.NET `.env`.
Do not paste the key into source, examples, screenshots, shell commands or test
fixtures. No extraction runs automatically and no Python key is embedded in .NET.
A key issued to your own TMDb account is also supported.

After updating `.env`, recreate just the API service:

```sh
docker compose up -d --no-deps --force-recreate flexget-api
```

Artwork failures/absence are cached for up to five minutes; restarting the API
clears that in-memory cache. No running container is modified by configuration
validation. See [movie metadata](movie-metadata.md) for matching and request limits.

For verified, artwork-only TV aliases on ambiguous series names, configure the optional API-only `FLEXGET_SERIES_METADATA_ALIASES` JSON value as described in [series metadata artwork](series-metadata-artwork.md). Restart/recreate the API after environment changes; no database migration is required.

## Persistent TV and movie metadata

[M9.3 metadata management](persistent-tmdb-metadata.md) stores associations in the existing `/app/data/state.sqlite` file in `auth_data`. No new volume or database is needed. Optionally set a unique `FLEXGET_METADATA_SOURCE_SCOPE` for a library that receives updated database imports, before selecting matches. This API-only namespace keeps series associations stable across those updates; choose a new value when changing to an unrelated library. Back up native state before upgrading.
