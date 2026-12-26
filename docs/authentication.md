# Mandatory authentication

FlexGet.NET uses ASP.NET Core Identity with its own SQLite file (`src/FlexGet.Api/data/auth.sqlite` by default). The legacy FlexGet database is never used for credentials.

## First run

Set environment variable `FLEXGET_BOOTSTRAP_ADMIN_PASSWORD` to a unique, strong password (12+ characters including uppercase, lowercase, digit and symbol). Optionally set `FLEXGET_BOOTSTRAP_ADMIN_USERNAME` (defaults to `admin`). Provision the storage of a new installation first ([installation storage](installation-storage.md)), then run the API **once** to create the administrator. Remove the bootstrap password environment variable after first startup. There is no anonymous or default-password fallback. On subsequent starts the existing account is retained.

**Do not expose the bootstrap password in source control, shell history, or deployment manifests.** Protect the auth SQLite file and back it up.

## Routes
- `GET /api/auth/csrf` — obtains an antiforgery token; required before login and every mutating API request.
- `POST /api/auth/login` — `{username,password}`, sets HTTP-only session cookie.
- `POST /api/auth/logout` — invalidates browser session.
- `GET /api/auth/me` — the current user's own `id` and `username`, or 401.
- `/api/health`, `/api/tasks`, `/api/series` — authentication required.

## Series import operators

Signing in does not permit series import management. List the account ids in
`FLEXGET_SERIES_IMPORT_OPERATOR_IDS`.

## Recovery operators

Conflict review, recovery decisions, baselines, reconciliation and external evidence need
`FLEXGET_RECOVERY_OPERATOR_IDS`, read like the import list and separate from it.

## Installation operators

Activation and rollback of native execution, the pairing report and adopting a pairing concern
the whole installation and need `FLEXGET_INSTALLATION_OPERATOR_IDS`, separate from the other
lists. Nobody is listed by default. Activation imports the library of the account that requests
it, and only that account can execute afterwards.

| Permission | Allows |
| --- | --- |
| import operator | importing the library into native history |
| recovery operator | conflicts, recovery decisions, baselines, reconciliation, external evidence, filesystem dependencies |
| installation operator | activation and rollback, the pairing report and adopting two unpaired databases |

Every mutation needs the antiforgery token, the owner is the signed in account, and no route
shows another owner's records.

`FLEXGET_AUTHORITY_OPERATOR_IDS` and `FLEXGET_NATIVE_SHADOW_ENABLED` of release 0.11.0 no longer
exist. Remove them from `.env`; they have no effect.

## Deployment constraints

Expose React and the API on the **same origin** (reverse proxy `/api` to the .NET backend). Cookies are Secure when the request arrives over HTTPS. Over plain HTTP they are not, so use HTTP only on localhost or a trusted network; see [the deployment guide](container-deployment.md#trust-authentication-logs-and-health-checks). Do not enable permissive CORS.

ASP.NET Core Data Protection keys must persist across restarts (and be protected), otherwise session cookies become invalid. `EnsureCreated` is only a bootstrap schema strategy; add explicit EF Core migrations before schema changes. Password change, password recovery and account management are not implemented. Signing in alone never permits an acquisition, see [acquisition and authority](acquisition-authority.md).

Forwarded headers run before authentication and antiforgery. `FLEXGET_TRUSTED_PROXY_NETWORK` adds an explicit trusted CIDR; unknown proxy addresses cannot override the scheme. Compose sets this to its dedicated backend subnet. Do not expose the API directly or add untrusted containers to that network. Auth and antiforgery cookies are HttpOnly and SameSite=Strict.

Fixture integration tests cover first-run password requirements, weak-password rejection, login/logout, CSRF, anonymous access, five-failure lockout, trusted/untrusted proxies and cookie persistence across host recreation without a bootstrap password. The container smoke test additionally verifies HTTPS proxying, API recreation, web restart and new volume permissions.
