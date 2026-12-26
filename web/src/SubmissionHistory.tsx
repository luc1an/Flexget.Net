import { SubmissionArtworkDialog } from './SubmissionArtworkDialog';
import type { MetadataAssociation } from './metadataApi';
import { MediaSubmissionCard } from './MediaSubmissionCard';
import { LoadingState, EmptyState } from './Presentation';
import {
  Alert,
  Button,
  Card,
  CardContent,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Stack,
  Typography,
  Box,
  MenuItem,
  TextField,
  TablePagination,
} from '@mui/material';
import { useEffect, useRef, useState } from 'react';
import {
  describeDiagnostic,
  executionApi,
  ExecutionResponseError,
  type ContractDiagnostic,
  type Submission,
} from './executionApi';

import { label, submissionActivity } from './submissionPresentation';
import { SubmissionRows } from './SubmissionRows';

/**
 * Where the shown receipts come from (S9.1 Stage 8 final R4):
 * - `loading`: the first reading is in progress; nothing is shown yet.
 * - `complete` / `incomplete`: the latest reading succeeded; incomplete when some receipts it
 *   returned could not be read.
 * - `refreshing`: a new reading is in progress; the receipts shown are of the last one.
 * - `previous`: the latest reading failed; the receipts shown are of an earlier reading.
 * - `unavailable`: no reading has succeeded; nothing is known, which is not an empty history.
 */
export type HistoryStatus =
  | 'loading'
  | 'complete'
  | 'incomplete'
  | 'refreshing'
  | 'previous'
  | 'unavailable';
export type HistoryReadingState = {
  status: HistoryStatus;
  items: Submission[];
  /** When the shown receipts were read; null when nothing was read. */
  readAt: string | null;
};

export function SubmissionHistory({
  recent = false,
  refreshKey = 0,
  onRemoved,
  onReading,
}: {
  recent?: boolean;
  refreshKey?: number;
  onRemoved?: () => void;
  /** The state of the reading after every change; a stable callback. */
  onReading?: (state: HistoryReadingState) => void;
}) {
  const [artworkSubmission, setArtworkSubmission] = useState<Submission | null>(null);
  const artworkDirty = useRef(false);
  function closeArtwork() {
    setArtworkSubmission(null);
    if (artworkDirty.current) {
      artworkDirty.current = false;
      setRevision((value) => value + 1);
    }
  }
  function changeArtwork(entryId: string, value: MetadataAssociation) {
    artworkDirty.current = true;
    const update = (item: Submission): Submission => ({
      ...item,
      entries: item.entries.map((entry) =>
        !(item.id === artworkSubmission?.id && entry.id === entryId) &&
        entry.metadata?.key !== value.key
          ? entry
          : {
              ...entry,
              metadataKind: value.kind,
              metadata: {
                key: value.key,
                tmdbId: value.tmdbId,
                selection: value.selection,
                title: value.information?.title ?? null,
                year: value.information?.year ?? null,
                posterUrl: value.information?.posterUrl ?? null,
              },
            },
      ),
    });
    setItems((items) => items.map(update));
    setArtworkSubmission((item) => (item ? update(item) : null));
    setSelected((item) => (item ? update(item) : null));
  }
  const [removing, setRemoving] = useState<Submission | null>(null);
  const [removalError, setRemovalError] = useState('');
  const [deleting, setDeleting] = useState(false);
  const deletionLock = useRef(false);
  const [query, setQuery] = useState('');
  const [origin, setOrigin] = useState('');
  const [page, setPage] = useState(0);
  const [perPage, setPerPage] = useState(12);
  const [outcome, setOutcome] = useState('');
  const [items, setItems] = useState<Submission[]>([]),
    [selected, setSelected] = useState<Submission | null>(null),
    [error, setError] = useState(''),
    [busy, setBusy] = useState(false),
    [revision, setRevision] = useState(0);
  // The receipts the server returned that could not be read. They are reported, never omitted.
  const [unreadable, setUnreadable] = useState<{
    received: number;
    rejected: ContractDiagnostic[];
  } | null>(null);
  const [loading, setLoading] = useState(false);
  // Whether any reading has succeeded, when the shown receipts were read, and whether the
  // latest reading failed after one did.
  const [readAt, setReadAt] = useState<string | null>(null);
  const [failedSince, setFailedSince] = useState(false);
  // A receipt whose open dialog was closed because the latest reading no longer returns it.
  const [withdrawn, setWithdrawn] = useState('');
  // Only the newest request may change what is shown; an obsolete answer is discarded.
  const sequence = useRef(0);
  const open = useRef<{
    selected: Submission | null;
    artwork: Submission | null;
    removing: Submission | null;
  }>({
    selected: null,
    artwork: null,
    removing: null,
  });
  open.current = { selected, artwork: artworkSubmission, removing };
  useEffect(() => {
    const c = new AbortController();
    const mine = ++sequence.current;
    setBusy(true);
    setLoading(true);
    setError('');
    executionApi
      .history(c.signal)
      .then((v) => {
        if (c.signal.aborted || mine !== sequence.current) return;
        setItems(v.items);
        setUnreadable(v.rejected.length ? { received: v.received, rejected: v.rejected } : null);
        setReadAt(new Date().toISOString());
        setFailedSince(false);
        // A dialog of a receipt the latest reading does not return as readable is closed: no
        // control acts on a receipt that was rejected or is gone.
        const readable = new Set(v.items.map((i) => i.id));
        const rejected = new Set(v.rejected.map((d) => d.execution));
        const gone = [open.current.selected, open.current.artwork, open.current.removing].find(
          (s) => s && !readable.has(s.id),
        );
        if (gone) {
          setWithdrawn(
            rejected.has(gone.id)
              ? `The receipt ${gone.id} could not be read in the latest reading. Its details and actions were closed; nothing was changed.`
              : `The receipt ${gone.id} is no longer in the latest reading. Its details and actions were closed.`,
          );
          if (open.current.selected && !readable.has(open.current.selected.id)) setSelected(null);
          if (open.current.artwork && !readable.has(open.current.artwork.id))
            setArtworkSubmission(null);
          if (open.current.removing && !readable.has(open.current.removing.id)) setRemoving(null);
        }
      })
      .catch((e: unknown) => {
        if (c.signal.aborted || mine !== sequence.current) return;
        setFailedSince(true);
        setError(
          'Submission history unavailable. ' +
            (e instanceof ExecutionResponseError ? e.message : 'The request failed.'),
        );
      })
      .finally(() => {
        if (c.signal.aborted || mine !== sequence.current) return;
        setBusy(false);
        setLoading(false);
      });
    return () => c.abort();
  }, [revision, refreshKey]);
  const status: HistoryStatus = loading
    ? readAt
      ? 'refreshing'
      : 'loading'
    : failedSince
      ? readAt
        ? 'previous'
        : 'unavailable'
      : unreadable
        ? 'incomplete'
        : 'complete';
  // Receipts that are not of the latest successful reading are shown, never acted on.
  const stale = status === 'previous' || status === 'refreshing';
  useEffect(() => {
    onReading?.({ status, items, readAt });
  }, [onReading, status, items, readAt]);
  async function reconcile() {
    if (!selected) return;
    setBusy(true);
    setError('');
    try {
      setSelected(await executionApi.reconcile(selected.id));
      setRevision((v) => v + 1);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  async function remove() {
    if (!removing || deletionLock.current) return;
    deletionLock.current = true;
    setRemovalError('');
    setDeleting(true);
    setError('');
    try {
      await executionApi.remove(removing.id);
      if (selected?.id === removing.id) setSelected(null);
      setItems((values) => values.filter((value) => value.id !== removing.id));
      // The removed receipt is no longer received; the refresh that follows states it again.
      setUnreadable((u) => (u ? { ...u, received: Math.max(0, u.received - 1) } : u));
      setRemoving(null);
      onRemoved?.();
      setRevision((value) => value + 1);
    } catch (e) {
      setRemovalError((e as Error).message);
      setRevision((value) => value + 1);
      setRemoving(null);
    } finally {
      deletionLock.current = false;
      setDeleting(false);
    }
  }
  // Only submission activity is shown; the receipts themselves stay complete (M1).
  const activity = items.map(submissionActivity).filter((s): s is Submission => s !== null);
  const filteredItems = [...activity]
    .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt) || a.id.localeCompare(b.id))
    .filter(
      (item) =>
        (!origin || (item.origin ?? 'task') === origin) &&
        (!outcome || item.status === outcome) &&
        `${item.task} ${item.entries.map((entry) => entry.title).join(' ')}`
          .toLowerCase()
          .includes(query.trim().toLowerCase()),
    );
  const safePage = Math.min(page, Math.max(0, Math.ceil(filteredItems.length / perPage) - 1));
  return (
    <Card>
      <CardContent>
        <Stack spacing={2}>
          <Stack direction="row" justifyContent="space-between" alignItems="center" spacing={2}>
            <Box>
              <Typography variant="h6">
                {recent ? 'Recent submissions' : 'Transmission submission history'}
              </Typography>
              <Typography variant="body2" color="text.secondary" sx={{ mt: 0.5 }}>
                {recent
                  ? 'Recorded torrent client handoffs and unresolved outcomes. Download completion is not tracked.'
                  : 'Submission activity of the latest 50 runs: submissions, duplicates reported by Transmission, failed attempts and unresolved outcomes. Candidates that were not submitted are in the execution history. Download progress is not tracked here.'}
              </Typography>
            </Box>
            <Button disabled={busy} onClick={() => setRevision((v) => v + 1)}>
              Refresh submissions
            </Button>
          </Stack>
          {!recent && (
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
              <TextField
                label="Search submissions"
                value={query}
                onChange={(e) => {
                  setQuery(e.target.value);
                  setPage(0);
                }}
                sx={{ flex: 1 }}
              />
              <TextField
                select
                label="Source"
                value={origin}
                onChange={(e) => {
                  setOrigin(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 140 }}
              >
                <MenuItem value="">All sources</MenuItem>
                <MenuItem value="manual">Manual</MenuItem>
                <MenuItem value="task">Task</MenuItem>
              </TextField>
              <TextField
                select
                label="Result"
                value={outcome}
                onChange={(e) => {
                  setOutcome(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 170 }}
              >
                <MenuItem value="">All results</MenuItem>
                {Array.from(new Set(activity.map((item) => item.status))).map((value) => (
                  <MenuItem key={value} value={value}>
                    {label(value)}
                  </MenuItem>
                ))}
              </TextField>
            </Stack>
          )}
          {(removalError || error) && <Alert severity="error">{removalError || error}</Alert>}
          {withdrawn && (
            <Alert severity="info" onClose={() => setWithdrawn('')}>
              {withdrawn}
            </Alert>
          )}
          {busy && <LoadingState label="Loading submissions" />}
          {status === 'previous' && readAt && (
            <Alert severity="warning" role="status" aria-label="Previous submission reading">
              The latest reading failed. The receipts below are from the previous reading at{' '}
              {new Date(readAt).toLocaleString()}: their recorded status is as it was then, and
              their current state is not verified. They cannot be changed until the history is read
              again.
            </Alert>
          )}
          {unreadable && (
            <Alert severity="warning" role="status" aria-label="Submission history is incomplete">
              <Typography variant="body2" sx={{ fontWeight: 600 }}>
                Submission history is incomplete.
              </Typography>
              <Typography variant="body2">
                Received {unreadable.received} receipts: {items.length} readable,{' '}
                {unreadable.rejected.length} could not be read. An unreadable receipt is not
                evidence that no submission occurred. Unreadable receipts are not shown and cannot
                be changed here.
              </Typography>
              <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5 }}>
                {unreadable.rejected.map((d, index) => (
                  <li key={index}>
                    <Typography variant="body2" sx={{ overflowWrap: 'anywhere' }}>
                      {describeDiagnostic(d)}
                    </Typography>
                  </li>
                ))}
              </Box>
            </Alert>
          )}
          {!busy && !error && !unreadable && activity.length === 0 && (
            <Box sx={{ py: 4, textAlign: 'center' }}>
              <EmptyState
                title="No submissions recorded."
                description="Submitted torrents will appear here with their recorded outcome."
              />
              <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>
                Your first submission will appear here after you add a torrent.
              </Typography>
            </Box>
          )}
          {activity.length > 0 && (
            <Box
              role="region"
              aria-label="Submission history"
              sx={{
                display: 'grid',
                gridTemplateColumns: recent
                  ? { xs: '1fr', sm: 'repeat(auto-fit, minmax(230px, 1fr))' }
                  : { xs: '1fr', lg: 'repeat(2, minmax(0, 1fr))' },
                gap: 2,
              }}
            >
              {filteredItems
                .slice(recent ? 0 : safePage * perPage, recent ? 5 : (safePage + 1) * perPage)
                .map((item) => (
                  <MediaSubmissionCard
                    compact={recent}
                    key={item.id}
                    submission={item}
                    onView={() => setSelected(item)}
                    onRemove={() => setRemoving(item)}
                    onArtwork={() => setArtworkSubmission(item)}
                    busy={busy || deleting || stale}
                  />
                ))}
            </Box>
          )}
          {!recent && filteredItems.length > 0 && (
            <TablePagination
              component="div"
              count={filteredItems.length}
              page={safePage}
              rowsPerPage={perPage}
              rowsPerPageOptions={[12, 24, 50]}
              onPageChange={(_, value) => setPage(value)}
              onRowsPerPageChange={(e) => {
                setPerPage(Number(e.target.value));
                setPage(0);
              }}
            />
          )}
          {!recent && activity.length > 0 && filteredItems.length === 0 && (
            <EmptyState
              title="No submissions match these filters."
              description="Try a different title, source or outcome."
            />
          )}
          {recent && (
            <Button href="/history" sx={{ alignSelf: 'flex-start' }}>
              View all activity
            </Button>
          )}
        </Stack>
      </CardContent>
      {artworkSubmission && (
        <SubmissionArtworkDialog
          key={artworkSubmission.id}
          submission={artworkSubmission}
          onClose={closeArtwork}
          onChanged={changeArtwork}
        />
      )}
      <Dialog
        open={removing !== null}
        onClose={deleting ? undefined : () => setRemoving(null)}
        aria-labelledby="remove-history-title"
      >
        <DialogTitle id="remove-history-title">Remove submission history record?</DialogTitle>
        <DialogContent>
          <Typography sx={{ overflowWrap: 'anywhere' }}>
            {removing?.entries[0]?.title ?? removing?.task}
          </Typography>
          <Typography variant="caption" display="block">
            {removing?.id} ? {removing?.startedAt}
          </Typography>
          <Typography sx={{ mt: 2 }}>
            This permanently deletes the application's history record. The torrent and downloaded
            files in Transmission remain untouched. Durable safety receipts and duplicate protection
            remain.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button disabled={deleting} onClick={() => setRemoving(null)}>
            Cancel
          </Button>
          <Button color="error" disabled={deleting} onClick={remove}>
            Remove permanently
          </Button>
        </DialogActions>
      </Dialog>
      <Dialog
        open={selected !== null}
        onClose={busy ? undefined : () => setSelected(null)}
        fullWidth
        maxWidth="lg"
        aria-labelledby="submission-details-title"
      >
        <DialogTitle id="submission-details-title">Submission details</DialogTitle>
        <DialogContent>
          {selected && <SubmissionRows value={selected} />}
          {selected?.status === 'reconciliation-required' && (
            <Alert severity="warning">
              A submission outcome is uncertain. Check Transmission by hash before taking further
              action. Reconciliation never resubmits a torrent.
            </Alert>
          )}
          {(removalError || error) && <Alert severity="error">{removalError || error}</Alert>}
        </DialogContent>
        <DialogActions>
          {selected && (
            <Button
              disabled={busy || stale}
              onClick={() => {
                setArtworkSubmission(selected);
                setSelected(null);
              }}
            >
              Change artwork
            </Button>
          )}
          {selected?.status === 'reconciliation-required' && (
            <Button disabled={busy || stale} onClick={reconcile}>
              Reconcile with Transmission
            </Button>
          )}
          <Button disabled={busy} onClick={() => setSelected(null)}>
            Close
          </Button>
        </DialogActions>
      </Dialog>
    </Card>
  );
}
