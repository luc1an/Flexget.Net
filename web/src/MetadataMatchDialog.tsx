import { useEffect, useRef, useState } from 'react';
import {
  Alert,
  Box,
  Button,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Divider,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { MediaThumbnail } from './MediaThumbnail';
import {
  metadataApi,
  type Candidates,
  type MetadataAssociation,
  type TmdbMedia,
} from './metadataApi';
import { artworkStatusLabel } from './artworkPresentation';
import { useAppearance } from './Appearance';

function Information({ value }: { value: TmdbMedia }) {
  return (
    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} alignItems="flex-start">
      <MediaThumbnail url={value.posterUrl} name={value.title} size="poster" />
      <Box sx={{ minWidth: 0 }}>
        <Typography variant="subtitle1" sx={{ overflowWrap: 'anywhere' }}>
          {value.title}
          {value.year ? ` (${value.year})` : ''}
        </Typography>
        <Typography variant="caption" display="block">
          TMDb {value.kind === 'tv' ? 'TV' : 'movie'} ID: {value.id}
        </Typography>
        {value.originalTitle && value.originalTitle !== value.title && (
          <Typography variant="body2">Original title: {value.originalTitle}</Typography>
        )}
        <Typography variant="caption" display="block">
          {value.date} {value.language}
        </Typography>
        <Typography variant="body2" sx={{ mt: 1, overflowWrap: 'anywhere' }}>
          {value.overview || 'No overview available.'}
        </Typography>
      </Box>
    </Stack>
  );
}

export function MetadataMatchDialog({
  targetKey,
  onClose,
  onChanged,
}: {
  targetKey: string | null;
  onClose: () => void;
  onChanged?: (value: MetadataAssociation) => void;
}) {
  const { artworkChanged } = useAppearance();
  const currentKey = useRef(targetKey);
  currentKey.current = targetKey;
  const [association, setAssociation] = useState<MetadataAssociation | null>(null);
  const [query, setQuery] = useState(''),
    [candidates, setCandidates] = useState<Candidates | null>(null);
  const [searching, setSearching] = useState(false),
    [busy, setBusy] = useState(false),
    [error, setError] = useState('');
  const [clearConfirm, setClearConfirm] = useState(false);
  useEffect(() => {
    if (!targetKey) return;
    const controller = new AbortController();
    setAssociation(null);
    setCandidates(null);
    setSearching(false);
    setError('');
    setClearConfirm(false);
    setBusy(true);
    metadataApi
      .get(targetKey, controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) {
          setAssociation(value);
          setQuery((value.information?.title ?? value.name).slice(0, 128));
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) setError('Metadata unavailable. Check your session.');
      })
      .finally(() => {
        if (!controller.signal.aborted) setBusy(false);
      });
    return () => controller.abort();
  }, [targetKey]);
  async function search(page = 1) {
    if (!targetKey || busy) return;
    const key = targetKey;
    setBusy(true);
    setError('');
    setSearching(true);
    setClearConfirm(false);
    try {
      const result = await metadataApi.search(key, query, page);
      if (currentKey.current === key) setCandidates(result);
    } catch {
      setError('TMDb search unavailable. Refine the title or try again later.');
    } finally {
      if (currentKey.current === key) setBusy(false);
    }
  }
  async function update(action: 'select' | 'refresh' | 'clear', id?: number) {
    if (!targetKey || !association || busy) return;
    const key = targetKey;
    setBusy(true);
    setError('');
    try {
      const value =
        action === 'select'
          ? await metadataApi.select(targetKey, id!, association.version)
          : action === 'clear'
            ? await metadataApi.clear(targetKey, association.version)
            : await metadataApi.refresh(targetKey, association.version);
      artworkChanged();
      if (currentKey.current !== key) return;
      setAssociation(value);
      setSearching(false);
      setClearConfirm(false);
      onChanged?.(value);
      if (
        value.status === 'provider_error' ||
        value.status === 'timeout' ||
        value.status === 'missing_credentials'
      )
        setError('TMDb is unavailable. Last known information has been retained.');
    } catch (failure) {
      setError((failure as Error).message);
    } finally {
      setBusy(false);
    }
  }
  return (
    <Dialog
      open={targetKey !== null}
      onClose={busy ? undefined : onClose}
      fullWidth
      maxWidth="md"
      aria-labelledby="tmdb-match-title"
    >
      <DialogTitle id="tmdb-match-title">
        TMDb metadata{association ? `: ${association.name}` : ''}
      </DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          <Typography variant="body2">
            Matches affect artwork and information only. RSS decisions and downloads stay unchanged.
          </Typography>
          {error && <Alert severity="warning">{error}</Alert>}
          {busy && <CircularProgress size={24} aria-label="Loading TMDb metadata" />}
          {association && (
            <>
              <Typography variant="body2">
                {association.selection === 'manual'
                  ? 'Manually selected match'
                  : association.selection === 'automatic'
                    ? 'Verified automatic match'
                    : 'No saved match'}{' '}
                · {artworkStatusLabel(association.status)}
              </Typography>
              {!searching && association.information && (
                <Information value={association.information} />
              )}
              {association.selection === 'cleared' && (
                <Alert severity="info">
                  Automatic matching is disabled for this cleared match. Search TMDb to select a new
                  association.
                </Alert>
              )}
              {clearConfirm ? (
                <Alert
                  severity="warning"
                  action={
                    <Button disabled={busy} color="error" onClick={() => update('clear')}>
                      Confirm clear match
                    </Button>
                  }
                >
                  Clear this saved association? Automatic matching will stay disabled until you
                  select a new match.
                  <Button disabled={busy} onClick={() => setClearConfirm(false)}>
                    Keep match
                  </Button>
                </Alert>
              ) : null}
              <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
                <Button disabled={busy} onClick={() => search()}>
                  {association.tmdbId ? 'Change match' : 'Search TMDb'}
                </Button>
                <Button disabled={busy} onClick={() => update('refresh')}>
                  Refresh information
                </Button>
                {association.tmdbId && (
                  <Button color="error" disabled={busy} onClick={() => setClearConfirm(true)}>
                    Clear match
                  </Button>
                )}
              </Stack>
            </>
          )}
          {searching && (
            <>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1}>
                <TextField
                  fullWidth
                  label="TMDb title search"
                  value={query}
                  onChange={(event) => setQuery(event.target.value)}
                  slotProps={{ htmlInput: { maxLength: 128 } }}
                />
                <Button disabled={busy || !query.trim()} onClick={() => search()}>
                  Search
                </Button>
              </Stack>
              {candidates?.status !== 'ok' && candidates && (
                <Alert severity="warning">
                  TMDb search unavailable: {artworkStatusLabel(candidates.status)}
                </Alert>
              )}
              {candidates?.status === 'ok' && candidates.items.length === 0 && (
                <Typography>
                  No candidates found. Try the original title or a more specific name.
                </Typography>
              )}
              {candidates?.items.map((candidate) => (
                <Box key={candidate.id}>
                  <Divider sx={{ mb: 2 }} />
                  <Information value={candidate} />
                  <Button
                    variant="outlined"
                    disabled={busy}
                    onClick={() => update('select', candidate.id)}
                    aria-label={`Select ${candidate.title} ${candidate.year ?? ''} TMDb ${candidate.id}`}
                  >
                    Select this match
                  </Button>
                </Box>
              ))}
              {candidates && (
                <Stack direction="row" spacing={2} alignItems="center">
                  <Button
                    disabled={busy || candidates.page <= 1}
                    onClick={() => search(candidates.page - 1)}
                  >
                    Previous candidates
                  </Button>
                  <Typography variant="caption">
                    Page {candidates.page} of {Math.min(candidates.totalPages, 3) || 1}
                  </Typography>
                  <Button
                    disabled={busy || !candidates.hasMore}
                    onClick={() => search(candidates.page + 1)}
                  >
                    Next candidates
                  </Button>
                </Stack>
              )}
              {candidates && candidates.totalPages > 3 && (
                <Typography variant="caption">
                  Showing at most three pages. Refine your search for other candidates.
                </Typography>
              )}
            </>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button disabled={busy} onClick={onClose}>
          Close metadata
        </Button>
      </DialogActions>
    </Dialog>
  );
}
