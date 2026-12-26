# Release notes

## FlexGet.NET v1.0.0

The first release meant to replace Python FlexGet in production. The compatibility reference remains Python FlexGet 3.22.6.

- **Native execution:** native authority takes over from the copied Python database through activation, with rollback until the first submission. Python is no longer needed afterwards.
- **Safe submissions:** reservations are kept when Transmission's response is uncertain, there is controlled execution with manual confirmation, and schedules need standing authorization.
- **Installation storage:** an external `installation.json` identifies the paired databases. Offline `--provision-installation` and `--adopt-installation` commands set it up, and an ordinary start is refused when storage is missing, replaced or mismatched. A refused start prints one line with its code and exits with 1.
- **Copied sources:** a private managed source store with explicit association and offline pointer recovery.
- **Numbered series:** sequence series are identified, imported and acquired.
- **Dependencies:** security advisories in the .NET dependencies are resolved.

**Upgrading.** Follow [upgrading](upgrading.md). Installations without `installation.json` are adopted once. Installations older than 0.11.0 must first be [paired with 0.11.0](upgrading.md#pair-an-installation-older-than-0110). A migrated database is refused by older versions.
