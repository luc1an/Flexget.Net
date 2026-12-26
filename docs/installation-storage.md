# Installation storage

An installation remembers what it has already sent to Transmission in its databases. If those
databases are missing and empty ones take their place, the application would look healthy and
could download everything again. To prevent that, the API starts only when a small identity file
kept outside the database volume matches the databases it finds.

Ordinary startup never creates databases for a new installation and never writes the identity
file. Two explicit offline commands do:

| Command | Use it for |
| --- | --- |
| `--provision-installation` | A new installation on empty storage |
| `--adopt-installation` | An existing, complete installation; also explicitly upgrades its managed-source association |
| `--adopt-installation --recover-source-generation <generation>` | Restoring a lost pointer to the active uploaded source, see [below](#recover-a-missing-or-damaged-active-pointer-offline) |

They exit when they are done: 0 on success, 1 when refused. They start no web server or scheduler and contact nothing.

## The identity file

`FLEXGET_INSTALLATION_IDENTITY` names the file. Compose sets it to
`/app/installation/installation.json`, which is `installation.json` in the host directory
`FLEXGET_IDENTITY_DIR` (default `./installation`).

```json
{
  "version": 1,
  "installationId": "IN…",
  "ledgerId": "L…",
  "stateId": "ST…"
}
```

It holds no secret and never changes. Keep it with the deployment, not inside a volume, and back
it up together with the databases. Do not edit it: if it is lost, restore it from the backup or
adopt the installation again.

## Compose settings

Set these in `.env`:

```dotenv
FLEXGET_DATA_VOLUME=flexget_data
FLEXGET_SOURCES_VOLUME=flexget_sources
FLEXGET_IDENTITY_DIR=./installation
```

Both volumes are external: Compose reports an error when one does not exist instead of creating
an empty one. `docker compose down --volumes` does not remove them. The identity directory must
exist too, because Compose does not create it.

Add the overlays you normally use (`compose.tls.yaml`, `compose.media-smb.yaml`) to every command
below, before `compose.admin.yaml`. That last file only makes the identity directory writable.
Use it for the two commands here and never with `up`.

## Create a new installation

```sh
docker volume create flexget_data
docker volume create flexget_sources
mkdir installation
docker compose build
docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --provision-installation
docker compose up -d
```

The bootstrap account is created by the first ordinary start, not by provisioning.

## Adopt an existing installation

Do this once, when upgrading to the first build that requires the identity file.

1. Before upgrading, check that the databases are paired: the log of the last start contains
   `Database.PairingVerified`. An installation operator can also read
   `GET /api/management/pairing`. If they are not paired, resolve that first with the running build. Adoption does not pair databases and
   refuses unpaired ones. Builds older than 0.11.0 never paired them: see
   [pair an installation older than 0.11.0](upgrading.md#pair-an-installation-older-than-0110).
2. Stop the API, wait for it to exit, and take the [coordinated backup](#back-up-and-restore).
3. Find the names of the existing volumes:

   ```sh
   docker inspect --format '{{range .Mounts}}{{println .Name .Destination}}{{end}}' Flexget.Api
   ```

   Set `FLEXGET_DATA_VOLUME` to the one mounted at `/app/data` and `FLEXGET_SOURCES_VOLUME` to
   the one at `/app/imports`. With the default project name they are `flexgetnet_auth_data` and
   `flexgetnet_imported_sources`. Do not create new volumes.
4. Create the identity directory, build the new image and adopt:

   ```sh
   mkdir installation
   docker compose build
   docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --adopt-installation
   docker compose up -d
   ```

Adoption only reads the databases. It checks their integrity, their identities and that they
belong together, then writes the identity file. Accounts, reservations, authority and history
stay as they are.

## Start, recreate and upgrade

```sh
docker compose up -d
docker compose up -d --force-recreate
docker compose down
```

These keep the volumes and the identity file. Neither command above is needed again.

## Back up and restore

The backup set is one unit:

- the complete data volume (`/app/data`), including any `-journal`, `-wal` and `-shm` files
- the complete sources volume (`/app/imports`)
- `installation.json`
- `.env`, secret files, Compose files and TLS material

The data volume holds more than the two paired databases: the accounts (`auth.sqlite`), the encrypted
tracker credentials (`private-trackers.sqlite`) and the Data Protection keys (`keys`). Without those keys
the tracker credentials cannot be read and everybody has to sign in again. Protect the backup like a
password.

Stop the API and wait for it to exit before copying. An archive keeps the file permissions:

```sh
mkdir backup
docker run --rm -v flexget_data:/from:ro -v "$PWD/backup:/to" alpine tar -C /from -cpf /to/data.tar .
docker run --rm -v flexget_sources:/from:ro -v "$PWD/backup:/to" alpine tar -C /from -cpf /to/sources.tar .
cp installation/installation.json .env backup/
```

To restore, keep the API stopped and unpack the whole set into new volumes:

```sh
docker volume create flexget_data_restored
docker volume create flexget_sources_restored
docker run --rm -v flexget_data_restored:/to -v "$PWD/backup:/from:ro" alpine tar -C /to -xpf /from/data.tar
docker run --rm -v flexget_sources_restored:/to -v "$PWD/backup:/from:ro" alpine tar -C /to -xpf /from/sources.tar
```

Set `FLEXGET_DATA_VOLUME` and `FLEXGET_SOURCES_VOLUME` to the restored volumes, put
`installation.json` back if it is gone, and start normally. Do not provision or adopt: the identity
file from the backup already matches. The old volumes stay untouched until you remove them.

When trying out a restore, keep `FLEXGET_TRANSMISSION_ENABLED=false`: the copy has the same
schedules and authorizations as the original.

**A complete older backup is not detected.** If both databases come from the same older backup,
they are consistent with each other and with the identity file, and the application starts. It
does not know about anything sent after that backup. Before you allow execution again, compare
Transmission and its recent torrents with the execution history. The same holds for everything else
that happened outside: a restore does not undo a sent torrent or a delivered notification. If the
backup is older than the activation of native execution, the installation also reads the Python
database again. Follow
[restoring after native activation](controlled-execution.md#installation-authority-and-recovery-after-native-activation).

If only one database comes from an older backup, the application starts for diagnosis and refuses
every submission until a consistent set is restored.

## When startup is refused

The API stops with an error that contains `installation-storage-refused: <code>`, and changes nothing. With
`restart: unless-stopped`, Docker keeps retrying until you stop the container. Read the reason
with `docker compose logs flexget-api`.

| Code | What to do |
| --- | --- |
| `identity-not-configured` | Set `FLEXGET_INSTALLATION_IDENTITY`. |
| `identity-missing` | Check `FLEXGET_IDENTITY_DIR`. Restore the file, or provision or adopt once. |
| `identity-malformed`, `identity-unreadable` | Restore the file from the backup. |
| `identity-version-unsupported` | Use the build that wrote the file, or a newer one. |
| `identity-inside-storage` | Move the file out of the database directories. |
| `execution-database-missing`, `native-state-database-missing`, `authentication-database-missing` | The wrong or an empty volume is mounted, or a file was lost. Check `FLEXGET_DATA_VOLUME`; otherwise restore the backup set. |
| `…-database-empty`, `…-database-unreadable` | Restore the backup set. |
| `…-database-unidentified` | The database was never paired or is a replacement. Mount the right volume or restore the backup set. From a build older than 0.11.0, [pair it with 0.11.0 first](upgrading.md#pair-an-installation-older-than-0110). |
| `installation-identity-mismatch`, `execution-ledger-identity-mismatch`, `native-state-identity-mismatch`, `pairing-identity-inconsistent` | The databases belong to another installation or to each other's replacement. Mount the right volume or restore the backup set. |

Do not delete the identity file and provision again to get past one of these. That creates an
installation that does not know what was already submitted.

The two commands can also report:

| Code | What to do |
| --- | --- |
| `identity-already-exists` | Nothing is needed. An identity is never replaced. |
| `identity-directory-missing`, `identity-directory-read-only` | Create the directory, and include `compose.admin.yaml`. |
| `storage-not-empty` | Provisioning found existing files. Adopt them or use a new volume. |
| `storage-in-use` | Stop the API before adopting. |
| `pairing-incomplete`, `pairing-…` | The databases are not a complete, consistent pair. Restore the backup set. |

## If provisioning was interrupted

Nothing is removed automatically, and the API stays refused with `identity-missing`.

1. Run `--adopt-installation`. If provisioning had finished everything except the identity file,
   this verifies the databases and completes it.
2. If adoption refuses, the databases were never finished and nothing was ever acquired with
   them. Create a new volume, set `FLEXGET_DATA_VOLUME` to it and provision again. Remove the
   unfinished volume yourself when you no longer need it.

Step 2 applies only to a first installation that never started.

## Running without Compose

The same commands take the application's normal configuration:

```sh
dotnet FlexGet.Api.dll --provision-installation
dotnet FlexGet.Api.dll
```

Set `FLEXGET_INSTALLATION_IDENTITY` to a file in an existing directory outside the directories of
the databases.

For local development from the repository root:

```sh
mkdir src/FlexGet.Api/installation
dotnet run --project src/FlexGet.Api -- --provision-installation
dotnet run --project src/FlexGet.Api
```

The first ordinary start needs `FLEXGET_BOOTSTRAP_ADMIN_PASSWORD`; see [authentication](authentication.md).

The launch profile sets `FLEXGET_INSTALLATION_IDENTITY` to `installation/installation.json` below the
project directory, beside its `data` directory. The check is the same in every environment. The [Aspire AppHost](aspire-development.md) runs the
provisioning command itself, and only for a new disposable instance that has no data.

## Managed source storage

The directory is private to the application (mode 0700, files 0600). Builds between 0.11.0 and this one
created it with mode 0755 on new installations: other users of the volume could list names, but not read
the files. `--adopt-installation` corrects it, an ordinary start does not.

When `DOTNET_RUNNING_IN_CONTAINER=true` and `FLEXGET_SOURCE_UPLOAD_DIR` is nonempty,
that directory must already belong to this installation. Fresh `--provision-installation`
creates its private `.flexget-sources` marker with the existing installation ID. Ordinary
startup never creates the directory or marker, and never substitutes mounted configuration
for ambiguous uploaded storage. Mounted-only operation remains available when managed
uploads are deliberately disabled; host/Aspire defaults remain mounted-only.

The marker is version 2, with LF line endings and a final newline:

```text
FlexGet.NET copied sources v2
IN<the existing 24-hex installation suffix>
unused
```

The last line changes once to `activated` before the first active pointer is committed.
It never changes back. An `unused` root containing only its marker can still use mounted
sources. Any generation/pending activation evidence without `active`, or an `activated`
marker without `active`, refuses startup. A valid active pointer must identify a validated
configuration/database pair or a deliberately saved configuration-only generation.
The external `installation.json` never contains a generation ID and is not changed by edits.
Keep it in the deployment identity directory, outside both the database and managed source
volumes; it is not an entry in the managed source root.

### Upgrade an existing managed source root

Stop the API and back up the entire coordinated set, including the complete source volume.
Confirm the configured source volume is the intended one; a legacy version-1 marker alone
does not prove ownership. Then run the existing command:

```sh
docker compose build flexget-api
docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --adopt-installation
```

This explicitly associates a valid legacy source root with the verified database pair.
An existing `installation.json` is checked and retained byte-for-byte, not overwritten.
The source pointer, configuration, copied database and configuration-only marker are retained.
The command also works during the original adoption of an installation without an external
identity. Missing/unmarked source roots, foreign associations and ambiguous active pointers
are refused. Never remove the marker or use fresh provisioning to bypass that refusal.
An older empty source root is adoptable only when it has its valid legacy marker and no
activation evidence. There is no automatic source binding on ordinary startup.

### Recover a missing or damaged active pointer offline

1. Stop the application and wait for its process to exit. Do not recover beside a running API.
2. Make a separate backup of the **entire** source root, including `.flexget-sources`, `active`,
   `next`, every generation and any partial files. Preserve the native databases and external
   identity as part of the coordinated backup. Keep the backup outside the live source root.
3. Explicitly select the intended 32-character lower-case hexadecimal generation directory
   using your operational records and configuration contents. Do not choose automatically
   by timestamp, directory name order, or apparent completeness. If the intended generation
   cannot be established, retain the evidence and restore a known coordinated backup.
4. Run adoption with that explicit generation (replace the example argument):

   ```sh
   docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --adopt-installation --recover-source-generation <32-hex-generation>
   ```

   The command takes the database ownership lock, verifies the installation/pairing,
   validates the selected YAML and standalone database or configuration-only marker, and
   atomically restores `active`. It does not modify generation contents, delete other
   generations, overwrite a foreign association or change an existing external identity.
   An existing legacy marker is explicitly upgraded; the existing installation association
   otherwise remains in place. If `active` is itself a directory, preserve it in the backup
   and move that directory aside offline before running recovery; the command does not
   recursively remove it. An invalid selected generation is refused without pointer changes.
5. Start normally only after the command succeeds. Startup validates again. Once the selected
   committed generation is verified, normal obsolete-generation cleanup can resume; retain
   your separate backup until the recovery has been reviewed.

The recovery argument is accepted only with the explicit offline adoption command. No setting
or environment variable enables recovery or initialization during an ordinary start.

An interrupted first upload is not an unused store: preserve its generations and explicitly
recover a validated selection, or restore the coordinated source backup. An interrupted
replacement with its old valid pointer retains that old committed generation; uncommitted
staging may be cleaned after validation. A normal failed/cancelled request removes only its
own uncommitted staging when the durable pointer/association still agree.

Errors use `managed-source-storage-refused: <code>`, including `source-root-missing`,
`source-association-missing`, `source-association-invalid`,
`source-association-upgrade-required`, `source-installation-mismatch`,
`source-pointer-missing`, `source-pointer-invalid`, `source-generation-missing`,
`source-generation-invalid` and `source-activation-inconsistent`. Preserve evidence and
restore/recover offline instead of deleting files to make startup proceed.

Always restore `.flexget-sources`, `active` and all selected generation contents together
with the matching data volume and external identity. A coherent older backup is not a
monotonic revision record; compare recent operational activity before resuming execution.

## What is not covered

- A complete older backup set, as described above.
- `auth.sqlite` must exist and be a SQLite file, but it carries no installation identity. An
  `auth.sqlite` from another installation is not recognized.
- The encryption keys and `private-trackers.sqlite` are not checked by the installation identity guard.
