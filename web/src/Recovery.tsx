import {
  Alert,
  Button,
  Checkbox,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  FormControlLabel,
  MenuItem,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  TextField,
  Typography,
} from '@mui/material';
import { useCallback, useEffect, useState } from 'react';
import {
  nativeHistoryApi,
  type Conflict,
  type Conflicts,
  type Disposition,
  type RetiredGeneration,
} from './nativeHistoryApi';
import { identifierText } from './releaseIdentifiers';

export const sentence = (code: string) => code.replaceAll('-', ' ');
/** Decisions that release a reservation, make a handoff or archive history. */
const consequential = ['happened', 'not-happened', 'accept-new-generation'];

type Scope = {
  ownerSeries: number;
  seriesBecomingPending: number;
  tables: { name: string; rows: number }[];
  currentFingerprints: string[];
  proposedFingerprint: string | null;
};

const scopeOf = (conflict: Conflict): Scope | null =>
  conflict.type === 'source-generation'
    ? ((conflict.evidence as { scope?: Scope }).scope ?? null)
    : null;

/** What accepting a new source generation reaches: the whole library, said before the raw evidence. */
function RetirementScope({ scope }: { scope: Scope }) {
  return (
    <Alert severity="warning" aria-label="Scope of accepting a new generation">
      <Typography variant="subtitle2">
        Accepting a new generation affects your entire imported library, not one series.
      </Typography>
      <ul>
        <li>
          {scope.seriesBecomingPending} of {scope.ownerSeries} series will become pending.
        </li>
        <li>
          Archived: {scope.tables.reduce((sum, t) => sum + t.rows, 0)} stored rows (
          {scope.tables.map((t) => `${sentence(t.name.replaceAll('_', '-'))} ${t.rows}`).join(', ')}
          ).
        </li>
        <li>Imported from: {scope.currentFingerprints.join(', ') || 'not recorded'}</li>
        <li>Current library file: {scope.proposedFingerprint ?? 'unreadable'}</li>
        <li>No series can be assessed as prepared until you import the library again.</li>
        <li>An ordinary decision cannot reverse this.</li>
      </ul>
    </Alert>
  );
}

function Decide({
  conflict,
  onClose,
  onDone,
}: {
  conflict: Conflict;
  onClose: () => void;
  onDone: () => void;
}) {
  const [disposition, setDisposition] = useState('');
  const [reason, setReason] = useState('');
  const [series, setSeries] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  // One identity for this review: pressing again repeats nothing.
  const [requestId] = useState(() => crypto.randomUUID());
  const option = conflict.options.find((o) => o.disposition === disposition);
  const scope = scopeOf(conflict);
  async function submit() {
    setBusy(true);
    setError('');
    try {
      await nativeHistoryApi.decide({
        key: conflict.key,
        revision: conflict.revision,
        disposition,
        reason: reason.trim(),
        requestId: `${requestId}`,
        confirm: true,
        ...(disposition === 'attributed' ? { series: series.trim() } : {}),
        ...(conflict.resolved && conflict.disposition
          ? { supersedes: conflict.disposition.id }
          : {}),
      });
      onDone();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  return (
    <Dialog open fullWidth maxWidth="md" onClose={busy ? undefined : onClose}>
      <DialogTitle>
        {sentence(conflict.type)}
        {conflict.seriesName ? ` · ${conflict.seriesName}` : ''}
        {conflict.episode ? ` ${identifierText(conflict.episode)}` : ''}
      </DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          {error && <Alert severity="error">{error}</Alert>}
          {scope && <RetirementScope scope={scope} />}
          <Typography variant="subtitle2">Evidence</Typography>
          <Typography
            component="pre"
            variant="caption"
            sx={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', m: 0 }}
          >
            {JSON.stringify(conflict.evidence, null, 2)}
          </Typography>
          <Typography variant="body2">Also: {sentence(conflict.procedure)}.</Typography>
          {conflict.options.length === 0 ? (
            <Alert severity="info">No decision can resolve this conflict.</Alert>
          ) : (
            <>
              <TextField
                select
                size="small"
                label="Decision"
                value={disposition}
                onChange={(e) => {
                  setDisposition(e.target.value);
                  setConfirmed(false);
                }}
              >
                {conflict.options.map((o) => (
                  <MenuItem key={o.disposition} value={o.disposition}>
                    {sentence(o.disposition)}
                  </MenuItem>
                ))}
              </TextField>
              {option && (
                <Alert severity={consequential.includes(disposition) ? 'warning' : 'info'}>
                  Consequences:{' '}
                  {option.consequences
                    .map(sentence)
                    .join('; ')
                    .replace('submissions reservation', 'submission’s reservation')}
                  .
                </Alert>
              )}
              {disposition === 'attributed' && (
                <TextField
                  size="small"
                  label="Native series id"
                  value={series}
                  onChange={(e) => setSeries(e.target.value)}
                />
              )}
              <TextField
                size="small"
                label="Reason"
                value={reason}
                inputProps={{ maxLength: 512 }}
                onChange={(e) => setReason(e.target.value)}
              />
              <FormControlLabel
                control={
                  <Checkbox checked={confirmed} onChange={(e) => setConfirmed(e.target.checked)} />
                }
                label={
                  disposition === 'accept-new-generation' && scope
                    ? `I reviewed this evidence and confirm archiving the history of all ${scope.ownerSeries} series.`
                    : 'I reviewed this evidence and confirm this decision.'
                }
              />
            </>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        {conflict.options.length > 0 && (
          <Button
            variant="contained"
            disabled={
              busy ||
              !disposition ||
              !reason.trim() ||
              !confirmed ||
              (disposition === 'attributed' && !series.trim())
            }
            onClick={submit}
          >
            Record decision
          </Button>
        )}
        <Button disabled={busy} onClick={onClose}>
          Close
        </Button>
      </DialogActions>
    </Dialog>
  );
}

export function RecoveryPanel() {
  const [conflicts, setConflicts] = useState<Conflicts | null>(null);
  const [dispositions, setDispositions] = useState<Disposition[]>([]);
  const [generations, setGenerations] = useState<RetiredGeneration[]>([]);
  const [selected, setSelected] = useState<Conflict | null>(null);
  const [error, setError] = useState('');
  const load = useCallback(async (signal?: AbortSignal) => {
    setError('');
    try {
      const found = await nativeHistoryApi.conflicts(signal);
      const recorded = await nativeHistoryApi.dispositions(signal);
      const retired = await nativeHistoryApi.generations(signal);
      if (signal?.aborted) return;
      setGenerations(retired);
      setConflicts(found);
      setDispositions(recorded);
    } catch {
      if (!signal?.aborted)
        setError('Conflicts are not available. They need a listed recovery operator.');
    }
  }, []);
  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);
  return (
    <Stack spacing={2}>
      <Alert severity="info">
        Native history decides nothing yet. A decision here is recorded permanently; only one about
        an uncertain submission changes what ordinary runs may submit.
      </Alert>
      {error && <Alert severity="error">{error}</Alert>}
      <Button onClick={() => load()} sx={{ alignSelf: 'flex-start' }}>
        Refresh
      </Button>
      {conflicts && (
        <>
          <Typography>
            {conflicts.unresolved} unresolved of {conflicts.total} conflicts
            {conflicts.total > conflicts.items.length ? ` (first ${conflicts.items.length})` : ''}
          </Typography>
          <TableContainer>
            <Table size="small" aria-label="Conflicts">
              <TableHead>
                <TableRow>
                  {['Conflict', 'Series', 'State', 'Remedy', ''].map((h) => (
                    <TableCell key={h}>{h}</TableCell>
                  ))}
                </TableRow>
              </TableHead>
              <TableBody>
                {conflicts.items.map((c) => (
                  <TableRow key={c.key}>
                    <TableCell>{sentence(c.type)}</TableCell>
                    <TableCell>
                      {c.seriesName ?? 'Every series'} {c.episode ? identifierText(c.episode) : ''}
                    </TableCell>
                    <TableCell>
                      <Chip
                        size="small"
                        label={c.resolved ? 'decided' : c.stale ? 'decision stale' : 'unresolved'}
                        color={c.resolved ? 'success' : 'warning'}
                      />
                    </TableCell>
                    <TableCell>{sentence(c.procedure)}</TableCell>
                    <TableCell>
                      <Button onClick={() => setSelected(c)}>Inspect</Button>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
        </>
      )}
      {dispositions.length > 0 && (
        <TableContainer>
          <Typography variant="subtitle2">Recorded decisions</Typography>
          <Table size="small" aria-label="Recorded decisions">
            <TableHead>
              <TableRow>
                {['Recorded', 'Conflict', 'Decision', 'Reason', 'State'].map((h) => (
                  <TableCell key={h}>{h}</TableCell>
                ))}
              </TableRow>
            </TableHead>
            <TableBody>
              {dispositions.map((d) => (
                <TableRow key={d.id}>
                  <TableCell>{new Date(d.created).toLocaleString()}</TableCell>
                  <TableCell>{sentence(d.type)}</TableCell>
                  <TableCell>
                    {sentence(d.disposition)}
                    {d.superseded ? ' (superseded)' : ''}
                  </TableCell>
                  <TableCell>{d.reason}</TableCell>
                  <TableCell>
                    {d.state !== 'pending-projection' ? (
                      sentence(d.state)
                    ) : (
                      <Button
                        onClick={async () => {
                          try {
                            await nativeHistoryApi.apply(d.id);
                            await load();
                          } catch (e) {
                            setError((e as Error).message);
                          }
                        }}
                      >
                        Pending: apply
                      </Button>
                    )}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableContainer>
      )}
      {generations.length > 0 && (
        <TableContainer>
          <Typography variant="subtitle2">Retired source generations (read only)</Typography>
          <Table size="small" aria-label="Retired source generations">
            <TableHead>
              <TableRow>
                {['Retired', 'Generation', 'Series', 'Archived rows', 'Integrity'].map((h) => (
                  <TableCell key={h}>{h}</TableCell>
                ))}
              </TableRow>
            </TableHead>
            <TableBody>
              {generations.map((g) => (
                <TableRow key={g.generationId}>
                  <TableCell>{new Date(g.retiredAt).toLocaleString()}</TableCell>
                  <TableCell sx={{ overflowWrap: 'anywhere' }}>{g.generationId}</TableCell>
                  <TableCell>{g.affectedSeries ?? 'unknown'}</TableCell>
                  <TableCell>{g.tables.map((t) => `${t.name}: ${t.rows}`).join(', ')}</TableCell>
                  <TableCell>
                    {sentence(g.integrity)}
                    {g.matchesReview === false ? ', differs from what was reviewed' : ''}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableContainer>
      )}
      {selected && (
        <Decide
          conflict={selected}
          onClose={() => setSelected(null)}
          onDone={() => {
            setSelected(null);
            void load();
          }}
        />
      )}
    </Stack>
  );
}
