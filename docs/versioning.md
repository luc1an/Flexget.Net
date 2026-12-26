# Application and build versions

The footer opens an About dialog with three separate concepts:

- **Application version:** local Git version tag on HEAD (`v1.2.3`,
  `1.2.3-preview`, etc.), falling back to `1.0.0` from `Version.props`.
- **Build information:** full/short HEAD commit, branch and UTC build timestamp.
- **Upstream reference:** FlexGet **3.22.6**. This identifies the compatibility
  reference; it does not claim complete compatibility.

`Version.props` is the common fallback/reference source for .NET and Vite. Local
builds read Git at build time, not at application startup. Git-free source archives
use the fallback version and `unknown` commit/branch. Detached HEAD is shown as HEAD.
Ancestor tags do not override the current fallback version. Only version-shaped
tags are used; fetch release tags before building a release.
The timestamp identifies the actual build, including Docker's cached build layer.
Metadata describes HEAD; it does not certify uncommitted source changes.

## Building containers

`.git` is excluded from the image build context, so stamp images by passing these four
`--build-arg` values to both Dockerfiles, or by setting them as environment variables for
`docker compose build`: `FLEXGET_APP_VERSION`, `FLEXGET_BUILD_COMMIT`, `FLEXGET_BUILD_BRANCH`,
`FLEXGET_BUILD_DATE` (UTC `yyyy-MM-ddTHH:mm:ssZ`). The same environment names override
local .NET/Vite builds. The upstream reference remains controlled by `Version.props`.
Compose forwards the same four metadata environment values as build arguments to both
images.
For example:

```sh
export FLEXGET_BUILD_COMMIT=$(git rev-parse HEAD) FLEXGET_BUILD_BRANCH=$(git rev-parse --abbrev-ref HEAD) FLEXGET_BUILD_DATE=$(date -u +%Y-%m-%dT%H:%M:%SZ)
export FLEXGET_APP_VERSION=$(git describe --tags --exact-match 2>/dev/null | sed 's/^v//')
docker compose build
```

Plain `docker compose up -d --build` still works; unstamped images report the fallback
version and unknown commit/branch.
The UI explains that their complete build identity cannot be verified.

## API and mismatch detection

Authenticated `GET /api/version` returns immutable compiled metadata with
`Cache-Control: no-store`:

```json
{
  "applicationVersion": "1.0.0",
  "commit": "0123456789abcdef0123456789abcdef01234567",
  "shortCommit": "0123456",
  "branch": "main",
  "buildDate": "2026-10-25T12:00:00Z",
  "upstreamReferenceVersion": "3.22.6"
}
```

Unavailable or invalid dates are null. `/api/health.version` uses the same application
version. Metadata has no database/configuration/environment dump or execution capability.

Vite embeds the frontend stamp; the UI separately requests the backend stamp. Different
application versions, known full commit IDs, or upstream references produce a footer
and About warning. Build dates and branch labels may legitimately differ and do not
trigger a mismatch. Unknown commit IDs are explicitly unevaluable, not certified equal.
Backend loading/unavailable/retry states do not hide the frontend stamp. Refreshing the
page and deploying matching images resolves stale frontend/backend builds.

## Current release preparation

The current product fallback is defined only in `Version.props`; the API assembly
metadata and Vite frontend display continue to derive from it through their existing
stamping mechanisms. The private npm package version `1.0.0` follows the release; it is tooling metadata,
not the displayed product version. FlexGet `3.22.6` remains the compatibility reference.
Historical stage version labels are not rewritten during a release bump. .NET assemblies
use release version 1.0.0 (numeric assembly/file version 1.0.0.0); the API informational
version retains the SDK commit suffix and its separate build metadata attributes.
There are no existing OCI image version labels or versioned image names to bump;
container application identity comes from these compiled API/frontend stamps.

For the historical M8 Configuration Editor scope, private managed-storage
requirements and retained backup procedures see [release notes](release-notes.md)
and [upgrading](upgrading.md). Container metadata unit tests validate stamping only;
build and smoke-test the matching images using synthetic configuration before
deployment. The historical verification below does not certify a new build.
