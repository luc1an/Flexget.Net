import { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  CardContent,
  Checkbox,
  FormControlLabel,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { privateTrackerApi, type PrivateTracker } from './privateTrackerApi';

export default function PrivateTrackers() {
  const [items, setItems] = useState<PrivateTracker[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [editing, setEditing] = useState<string | null>(null);
  const [hostname, setHostname] = useState('');
  const [parameter, setParameter] = useState('passkey');
  const [passkey, setPasskey] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [removePasskey, setRemovePasskey] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setLoaded(false);
    privateTrackerApi
      .list(controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) {
          setItems(value);
          setLoaded(true);
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) setError('Private tracker settings are unavailable.');
      });
    return () => controller.abort();
  }, [revision]);
  function reset() {
    setEditing(null);
    setHostname('');
    setParameter('passkey');
    setPasskey('');
    setEnabled(true);
    setRemovePasskey(false);
  }
  function edit(item: PrivateTracker) {
    setEditing(item.id);
    setHostname(item.hostname);
    setParameter(item.parameterName);
    setEnabled(item.enabled);
    setPasskey('');
    setRemovePasskey(false);
    setError('');
  }
  async function save() {
    setBusy(true);
    setError('');
    try {
      await privateTrackerApi.save({
        id: editing,
        hostname,
        parameterName: parameter,
        enabled,
        ...(passkey ? { passkey } : {}),
        removePasskey,
      });
      reset();
      setRevision((value) => value + 1);
    } catch (e) {
      setPasskey('');
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  async function remove(id: string) {
    setBusy(true);
    setError('');
    try {
      await privateTrackerApi.remove(id);
      if (editing === id) reset();
      setRevision((value) => value + 1);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  return (
    <Card>
      <CardContent>
        <Stack spacing={2}>
          <Typography variant="h6">Private Trackers</Typography>
          <Typography variant="body2">
            For manual torrent URLs only. Exact hostnames are matched; subdomains need their own
            entry. Stored passkeys are never displayed.
          </Typography>
          <Alert severity="warning">
            Use HTTPS tracker URLs whenever supported. HTTP transmits the passkey without
            encryption. Credentialed requests cannot redirect to another hostname.
          </Alert>
          {error && <Alert severity="error">{error}</Alert>}
          {!loaded && <Typography>Loading private trackers…</Typography>}
          {items.map((item) => (
            <Stack key={item.id} direction="row" spacing={1} alignItems="center">
              <Typography sx={{ overflowWrap: 'anywhere', flex: 1 }}>
                {item.hostname} · {item.enabled ? 'Enabled' : 'Disabled'} ·{' '}
                {item.hasPasskey ? 'Passkey stored' : 'No passkey'}
              </Typography>
              <Button
                disabled={busy}
                onClick={() => edit(item)}
                aria-label={`Edit tracker ${item.hostname}`}
              >
                Edit
              </Button>
              <Button
                disabled={busy}
                onClick={() => remove(item.id)}
                aria-label={`Delete tracker ${item.hostname}`}
              >
                Delete
              </Button>
            </Stack>
          ))}
          <Typography variant="subtitle1">{editing ? 'Edit tracker' : 'Add tracker'}</Typography>
          <TextField
            label="Tracker hostname"
            value={hostname}
            disabled={busy}
            onChange={(event) => setHostname(event.target.value)}
            placeholder="torrent.org"
            autoComplete="off"
            slotProps={{ htmlInput: { maxLength: 253 } }}
          />
          <TextField
            label="Query parameter name"
            value={parameter}
            disabled={busy}
            onChange={(event) => setParameter(event.target.value)}
            slotProps={{ htmlInput: { maxLength: 128 } }}
          />
          <TextField
            label={editing ? 'Replacement passkey' : 'Passkey'}
            type="password"
            value={passkey}
            disabled={busy || removePasskey}
            onChange={(event) => setPasskey(event.target.value)}
            autoComplete="new-password"
            helperText={
              editing ? 'Leave blank to keep the stored key.' : 'Saved encrypted on the server.'
            }
            slotProps={{ htmlInput: { maxLength: 2048 } }}
          />
          <FormControlLabel
            control={
              <Checkbox
                checked={enabled}
                disabled={busy}
                onChange={(event) => setEnabled(event.target.checked)}
              />
            }
            label="Tracker enabled"
          />
          {editing && (
            <FormControlLabel
              control={
                <Checkbox
                  checked={removePasskey}
                  disabled={busy}
                  onChange={(event) => {
                    setRemovePasskey(event.target.checked);
                    setPasskey('');
                  }}
                />
              }
              label="Remove stored passkey"
            />
          )}
          <Stack direction="row" spacing={1}>
            <Button onClick={save} disabled={busy || !loaded || !hostname || !parameter}>
              {editing ? 'Save tracker' : 'Add tracker'}
            </Button>
            <Button disabled={busy} onClick={reset}>
              Clear form
            </Button>
          </Stack>
        </Stack>
      </CardContent>
    </Card>
  );
}
