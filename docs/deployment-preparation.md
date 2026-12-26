# Deployment preparation

These are the decisions and checks an operator has to make before FlexGet.NET takes over from Python FlexGet. None of them can be answered from the repository.

**This page authorizes nothing.** Completing it does not enable execution, activate the installation or grant a schedule. All values below are placeholders.

## Decisions

| # | Decision | Status |
| --- | --- | --- |
| 1 | Which configuration is the production configuration | Open |
| 2 | HTTPS address of every tracker feed | Open |
| 3 | Protected address of the Transmission RPC service | Open |
| 4 | Remove connection settings from the tasks | Open |
| 5 | Download folders | Open |
| 6 | Access to the mounted media | Open |
| 7 | Tracker credentials | Open |
| 8 | Delivery of notifications | Open |
| 9 | Submitting from histories with repeated downloads | Open, off by default |
| 10 | Schedules, time zones and standing authorization | Open |
| 11 | Movies | Observation only until a rule is approved |

### 1. Production configuration

More than one configuration exists, and they differ. Identify the one that is meant for production, the matching Python database, and the account that will own execution.

An uploaded pair takes precedence over the mounted files. Check **Settings → Storage and Imported Sources** to see which source is active. Do not copy settings from another configuration without reviewing them.

### 2. Tracker feeds over HTTPS

Feeds that carry a passkey in an `http://` address send it unencrypted. A redirect to HTTPS does not help, because the first request was already sent.

Obtain the HTTPS address from the tracker. Check its certificate and every redirect **without** the passkey first. FlexGet.NET accepts public addresses on port 443 with a valid certificate, and refuses redirects from HTTPS to HTTP. Decide whether a passkey that was sent unencrypted should be replaced.

```yaml
rss: "https://tracker.example.invalid/feed?passkey=<PASSKEY>"
```

### 3. Transmission RPC address

The RPC credentials are sent with every request. Use HTTPS with a certificate that is valid for the name, or a network path that you have verified is protected. A private address alone is not protection. `compose.tls.yaml` covers only the web interface.

Redirects are not followed, so configure the final address:

```dotenv
FLEXGET_TRANSMISSION_RPC_URL=https://rpc.example.invalid/transmission/rpc
```

Choose this address before the first native acquisition, see [below](#changing-the-transmission-address).

### 4. Connection settings in tasks

Scheme, host and port of a task must equal the approved address. A host name never equals an IP address, even when both lead to the same machine. Such a task can be previewed but not executed (`transmission-origin-not-approved`).

Remove `host`, `port`, `username` and `password` from `transmission` in the tasks and templates. The server connection is then used. Keep `path` and the other options:

```yaml
transmission:
  path: /downloads/series/{{series_name}}/S{{series_season}}
```

### 5. Download folders

`path` is a folder on the machine of Transmission, not in the FlexGet.NET container. Verify that the folder exists and that Transmission can write to it. FlexGet.NET cannot check this.

For manual additions, set `FLEXGET_TRANSMISSION_SERIES_DIR`, `FLEXGET_TRANSMISSION_MOVIES_DIR` and `FLEXGET_TRANSMISSION_OTHER_DIR`. They do not replace a missing `path` in a task.

### 6. Mounted media

Tasks with `exists_series` need their folder mounted in the API container and mapped. The key is the path exactly as written in the configuration:

```dotenv
FLEXGET_SERIES_MOUNTS='{"/configured/series/path/":"/app/media/series"}'
```

With SMB, add `compose.media-smb.yaml` to every Compose command. If the folder is missing or unreadable, the releases of the task stay withheld.

### 7. Tracker credentials

Determine whether the torrent links in the feed already contain the credentials. If not, store them under **Settings → Private Trackers**. They are encrypted with keys in the data volume, so they cannot be read after a restore without those keys. Credentials of the feed are not reused for torrent downloads.

### 8. Notifications

Confirm the recipient, sender, server and certificate, then approve a test delivery. A failed notification does not change the acquisition, and an interrupted one is not sent again.

### 9. Repeated downloads

Decide after reviewing previews. See [repeated downloads of one quality](acquisition-authority.md#repeated-downloads-of-one-quality).

### 10. Schedules

Neither configuration declares a schedule, and the spacing of earlier runs does not define one. For each task decide the interval or cron expression, the time zone, and whether the owner grants standing authorization. Every change of the configuration or of the schedule needs a new grant.

Set `FLEXGET_LEGACY_TIME_ZONE` to the time zone in which Python FlexGet wrote its database, if known. If it is not known, leave it empty.

Stop the schedule of Python FlexGet before any schedule is authorized here.

### 11. Movies

The movie task of the assessed configuration has no rule that accepts anything, and its history shows no accepted movie. It therefore stays **observation only**: releases are listed and never submitted.

Automatic acquisition needs an explicit, approved rule, for example [`crossmatch` with a public IMDb list](imdb-watchlist.md). Individual movies can be added by hand.

## Changing the Transmission address

Reservations are stored for one Transmission address: scheme, host and port. Changing `http` to `https`, or a name to an IP address, makes it a **different** service, even when it is the same machine. Reservations made for the old address do not protect submissions to the new one.

* Choose the final address before the first native acquisition.
* If there are already acquisitions, stop execution first and resolve every uncertain submission, because reconciliation looks only at the address it was sent to. Back up the complete set. Then check with previews that known releases are still refused, with execution still disabled.
* Do not edit or delete reservations.

## Checks before execution is enabled

- [ ] Every decision above is made and recorded outside the repository.
- [ ] `docker compose … config --quiet` passes with the files that will be used.
- [ ] The complete [backup set](installation-storage.md#back-up-and-restore) was taken, and a restore was tried on other volumes.
- [ ] **Settings → Transmission** shows a successful connection test.
- [ ] Previews of every task show the expected releases and no `executionBlocker` other than the disabled execution.
- [ ] Python FlexGet is stopped.
- [ ] Nobody relies on readiness as proof that Transmission, the tracker, the media or the mail server can be reached.

Live checks and activation are done separately, with their own approval.
