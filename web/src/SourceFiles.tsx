import { useEffect, useState, type FormEvent } from 'react';
import {
  Alert,
  Button,
  Card,
  CardContent,
  Checkbox,
  CircularProgress,
  FormControlLabel,
  Stack,
  Typography,
} from '@mui/material';
import { get } from './api';

export type SourceInfo = {
  uploadEnabled: boolean;
  activeSource: 'mounted' | 'uploaded';
  maxConfigurationBytes: number;
  maxDatabaseBytes: number;
};
class SafeUploadError extends Error {}
export const sourceApi = {
  info: async (signal?: AbortSignal): Promise<SourceInfo> => {
    const v = await get<SourceInfo>('/api/management/sources', signal);
    if (
      !v ||
      typeof v.uploadEnabled !== 'boolean' ||
      !['mounted', 'uploaded'].includes(v.activeSource) ||
      v.maxConfigurationBytes !== 1048576 ||
      v.maxDatabaseBytes !== 134217728
    )
      throw new Error('Invalid source metadata.');
    return {
      uploadEnabled: v.uploadEnabled,
      activeSource: v.activeSource,
      maxConfigurationBytes: v.maxConfigurationBytes,
      maxDatabaseBytes: v.maxDatabaseBytes,
    };
  },
  upload: async (configuration: File, database: File) => {
    const csrf = await get<{ token: string }>('/api/auth/csrf');
    if (typeof csrf.token !== 'string' || !csrf.token)
      throw new SafeUploadError('Unable to initialize upload security.');
    const body = new FormData();
    body.append('configuration', configuration);
    body.append('database', database);
    body.append('sanitized', 'true');
    const response = await fetch('/api/management/sources', {
      method: 'POST',
      headers: { 'X-CSRF-TOKEN': csrf.token },
      body,
    });
    if (!response.ok)
      throw new SafeUploadError(
        response.status === 413
          ? 'Upload exceeds size limits.'
          : response.status === 422
            ? 'Validation failed. Use sanitized YAML and a standalone SQLite backup with the supported series schema.'
            : 'Upload failed. Check your session and container storage; current sources were preserved.',
      );
    const value = (await response.json()) as { activeSource: string; taskCount: number };
    if (
      value.activeSource !== 'uploaded' ||
      !Number.isSafeInteger(value.taskCount) ||
      value.taskCount < 0
    )
      throw new SafeUploadError('Invalid activation response. Refresh source status.');
    return value.taskCount;
  },
};

export default function SourceFiles({ onActivated }: { onActivated: () => void }) {
  const [info, setInfo] = useState<SourceInfo | null>(null),
    [loading, setLoading] = useState(true),
    [revision, setRevision] = useState(0);
  const [yaml, setYaml] = useState<File | null>(null),
    [database, setDatabase] = useState<File | null>(null),
    [confirmed, setConfirmed] = useState(false);
  const [busy, setBusy] = useState(false),
    [error, setError] = useState<string | null>(null),
    [success, setSuccess] = useState<string | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(null);
    sourceApi
      .info(controller.signal)
      .then((v) => {
        if (!controller.signal.aborted) setInfo(v);
      })
      .catch(() => {
        if (!controller.signal.aborted) setError('Unable to load source-upload availability.');
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [revision]);
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!yaml || !database || !confirmed || !info || busy) return;
    setError(null);
    setSuccess(null);
    if (
      yaml.size === 0 ||
      yaml.size > info.maxConfigurationBytes ||
      database.size < 100 ||
      database.size > info.maxDatabaseBytes
    ) {
      setError('Select nonempty YAML up to 1 MiB and a SQLite copy between 100 bytes and 128 MiB.');
      return;
    }
    setBusy(true);
    try {
      const count = await sourceApi.upload(yaml, database);
      setInfo({ ...info, activeSource: 'uploaded' });
      setConfirmed(false);
      setSuccess(
        `Copies validated and activated. ${count} configured tasks discovered. Execution remains disabled.`,
      );
      onActivated();
    } catch (e) {
      setError(
        e instanceof SafeUploadError
          ? e.message
          : 'Upload failed. Check your session and refresh source status.',
      );
    } finally {
      setBusy(false);
    }
  }
  return (
    <Card>
      <CardContent>
        <Stack spacing={2}>
          <Stack direction="row" alignItems="center" justifyContent="space-between">
            <Typography variant="h6">Configuration and database copies</Typography>
            <Button disabled={loading || busy} onClick={() => setRevision((v) => v + 1)}>
              Refresh source status
            </Button>
          </Stack>
          {loading ? (
            <CircularProgress size={24} aria-label="Loading source-upload availability" />
          ) : (
            info && (
              <>
                <Typography>
                  Active source:{' '}
                  {info.activeSource === 'uploaded'
                    ? 'Private uploaded copies'
                    : 'Read-only mounted files'}
                </Typography>
                {!info.uploadEnabled ? (
                  <Alert severity="info">
                    Uploads are available only in container deployments with private source storage
                    enabled.
                  </Alert>
                ) : (
                  <Stack component="form" onSubmit={submit} spacing={2}>
                    <Typography variant="body2" color="text.secondary">
                      Upload both files together. Validated copies reload task discovery and legacy
                      series immediately and survive container recreation. Mounted originals are
                      never overwritten.
                    </Typography>
                    <Alert severity="info">
                      Use sanitized YAML and a consistent SQLite backup. Live databases and WAL/SHM
                      sidecars are not supported. Limits: YAML 1 MiB, SQLite 128 MiB.
                    </Alert>
                    <Stack spacing={0.5}>
                      <Typography component="label" htmlFor="source-yaml">
                        Sanitized configuration (config.yml)
                      </Typography>
                      <input
                        id="source-yaml"
                        type="file"
                        accept=".yml,.yaml"
                        disabled={busy}
                        onChange={(e) => {
                          setYaml(e.target.files?.[0] ?? null);
                          setSuccess(null);
                        }}
                      />
                    </Stack>
                    <Stack spacing={0.5}>
                      <Typography component="label" htmlFor="source-sqlite">
                        Copied database (db-config.sqlite)
                      </Typography>
                      <input
                        id="source-sqlite"
                        type="file"
                        accept=".sqlite,.sqlite3,.db"
                        disabled={busy}
                        onChange={(e) => {
                          setDatabase(e.target.files?.[0] ?? null);
                          setSuccess(null);
                        }}
                      />
                    </Stack>
                    <FormControlLabel
                      control={
                        <Checkbox
                          checked={confirmed}
                          disabled={busy}
                          onChange={(e) => setConfirmed(e.target.checked)}
                        />
                      }
                      label="These are offline copies and the YAML is sanitized. Replace the active managed copies."
                    />
                    <Button
                      type="submit"
                      variant="contained"
                      sx={{ alignSelf: 'flex-start' }}
                      disabled={busy || !confirmed || !yaml || !database}
                    >
                      {busy ? 'Validating copies…' : 'Validate and reload copies'}
                    </Button>
                  </Stack>
                )}
              </>
            )
          )}
          {error && <Alert severity="error">{error}</Alert>}
          {success && <Alert severity="success">{success}</Alert>}
        </Stack>
      </CardContent>
    </Card>
  );
}
