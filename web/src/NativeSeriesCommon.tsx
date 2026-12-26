import { Alert, Box, Button, Chip, Stack, Tooltip, Typography } from '@mui/material';
import { useCallback, useRef, useState, type ReactNode } from 'react';
import { NativeApiError, failureMessage } from './nativeSeriesApi';
import type { Label } from './nativeSeriesPresentation';

/** A backend value with its exact meaning; an unrecognized value is marked, never green. */
export function StatusChip({ value, size = 'small' }: { value: Label; size?: 'small' | 'medium' }) {
  const chip = (
    <Chip
      size={size}
      variant={value.tone === 'default' ? 'outlined' : 'filled'}
      color={value.tone === 'default' ? 'default' : value.tone}
      label={value.label}
      sx={{
        maxWidth: '100%',
        height: 'auto',
        '& .MuiChip-label': { whiteSpace: 'normal', py: 0.25 },
      }}
    />
  );
  return value.description ? <Tooltip title={value.description}>{chip}</Tooltip> : chip;
}

export function asFailure(e: unknown): NativeApiError {
  return e instanceof NativeApiError ? e : new NativeApiError('contract', '', null);
}

/** Authentication, authorization, contract, unavailable and refused are told apart. */
const changedInputs: Record<string, string> = {
  configuration: 'the configuration',
  'python-source': 'the Python source',
  'native-evidence': 'the native evidence',
  'historical-references': 'a historical reference',
  'store-identity': 'the store identity',
  'content-read-during-change': 'a file read while it was changing',
  'reference-read-during-change': 'a reference assessed while its evidence was changing',
};
/** An input named by a consistency refusal; an unrecognized name is said so, never hidden. */
export const changedInputLabel = (name: string) =>
  Object.hasOwn(changedInputs, name) ? changedInputs[name] : `an unrecognized input (${name})`;

export function FailureAlert({ error, onRetry }: { error: NativeApiError; onRetry?: () => void }) {
  const severity =
    error.kind === 'unavailable' || error.kind === 'limit' || error.kind === 'concurrent'
      ? 'warning'
      : error.kind === 'cancelled'
        ? 'info'
        : 'error';
  const title: Record<string, string> = {
    authentication: 'Not signed in',
    authorization: 'Not authorized',
    contract: 'Unexpected answer',
    unavailable: 'Evidence unavailable',
    network: 'No connection',
    refused: 'Refused by the server',
    stale: 'Preview no longer current',
    concurrent: 'Changed meanwhile',
    limit: 'Resource limit',
    cancelled: 'Cancelled',
    'not-found': 'Not found',
    'invalid-input': 'Input not accepted',
    'outcome-unknown': 'Outcome unknown',
  };
  return (
    <Alert
      severity={severity}
      action={
        onRetry && error.kind !== 'authorization' ? (
          <Button color="inherit" size="small" onClick={onRetry}>
            Read again
          </Button>
        ) : undefined
      }
    >
      <strong>{title[error.kind] ?? 'Refused'}.</strong> {failureMessage(error.kind, error.code)}
      {error.changed.length > 0 && (
        <Typography variant="body2" sx={{ mt: 0.5 }}>
          Changed while it was read: {error.changed.map(changedInputLabel).join(', ')}.
        </Typography>
      )}
      {error.code && (
        <Typography variant="caption" display="block">
          Reason code: {error.code}
        </Typography>
      )}
    </Alert>
  );
}

/** Large collections are disclosed a page at a time, never rendered whole. */
export function Bounded<T>({
  items,
  render,
  empty,
  label,
  size = 10,
}: {
  items: T[];
  render: (item: T, index: number) => ReactNode;
  empty: string;
  label: string;
  size?: number;
}) {
  const [page, setPage] = useState(0);
  if (items.length === 0)
    return (
      <Typography variant="body2" color="text.secondary">
        {empty}
      </Typography>
    );
  const pages = Math.ceil(items.length / size);
  const current = Math.min(page, pages - 1);
  return (
    <Box>
      {items.slice(current * size, current * size + size).map(render)}
      {pages > 1 && (
        <Stack direction="row" spacing={1} alignItems="center" sx={{ mt: 1 }}>
          <Button size="small" disabled={current === 0} onClick={() => setPage(current - 1)}>
            Previous
          </Button>
          <Typography variant="caption" aria-live="polite">
            {label} {current * size + 1} to {Math.min(items.length, current * size + size)} of{' '}
            {items.length}
          </Typography>
          <Button size="small" disabled={current >= pages - 1} onClick={() => setPage(current + 1)}>
            Next
          </Button>
        </Stack>
      )}
    </Box>
  );
}

/**
 * One confirmation at a time. A second click while a request is active does nothing. An
 * unknown outcome is kept until the operator reads the authoritative state again; nothing is
 * retried automatically and no confirmation is repeated with newer evidence.
 */
export function useConfirmation() {
  const active = useRef(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<NativeApiError | null>(null);
  const [uncertain, setUncertain] = useState(false);
  /** Null when a request is already active (nothing was sent). */
  const run = useCallback(
    async <T,>(
      work: () => Promise<T>,
    ): Promise<
      { value: T; error?: undefined } | { value?: undefined; error: NativeApiError } | null
    > => {
      if (active.current) return null;
      active.current = true;
      setBusy(true);
      setError(null);
      try {
        return { value: await work() };
      } catch (e) {
        const failure = asFailure(e);
        if (failure.kind === 'outcome-unknown') setUncertain(true);
        setError(failure);
        return { error: failure };
      } finally {
        active.current = false;
        setBusy(false);
      }
    },
    [],
  );
  const settle = useCallback(() => {
    setUncertain(false);
    setError(null);
  }, []);
  return { busy, error, uncertain, run, settle, setError };
}

/** Shown after an unknown outcome: the only way on is to read the current state. */
export function UncertainOutcome({ onRefresh }: { onRefresh: () => void }) {
  return (
    <Alert
      severity="warning"
      action={
        <Button color="inherit" size="small" onClick={onRefresh}>
          Read the current state
        </Button>
      }
    >
      The request may or may not have been recorded. Do not assume nothing happened. Read the
      current state first; any further confirmation needs a new preview.
    </Alert>
  );
}

export function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <Box component="section" aria-label={title} sx={{ mb: 3 }}>
      <Typography variant="subtitle1" component="h3" sx={{ fontWeight: 600, mb: 1 }}>
        {title}
      </Typography>
      {children}
    </Box>
  );
}

export function Field({ name, children }: { name: string; children: ReactNode }) {
  return (
    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={{ xs: 0, sm: 1 }} sx={{ py: 0.25 }}>
      <Typography variant="body2" color="text.secondary" sx={{ minWidth: 200 }}>
        {name}
      </Typography>
      <Box sx={{ minWidth: 0, overflowWrap: 'anywhere' }}>{children}</Box>
    </Stack>
  );
}
