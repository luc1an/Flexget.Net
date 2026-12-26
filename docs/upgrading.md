# Upgrading and moving from Python FlexGet

This is the current procedure. [Installation storage](installation-storage.md) has the details of each storage command and every refusal code. [Acquisition and authority](acquisition-authority.md) explains what each step changes. Decide the points in [deployment preparation](deployment-preparation.md) first.

| You have | Follow |
| --- | --- |
| Nothing yet | [Create a new installation](installation-storage.md#create-a-new-installation), then steps 3 to 5 |
| An installation without `installation.json` (0.11.0 or older) | All steps. Older than 0.11.0: [pair the databases with 0.11.0 first](#pair-an-installation-older-than-0110) |
| An installation with `installation.json` | Steps 1 and 2. Adopt again if its copied sources were never associated |

Use the same `-f` files in every command. The examples show the base file. With TLS or SMB media add `-f compose.tls.yaml` or `-f compose.media-smb.yaml` after `compose.yaml`.

## 1. Stop and back up

1. Set `FLEXGET_TRANSMISSION_ENABLED=false` in `.env`. Existing grants could otherwise submit as soon as the new version starts.
2. Wait until no execution is running, and reconcile uncertain submissions.
3. Stop the API and wait until its process has ended. Stopping can take as long as a running execution, see [stopping the API](container-deployment.md#stopping-the-api).
4. Take the complete [backup set](installation-storage.md#back-up-and-restore). Both databases, the keys, the copied sources and `installation.json` belong to one moment.

A per-series authority of release 0.11.0 that is still prepared or pending has to be settled with that release first. This version keeps the records, but refuses every acquisition with `series-authority-outstanding`.

## 2. Install the new version

```sh
docker compose build
docker compose config --quiet
```

`config --quiet` checks the files without printing credentials. Do not share the output of `config` without `--quiet`.

Then, only for an installation without `installation.json` or with sources that were never associated, adopt it once:

```sh
docker compose -f compose.yaml -f compose.admin.yaml run --rm --no-deps flexget-api --adopt-installation
```

Never use `--provision-installation` for an upgrade. The preparation of the volume names and the identity directory is described in [adopt an existing installation](installation-storage.md#adopt-an-existing-installation).

### Pair an installation older than 0.11.0

Builds before 0.11.0, including 0.10.0-preview, never paired the execution ledger with the native state store. Adoption only reads, so it refuses such databases with `execution-database-unidentified` and changes nothing. Pair them once with release 0.11.0, after the backup and before adopting:

1. Start the 0.11.0 API image on the same data and sources, with `FLEXGET_TRANSMISSION_ENABLED=false`, `FLEXGET_NATIVE_SHADOW_ENABLED=false`, `FLEXGET_OPERATIONS_DB=/app/data/operations.sqlite` and no network (`docker run --network none`).
2. Wait until its log contains `Database.PairingVerified`, then stop it and wait for it to exit.
3. Adopt with the new version as above.

0.11.0 adds `operations.sqlite`, which later versions no longer open. If the log reports `pairing-association-unestablished` instead, the stores were used and an installation operator has to reconcile them with 0.11.0 first. Do not adopt or provision until the log shows `Database.PairingVerified`.

A rebuild of 0.11.0 from its tag no longer passes the package audit. Use the image built at the time of the release, and only for this offline start.

Start it:

```sh
docker compose up -d
```

On the first start the databases are migrated to the current format:

- A pre-M7 ledger without a schedule marker receives schema 4 scheduling tables.
- Supported native versions **1, 2 and 3** upgrade transactionally to **4**.
- Existing receipts, reservations, notification evidence and schedule history remain.
- Migration creates no standing grants and does not infer consent from existing accounts,
  schedules, enabled flags, prior manual confirmation or Python job records.
- Existing grants from intermediate M7 builds retain their recorded state and scope;
  migration does not renew stale, invalidated or revoked consent.
- Legacy acknowledgements are retained as historical review evidence. Missing original
  actor/request information remains unknown; restart does not invent that information.
- Repeated startup does not duplicate acknowledgement audit or restore retired queue items.

Unsupported schema versions and conflicting historical claims fail closed. Failed
migration does not authorize dropping records or deleting the ledger. Preserve the
backup and evidence, investigate the reported condition, and do not bypass the error
with a fresh empty database. Read-only access to older ledgers does not perform an upgrade.
Legacy SQLite and authoritative YAML are not rewritten by these migrations.

A migrated database is refused by older versions. Going back therefore needs the backup and the old version together.

Check that the log contains `Database.PairingVerified`, sign in, and review **Schedule → Operator recovery** and **Activity**.

## 3. Import the Python library

Until activation, decisions are made from the copied Python database. Activation imports it once more, so this step is a rehearsal that shows what will be withheld.

Assess a copy of the database offline. This changes nothing:

```sh
dotnet run --project tools/FlexGet.LegacyAssessment -- --database <copy of db-config.sqlite> --report <new report file>
```

Exit code 0 means that everything can be imported, 1 that the report lists something to review. The report has to be a new file in an existing folder, outside the repository or under `.artifacts`.

To import, an account in `FLEXGET_SERIES_IMPORT_OPERATOR_IDS` uses `POST /api/management/series-import`. It writes only to the native database. An import never authorizes an acquisition.

Use the account that will own execution. Only its imported history counts after activation.

## 4. Activate native execution

The account needs to be listed in `FLEXGET_INSTALLATION_OPERATOR_IDS`.

1. Stop Python FlexGet permanently, including anything that starts it.
2. Upload or mount the final copy of its database together with the configuration.
3. Take the backup set again.
4. Open **Settings → Installation Migration**, confirm both statements and activate.
5. Review the withheld series in the answer. Resolve them under **Settings → Advanced and Diagnostics**, or leave them withheld.

The refusal codes are listed under [activation](acquisition-authority.md#activation). If the answer is lost, read the status before trying again.

**Rollback** is possible on the same page, only while no submission was started after activation. Then start Python FlexGet again only after the rollback, with execution disabled here.

Execution is still disabled. Enable it after the checks in [deployment preparation](deployment-preparation.md#checks-before-execution-is-enabled). Then each owner reviews the schedules and grants authorization. Creating, enabling or importing a schedule never grants it.

## 5. Retire the Python database

Do this only when a rollback is no longer wanted.

1. Under native authority, open **Configuration Editor**, review the configuration and save it. The saved copy contains the configuration only, without a Python database, and becomes the active source.
2. Restart the API. The status shows the Python database as `not-required`.
3. Previews and schedules work as before.

`FLEXGET_LEGACY_DIR` is still required by `compose.yaml`. Keep the directory. The files in it are no longer read. Keep the final copy of the Python database with your backups.

Saving changes the configuration that grants are bound to, so schedules need a new grant if its content changed.

Without managed source storage, remove the database by leaving `FLEXGET_LEGACY_DB` unset in your own deployment instead. `compose.yaml` always sets it.

An uploaded source that lost its database in any other way is not treated as retired. Startup refuses it.

## Go back to an earlier version

There is no downgrade in place. Restoring an older backup forgets everything that was sent afterwards, so it could be sent again. Follow [restoring after native activation](controlled-execution.md#installation-authority-and-recovery-after-native-activation) and keep execution disabled until every later submission is accounted for.
