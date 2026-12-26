import { useEffect, useRef, useState } from 'react';
import { Alert, Button, LinearProgress, Stack, Typography } from '@mui/material';
import { metadataApi, type MetadataAssociation, type BulkMetadataResult } from './metadataApi';

export function RefreshMissingMetadata({
  keys,
  onFinished,
}: {
  keys: string[];
  onFinished: (updated?: MetadataAssociation[]) => void;
}) {
  const [progress, setProgress] = useState<number | null>(null),
    [summary, setSummary] = useState<BulkMetadataResult | null>(null),
    [error, setError] = useState('');
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  async function refresh() {
    if (active.current) return;
    const controller = new AbortController();
    active.current = controller;
    const selected = [...new Set(keys)].slice(0, 100);
    setProgress(0);
    setSummary(null);
    setError('');
    const result: BulkMetadataResult = { total: 0, updated: 0, failed: 0, skipped: 0, results: [] };
    try {
      for (let offset = 0; offset < selected.length; offset += 5) {
        const batch = await metadataApi.refreshMissing(
          selected.slice(offset, offset + 5),
          controller.signal,
        );
        result.total += batch.total;
        result.updated += batch.updated;
        result.failed += batch.failed;
        result.skipped += batch.skipped;
        result.results.push(...batch.results);
        setProgress((Math.min(offset + 5, selected.length) / selected.length) * 100);
      }
      setSummary(result);
    } catch {
      setError(
        controller.signal.aborted
          ? 'Metadata refresh cancelled. Completed updates were kept.'
          : 'Some metadata could not be refreshed. Completed updates were kept.',
      );
    } finally {
      active.current = null;
      setProgress(null);
      onFinished(result.results.flatMap((item) => (item.metadata ? [item.metadata] : [])));
    }
  }
  return (
    <Stack spacing={1}>
      <Stack direction="row" spacing={1}>
        <Button disabled={progress !== null || keys.length === 0} onClick={refresh}>
          Refresh missing information
        </Button>
        {progress !== null && (
          <Button onClick={() => active.current?.abort()}>Cancel refresh</Button>
        )}
      </Stack>
      {progress !== null && (
        <>
          <LinearProgress
            variant="determinate"
            value={progress}
            aria-label="Metadata refresh progress"
          />
          <Typography variant="caption">
            Refreshing metadata on this page: {Math.round(progress)}%
          </Typography>
        </>
      )}
      {summary && (
        <Alert severity={summary.failed ? 'warning' : 'success'}>
          {summary.updated} updated · {summary.skipped} skipped · {summary.failed} unavailable
        </Alert>
      )}
      {error && <Alert severity="warning">{error}</Alert>}
    </Stack>
  );
}
