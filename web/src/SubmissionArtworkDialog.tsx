import { useState } from 'react';
import {
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import type { Submission, SubmissionEntry } from './executionApi';
import { metadataApi, type MetadataAssociation } from './metadataApi';
import { MetadataMatchDialog } from './MetadataMatchDialog';

const kindOf = (entry: SubmissionEntry): 'tv' | 'movie' =>
  entry.metadataKind ??
  (entry.manual?.selectedKind === 'SeriesEpisode' ||
  entry.manual?.selectedKind === 'SeriesSeasonPack'
    ? 'tv'
    : 'movie');

export function SubmissionArtworkDialog({
  submission,
  onClose,
  onChanged,
}: {
  submission: Submission;
  onClose: () => void;
  onChanged: (entryId: string, value: MetadataAssociation) => void;
}) {
  const [entryId, setEntryId] = useState(submission.entries[0]?.id ?? '');
  const entry = submission.entries.find((item) => item.id === entryId);
  const [kind, setKind] = useState<'tv' | 'movie'>(entry ? kindOf(entry) : 'movie');
  const [targetKey, setTargetKey] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  async function manage() {
    if (!entry || busy) return;
    if (kind === 'movie' && entry.metadata && entry.metadataKind === kind) {
      setTargetKey(entry.metadata.key);
      return;
    }
    setBusy(true);
    setError('');
    try {
      const association = await metadataApi.prepareSubmission(submission.id, entry.id, kind);
      if (!/^[a-f0-9]{64}$/.test(association.key) || association.kind !== kind)
        throw new Error('Invalid artwork association.');
      onChanged(entry.id, association);
      setTargetKey(association.key);
    } catch {
      setError(
        'Artwork could not be opened. Refresh history and check your sign-in session, then retry.',
      );
    } finally {
      setBusy(false);
    }
  }
  return (
    <>
      <Dialog
        open={targetKey === null}
        onClose={busy ? undefined : onClose}
        fullWidth
        maxWidth="sm"
        aria-labelledby="submission-artwork-title"
      >
        <DialogTitle id="submission-artwork-title">Submission artwork</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ pt: 1 }}>
            <Typography variant="body2">
              Choose the release and media type, then search TMDb to select, change, refresh or
              clear its match. TV series matches are shared by matching episodes in submission
              history. Movies and unidentified entries keep separate matches. Execution and
              duplicate protection stay unchanged.
            </Typography>
            {error && <Alert severity="warning">{error}</Alert>}
            <TextField
              select
              label="Submission entry"
              value={entryId}
              disabled={busy}
              onChange={(event) => {
                const next = submission.entries.find((item) => item.id === event.target.value)!;
                setEntryId(next.id);
                setKind(kindOf(next));
                setError('');
              }}
            >
              {submission.entries.map((item) => (
                <MenuItem
                  key={item.id}
                  value={item.id}
                  sx={{ whiteSpace: 'normal', overflowWrap: 'anywhere' }}
                >
                  {item.id}: {item.title}
                </MenuItem>
              ))}
            </TextField>
            <TextField
              select
              label="Artwork media type"
              value={kind}
              disabled={busy}
              onChange={(event) => setKind(event.target.value as 'tv' | 'movie')}
            >
              <MenuItem value="movie">Movie</MenuItem>
              <MenuItem value="tv">TV series</MenuItem>
            </TextField>
            {entry?.metadata && entry.metadataKind !== kind && (
              <Alert severity="info">
                Continuing switches this entry to its {kind === 'tv' ? 'TV series' : 'movie'}{' '}
                artwork association. Its previous match is retained if you switch back.
              </Alert>
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button disabled={busy} onClick={onClose}>
            Close artwork
          </Button>
          <Button disabled={busy || !entry} variant="contained" onClick={manage}>
            {busy ? 'Opening artwork...' : 'Manage TMDb artwork'}
          </Button>
        </DialogActions>
      </Dialog>
      <MetadataMatchDialog
        targetKey={targetKey}
        onClose={() => setTargetKey(null)}
        onChanged={(value) => onChanged(entryId, value)}
      />
    </>
  );
}
