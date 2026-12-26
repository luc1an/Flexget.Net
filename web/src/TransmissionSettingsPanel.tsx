import { Alert, Button, Card, CardContent, Stack, Typography } from '@mui/material';
import { useEffect, useState } from 'react';
import { executionApi } from './executionApi';

export function TransmissionSettingsPanel() {
  const [enabled, setEnabled] = useState<boolean | null>(null),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [result, setResult] = useState('');
  useEffect(() => {
    const c = new AbortController();
    executionApi
      .status(c.signal)
      .then((v) => {
        if (!c.signal.aborted) setEnabled(v.enabled);
      })
      .catch(() => {
        if (!c.signal.aborted) setError('Execution status is unavailable.');
      });
    return () => c.abort();
  }, []);
  async function test() {
    setBusy(true);
    setError('');
    setResult('');
    try {
      const v = await executionApi.connection();
      setResult(`Connected · RPC ${v.rpcVersion}`);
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
          <Typography variant="h6">Transmission</Typography>
          <Typography>
            Controlled submission:{' '}
            {enabled === null
              ? 'Unavailable'
              : enabled
                ? 'Enabled · confirmation required'
                : 'Disabled'}
          </Typography>
          <Typography variant="body2">
            Connection testing is read-only. Scheduled execution is managed separately in Schedule.
          </Typography>
          {error && <Alert severity="error">{error}</Alert>}
          {result && <Alert severity="success">{result}</Alert>}
          <Button disabled={busy} onClick={test}>
            {busy ? 'Testing connection…' : 'Test Transmission connection'}
          </Button>
        </Stack>
      </CardContent>
    </Card>
  );
}
