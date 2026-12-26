# Private tracker passkeys

Open **Settings > Private Trackers**. Add the exact hostname (for example,
`torrent.org`), query parameter name (default `passkey`), passkey and enabled state.
Up to 32 tracker hosts are supported. Subdomains need separate entries. Hostnames
are normalized to lowercase ASCII/IDN; schemes, ports, wildcards, IP literals and
trailing-dot configuration names are rejected.

**Edit** lets you replace a secret without revealing it. A blank replacement keeps
the current key. **Remove stored passkey** clears it; **Delete** removes the entire
entry. Lists expose only `hasPasskey`, never the stored value or a reusable masked
value. The browser uses transient component state, clears entered keys after save
attempts/reset, and never puts them in localStorage.

## Manual acquisition

For an enabled entry, a Manual Add URL such as
`https://torrent.org/download.php?id=2233` receives the configured query parameter
immediately before the HTTP request. Names and values are URL-encoded and existing
query parameters are preserved. An existing matching key is not duplicated.
Conflicting or repeated keys, including case-variant conflicts, fail with a fixed
error. Remove credentials from the pasted URL and inspect again to resolve that
error. Exact host matching never grants a parent domain's key to a subdomain.

Disabled entries and entries without a key append nothing. Magnet URIs are
unchanged. Configured RSS feeds and RSS task torrent acquisition intentionally
keep their existing credential behavior; broader support needs a separate review
of task/source semantics. No second URL-fetching implementation was introduced.

The acquisition context separates the original URI from its authenticated request
URI. Neither is returned in inspection responses or persisted in the submission
ledger. Manual plans retain validated metainfo only. Confirmation reuses the
captured payload without another download and still needs explicit approval.
Transmission hash reservations, duplicate protection and reconciliation remain
unchanged. Key rotation affects future acquisitions: re-inspect pending plans if
their captured metainfo contains old tracker announce credentials. Existing
torrents in Transmission are never changed by a settings edit.

## Redirect and network policy

Requests carrying a configured key may follow the existing maximum of five
redirects on the same hostname only. Each destination is independently validated,
DNS-resolved, checked for public addresses and pinned to those addresses. A missing
key is reapplied; a conflicting destination key is rejected. Cross-host redirects
are blocked before any request to that destination, even when Location explicitly
copies a key. HTTPS-to-HTTP downgrade stays forbidden. No Referer header is sent.
Unconfigured requests retain existing redirect behavior and never start attaching
stored credentials opportunistically after a host change.

Use HTTPS for the application when entering secrets, and for the tracker whenever
it supports it. Manual Add warns about HTTP before
inspection: HTTP transmits credentials without encryption. The app does not
silently switch schemes or probe alternate URLs. Public-address-only SSRF checks,
standard HTTP/HTTPS ports, DNS pinning, response limits and deadlines remain in
force. Private-tracker authentication does not bypass network restrictions.

## Persistence and privacy

`private-trackers.sqlite` lives beside `FLEXGET_AUTH_DB`, normally at
`/app/data/private-trackers.sqlite` in the existing private `auth_data` volume.
No table is added to imported SQLite and FlexGet YAML is unchanged. Passkeys are
encrypted using the existing ASP.NET Data Protection provider with a dedicated
protection purpose. Metadata is plaintext; the SQLite file is owner-only on POSIX.
Back up the private data volume including its Data Protection keys. Missing key
material makes old secrets unreadable; replace them in Settings. An operator with
both the database and Data Protection key material can recover the credentials.

These are application-wide settings under the current authenticated-operator
model. There is no separate read-only/admin role in the existing application.
Every route requires authentication, every POST requires CSRF, and responses use
`Cache-Control: no-store`. Input DTOs have safe `ToString` implementations and
transport failures use fixed codes without upstream bodies or authenticated URLs.

The API runtime sets `System.Net.Http.EnableActivityPropagation=false` to disable
URL-bearing outbound HTTP DiagnosticListener/Activity propagation. This is a
process-wide diagnostic privacy choice; it does not change RSS HTTP requests.
The [.NET 10 setting](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/GlobalHttpSettings.cs)
and [DiagnosticsHandler](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/DiagnosticsHandler.cs)
explain why avoiding HttpClientFactory logging alone would still expose raw request
objects to diagnostic subscribers. Do not add HTTP instrumentation that records
credential-bearing request objects. Privileged memory/debug inspection is outside
response redaction, as for other process credentials.

## API

| Method | Route | Input / result |
| --- | --- | --- |
| GET | `/api/execution/trackers` | Metadata list, including `hasPasskey` |
| POST | `/api/execution/trackers/save` | `{id,hostname,enabled,parameterName?,passkey?,removePasskey?}`; metadata result |
| POST | `/api/execution/trackers/{id}/delete` | Delete an entry; `{deleted:true}` |

Create with `id:null`. On update, omit `passkey` to retain it. Empty strings and
combining replacement with `removePasskey:true` are rejected. Save uses the existing
closed JSON reader with a 4 KiB body limit. Secrets never appear in these settings
endpoint URLs or responses.

## Validation

5,118 .NET tests passed (4,732 compatibility and 386 API integration), including
23 tracker regression cases. They use in-process fake tracker/RPC servers and fake
public DNS, never real trackers. Coverage includes query preservation/encoding,
exact hosts, multiple entries, conflicts, redirects, HTTPS downgrade, absent
Referer, SSRF, ciphertext persistence, replacement/removal, lost protection keys,
HTTP diagnostics, fixed errors, authentication/CSRF and manual confirmation.

All 150 web tests passed, including UI replacement/removal, multiple hosts, HTTP
warnings and API response allowlists. Production build and formatting passed;
the solution built with warnings treated as errors. Isolated HTTP Docker smoke
passed, including encrypted settings after API recreation, replacement/removal,
CSRF and the published runtime privacy setting. No real torrents were submitted.
