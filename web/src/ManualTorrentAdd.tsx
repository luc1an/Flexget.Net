import { useState } from 'react';
import {
  Box,
  Stepper,
  Step,
  StepLabel,
  Alert,
  Button,
  Card,
  CardContent,
  Checkbox,
  CircularProgress,
  FormControlLabel,
  MenuItem,
  Stack,
  TextField,
  ToggleButton,
  ToggleButtonGroup,
  Typography,
} from '@mui/material';
import { SubmissionRows } from './SubmissionRows';
import { type Submission } from './executionApi';
import { manualTorrentApi, type ManualPlan } from './manualTorrentApi';
import { explanationLabel, kindLabel, kinds, type MediaKind } from './torrentTypes';

export type ManualSimulationEntry = {
  simulationId: string;
  entryId: string;
  title: string;
  decision: string;
  reason: string;
};
export default function ManualTorrentAdd({
  onSubmitted,
  simulationEntry,
  onBusyChange,
}: {
  onSubmitted?: () => void;
  simulationEntry?: ManualSimulationEntry;
  onBusyChange?: (busy: boolean) => void;
} = {}) {
  const [source, setSource] = useState<'link' | 'file'>('link');
  const [file, setFile] = useState<File | null>(null);
  const [url, setUrl] = useState(''),
    [plan, setPlan] = useState<ManualPlan | null>(null),
    [result, setResult] = useState<Submission | null>(null),
    [busy, setBusy] = useState(false),
    [confirmed, setConfirmed] = useState(false),
    [error, setError] = useState('');
  function setProcessing(value: boolean) {
    setBusy(value);
    onBusyChange?.(value);
  }
  async function inspect() {
    setProcessing(true);
    setConfirmed(false);
    setPlan(null);
    setResult(null);
    setError('');
    try {
      setPlan(
        source === 'file' && file
          ? await manualTorrentApi.inspectFile(file)
          : simulationEntry
            ? await manualTorrentApi.inspectSimulation(
                simulationEntry.simulationId,
                simulationEntry.entryId,
              )
            : await manualTorrentApi.inspect(url.trim()),
      );
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setProcessing(false);
    }
  }
  async function select(kind: MediaKind) {
    if (!plan) return;
    setProcessing(true);
    setConfirmed(false);
    setError('');
    try {
      setPlan(await manualTorrentApi.select(plan.id, kind));
    } catch (e) {
      setPlan(null);
      setError((e as Error).message);
    } finally {
      setProcessing(false);
    }
  }
  async function submit() {
    if (!plan || !confirmed) return;
    setProcessing(true);
    setError('');
    try {
      setResult(await manualTorrentApi.confirm(plan.id));
      onSubmitted?.();
      setPlan(null);
      setUrl('');
      setFile(null);
      setConfirmed(false);
    } catch (e) {
      setConfirmed(false);
      setError((e as Error).message);
    } finally {
      setProcessing(false);
    }
  }
  return (
    <Card id="manual-add" sx={{ borderTop: 2, borderTopColor: 'primary.main' }}>
      <CardContent>
        <Stack spacing={2}>
          <Typography variant="h6">{simulationEntry ? 'Manual download' : 'Manual Add'}</Typography>
          <Stepper
            activeStep={result ? 3 : plan ? (confirmed ? 2 : 1) : 0}
            alternativeLabel
            sx={{ py: 1 }}
          >
            {[simulationEntry ? 'Inspect torrent' : 'Add torrent', 'Review details', 'Submit'].map(
              (step) => (
                <Step key={step}>
                  <StepLabel>{step}</StepLabel>
                </Step>
              ),
            )}
          </Stepper>
          <Typography variant="body2">
            Inspect a torrent link, magnet or .torrent file, review its category and destination,
            then confirm. Configured RSS task filters are not applied.
          </Typography>
          {simulationEntry ? (
            <Alert severity="info">
              <Typography variant="body2" sx={{ overflowWrap: 'anywhere' }}>
                {simulationEntry.title}
              </Typography>
              <Typography variant="body2">
                Simulation: {simulationEntry.decision}. Reason: {simulationEntry.reason}.
              </Typography>
              This is a manual override of the simulation result. Inspect the torrent, review its
              category and destination, then confirm submission to Transmission.
            </Alert>
          ) : (
            <>
              <ToggleButtonGroup
                value={source}
                exclusive
                disabled={busy}
                size="small"
                aria-label="Torrent input source"
                onChange={(_, value: 'link' | 'file' | null) => {
                  if (!value || value === source) return;
                  setSource(value);
                  setFile(null);
                  setUrl('');
                  setPlan(null);
                  setResult(null);
                  setConfirmed(false);
                  setError('');
                }}
                sx={{ alignSelf: 'flex-start' }}
              >
                <ToggleButton value="link">Link or magnet</ToggleButton>
                <ToggleButton value="file">Torrent file</ToggleButton>
              </ToggleButtonGroup>
              {source === 'file' ? (
                <Stack spacing={1} alignItems="flex-start">
                  <Button component="label" variant="outlined" disabled={busy}>
                    Choose .torrent file
                    <input
                      type="file"
                      accept=".torrent,application/x-bittorrent"
                      aria-label="Torrent file"
                      hidden
                      disabled={busy}
                      onChange={(event) => {
                        const selected = event.target.files?.[0] ?? null;
                        event.target.value = '';
                        if (!selected) return;
                        setPlan(null);
                        setResult(null);
                        setConfirmed(false);
                        setFile(null);
                        setError('');
                        if (!selected.name.toLowerCase().endsWith('.torrent')) {
                          setError('Choose a .torrent file.');
                          return;
                        }
                        if (selected.size === 0) {
                          setError('The torrent file is empty. Choose a valid .torrent file.');
                          return;
                        }
                        if (selected.size > 1048576) {
                          setError('The torrent file must be at most 1 MiB.');
                          return;
                        }
                        setFile(selected);
                      }}
                    />
                  </Button>
                  <Typography
                    variant="body2"
                    color="text.secondary"
                    sx={{ overflowWrap: 'anywhere' }}
                  >
                    {file
                      ? `${file.name} (${Math.max(1, Math.ceil(file.size / 1024))} KiB)`
                      : 'One .torrent file, up to 1 MiB. Upload starts when you choose Inspect torrent.'}
                  </Typography>
                </Stack>
              ) : (
                <TextField
                  label="Torrent URL or magnet URI"
                  placeholder="Paste a torrent URL or magnet link..."
                  fullWidth
                  value={url}
                  disabled={busy}
                  autoComplete="off"
                  onChange={(e) => {
                    setUrl(e.target.value);
                    setPlan(null);
                    setResult(null);
                    setConfirmed(false);
                    setError('');
                  }}
                  slotProps={{ htmlInput: { maxLength: 8192, spellCheck: false } }}
                />
              )}
              {source === 'link' && url.trim().toLowerCase().startsWith('http:') && (
                <Alert severity="warning">
                  This URL uses HTTP. Any tracker passkey will be sent without encryption. Use HTTPS
                  if the tracker supports it.
                </Alert>
              )}
            </>
          )}
          <Button
            variant="contained"
            sx={{ alignSelf: 'flex-start', px: 3 }}
            disabled={busy || (!simulationEntry && (source === 'file' ? !file : !url.trim()))}
            onClick={inspect}
          >
            Inspect torrent
          </Button>
          {busy && <CircularProgress size={24} aria-label="Processing manual torrent" />}
          {error && <Alert severity="error">{error}</Alert>}
          {plan && (
            <Stack
              spacing={2}
              sx={{
                p: { xs: 2, sm: 3 },
                border: 1,
                borderColor: 'divider',
                borderRadius: 2,
                bgcolor: 'background.default',
              }}
            >
              {!plan.enabled && (
                <Alert severity="info">
                  Execution is disabled on this server. Inspection and category selection are
                  available.
                </Alert>
              )}
              <Typography>
                Detected: {kindLabel[plan.classification.kind]} · Confidence:{' '}
                {plan.classification.confidence}
              </Typography>
              <Typography>Title: {plan.classification.title}</Typography>
              {plan.classification.series && (
                <Typography>Series: {plan.classification.series}</Typography>
              )}
              {plan.classification.sequenceNumber !== undefined && (
                <Typography>Number: {plan.classification.sequenceNumber}</Typography>
              )}
              {plan.classification.season !== null && (
                <Typography>
                  Season: {plan.classification.season}
                  {plan.classification.episode !== null
                    ? ` · Episode: ${plan.classification.episode}`
                    : ''}
                </Typography>
              )}
              {plan.classification.year !== null && (
                <Typography>Movie year: {plan.classification.year}</Typography>
              )}
              <Typography>Quality: {plan.classification.quality ?? 'Unknown'}</Typography>
              <Typography variant="body2">
                {explanationLabel[plan.classification.explanation]}
              </Typography>
              {plan.classification.source === 'magnet-display-name' && (
                <Alert severity="warning">
                  Magnet classification is based only on its display name. No torrent filenames have
                  been verified.
                </Alert>
              )}
              {plan.restriction && (
                <Alert severity="error">
                  {plan.restriction === 'manual-add-restricted-by-authority'
                    ? 'This is a preview only. Every manual addition, movies included, is refused while any series is under authority protection.'
                    : `This is a preview only. Submission is refused: ${plan.restriction.replace(/-/g, ' ')}.`}
                </Alert>
              )}
              {plan.requiresCategoryChoice && (
                <Alert severity="warning">Choose a category before submission.</Alert>
              )}
              <TextField
                select
                label="Submission category"
                value={plan.selectedKind ?? ''}
                disabled={busy}
                onChange={(e) => select(e.target.value as MediaKind)}
              >
                <MenuItem value="" disabled>
                  Choose a category
                </MenuItem>
                {kinds.map((kind) => (
                  <MenuItem key={kind} value={kind}>
                    {kindLabel[kind]}
                  </MenuItem>
                ))}
              </TextField>
              <Typography sx={{ overflowWrap: 'anywhere' }}>
                Proposed Transmission destination:{' '}
                {plan.destination ??
                  (plan.requiresCategoryChoice
                    ? 'Choose a category'
                    : 'Not configured on the server')}
              </Typography>
              {!plan.destination && !plan.requiresCategoryChoice && (
                <Alert severity="warning">
                  The selected category needs a destination configured on the server.
                </Alert>
              )}
              <Typography variant="caption">
                The destination is a path on the Transmission server. This inspection expires at{' '}
                {new Date(plan.expiresAt).toLocaleTimeString()}.
              </Typography>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={confirmed}
                    onChange={(e) => setConfirmed(e.target.checked)}
                    disabled={
                      busy ||
                      !plan.enabled ||
                      !!plan.restriction ||
                      !plan.destination ||
                      plan.requiresCategoryChoice
                    }
                  />
                }
                label="I confirm this category and destination and want to submit this torrent."
              />
              <Button
                variant="contained"
                disabled={
                  busy ||
                  !confirmed ||
                  !plan.enabled ||
                  !!plan.restriction ||
                  !plan.destination ||
                  plan.requiresCategoryChoice
                }
                onClick={submit}
              >
                Submit manual torrent
              </Button>
            </Stack>
          )}
          {result && (
            <Box>
              <Alert severity="info" sx={{ mb: 2 }}>
                Submission receipt recorded. Review the outcome below.
              </Alert>
              <SubmissionRows value={result} />
            </Box>
          )}
          <Button href="/history" sx={{ alignSelf: 'flex-start' }}>
            View submission history
          </Button>
        </Stack>
      </CardContent>
    </Card>
  );
}
