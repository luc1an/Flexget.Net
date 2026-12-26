# Read-only NAS filesystem checks

Manual RSS simulations can now evaluate `exists_series` against a dedicated
read-only mount. No download, media content read, filesystem write, task execution
or SQLite learning is enabled.

For an SMB share, add these settings to the ignored `.env` file:

```dotenv
FLEXGET_MEDIA_HOST=your-nas-address
FLEXGET_MEDIA_SERIES=series
FLEXGET_MEDIA_MOVIES=movies
FLEXGET_MEDIA_OTHER=other
FLEXGET_MEDIA_USERNAME=your-smb-account
FLEXGET_MEDIA_PASSWORD='your-smb-password'
FLEXGET_SERIES_MOUNTS='{"/original/configured/series/path/":"/app/media/series"}'
```

The JSON key must exactly match the expanded FlexGet `exists_series.path`,
including any trailing slash. The original YAML remains unchanged. SMB mount
options are comma-separated; accounts whose password contains a comma require
a host-managed mount instead of the direct CIFS volume.

Start or update the containers with the additional Compose file:

```sh
docker compose -f compose.yaml -f compose.media-smb.yaml up -d --build
```

Include any TLS/proxy Compose overrides already used by the deployment. The
optional file creates separate `series`, `movies` and `other`
volumes using the Docker host's CIFS support. The share names default to `series`,
`movies` and `other`; all three shares must exist when using this override.
The legacy `FLEXGET_MEDIA_SHARE` remains a fallback when `FLEXGET_MEDIA_SERIES`
is unset. The API sees them at `/app/media/series`, `/app/media/movies` and
`/app/media/other`. Only the series mount currently supplies filesystem evidence;
mounting Movies and Other does not add scanning or duplicate detection. Both the CIFS mount and API mount are read-only, and volume copy-up
is disabled. Authentication/mount failures prevent the container from starting;
they cannot silently substitute a new empty volume. The credentials are local
deployment settings and must not be committed.

If Docker runs on the NAS itself, a read-only bind of its existing local series
folder to `/app/media/series` is also suitable, using the same JSON mapping.
Changing an existing CIFS volume's credentials/options requires recreating that
volume after its containers are stopped; rebuilding the image does not update
Docker volume options.

After restarting, rerun the RSS simulation. Otherwise eligible best candidates
can become accepted, while matches on disk are rejected as **Episode already
exists on disk**. The filesystem column reads **Checked**. Inferior candidates
remain rejected by the existing quality-first selection policy. SQLite checks
and all other required rules still apply independently.

The adapter supports exact literal root mappings. Video extensions follow the
pinned FlexGet plugin; directory names are also parsed, matching its non-recursive
behavior. Templated paths remain unavailable.

A numbered (sequence) series is matched by its number, whatever its padding. As in
FlexGet, files are read by the name of the series and not by its alternate names. A
file of the series that is read as no number, or as an episode, says nothing that can
be relied on, so its releases stay undecided. A name with no digit besides those of the
series, such as the folder of a series, holds no number and is passed over.

`recursive: true` descends beneath the configured root instead of reading only
its immediate children. The traversal is bounded and read-only: it descends at
most three directory levels below the mount root, never follows symbolic links or
directory junctions, never leaves the authorized mount, and reads names only.
Episode files inside series or season folders are therefore visible to
`exists_series` when the task asks for recursion. Without `recursive: true` the
immediate-children behavior is unchanged, so a task never changes meaning
silently.

Enumeration rejects symlinks/reparse points, missing/unreadable roots, names over
512 characters, or a scan exceeding three seconds. An immediate scan allows at
most 4,096 entries and 256 KiB of names; a recursive scan allows 16,384 entries
and 1 MiB of names. Exceeding a limit fails the whole inventory closed: an
unevaluated filesystem is never reported as an empty one, and the distinction
between "series not found" and "filesystem could not be evaluated" is preserved.
Cancellation is checked between filesystem calls; an OS-level stalled network
directory operation can take longer to return. Two immediate inventories must
agree before the evidence is used. These are point-in-time filename observations,
not a filesystem transaction or a guarantee against later NAS changes. The
inventory participates in the opaque simulation ID.

Disk names use the native series parser with the canonical series name and default
parser options, then the existing source-verified `ExistsSeries` comparator for
episode identity, quality policy and proper count. Paths and filenames stay out of
reports and logs. Unsupported parsing or incomplete evidence never authorizes an
acceptance. The existing effects-disabled and preview-ordering limits still apply.

`content_filter` follows the pinned Python missing-metadata behavior: with
`strict: false` (the default), absent torrent file lists skip that check and preserve
the existing decision. Reports include `skipped-missing-content-files`; this does
not claim the torrent contents passed inspection. With `strict: true`, missing file
lists reject the candidate. Supplied file lists still undergo the configured rules.

## Transmission destinations are separate

`FLEXGET_MEDIA_SERIES`, `FLEXGET_MEDIA_MOVIES` and `FLEXGET_MEDIA_OTHER` name
SMB shares on `FLEXGET_MEDIA_HOST`. They are not download directory paths.
For example, `FLEXGET_MEDIA_SERIES=series` mounts `//your-nas/series` read-only
at `/app/media/series` in the API. The downloaded data is written by Transmission,
using its own writable mount and `FLEXGET_TRANSMISSION_SERIES_DIR` (and the
corresponding Movies/Other settings). Set these to the paths Transmission sees,
such as `/downloads/series`, even if the API sees the same NAS folder at a
different path. Both sets of settings live in the local `.env`; Settings displays
the Transmission destinations without persisting separate overrides.

The base Compose configuration disables ASP.NET configuration-file watching.
Its recursive startup watcher can otherwise traverse `/app/media` and block on
SMB I/O before the HTTP listener or startup logs are available. Apply deployment
configuration changes by recreating the API container; source-upload reloads
remain independent of this setting.
