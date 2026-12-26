import { LoadingState, EmptyState } from './Presentation';
import { useEffect, useState } from 'react';
import { MediaThumbnail } from './MediaThumbnail';
import { MetadataMatchDialog } from './MetadataMatchDialog';
import { RefreshMissingMetadata } from './RefreshMissingMetadata';
import { metadataApi } from './metadataApi';
import { artworkStatusLabel } from './artworkPresentation';
import {
  Alert,
  Button,
  Card,
  CardContent,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  List,
  Box,
  CardActionArea,
  ListItemText,
  MenuItem,
  Stack,
  TablePagination,
  TextField,
  Typography,
} from '@mui/material';
import { api, SeriesPageOutOfRangeError, type SeriesSummary } from './api';
import { identifierText } from './releaseIdentifiers';

export default function Series({
  initialId,
  onSelect,
  onClose,
}: { initialId?: string; onSelect?: (id: number | string) => void; onClose?: () => void } = {}) {
  const [metadataKey, setMetadataKey] = useState<string | null>(null);
  const [artworkRevision, setArtworkRevision] = useState(0);
  const [refreshingArtwork, setRefreshingArtwork] = useState(false);
  const [page, setPage] = useState(0);
  const [perPage, setPerPage] = useState(20);
  const [query, setQuery] = useState('');
  const [filter, setFilter] = useState<'all' | 'configured' | 'unconfigured'>('all');
  const [order, setOrder] = useState<'asc' | 'desc'>('asc');
  const [items, setItems] = useState<SeriesSummary[]>([]);
  const [total, setTotal] = useState(0);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [selected, setSelected] = useState<number | string | null>(initialId ?? null);
  useEffect(() => {
    setSelected(initialId ?? null);
  }, [initialId]);
  const closeDetail = () => {
    setSelected(null);
    onClose?.();
  };
  const [detail, setDetail] = useState<SeriesSummary | null>(null);
  const [detailError, setDetailError] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(null);
    api
      .series({ page: page + 1, perPage, query, inConfig: filter, order }, controller.signal)
      .then((result) => {
        if (!controller.signal.aborted) {
          setItems(result.items);
          setTotal(result.total);
          const lastPage = Math.max(0, Math.ceil(result.total / result.perPage) - 1);
          if (page > lastPage) setPage(lastPage);
        }
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        if (err instanceof SeriesPageOutOfRangeError) {
          setTotal(err.total);
          setItems([]);
          setPage(Math.max(0, Math.ceil(err.total / err.perPage) - 1));
        } else setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [page, perPage, query, filter, order, artworkRevision]);

  useEffect(() => {
    if (selected === null) return;
    const controller = new AbortController();
    setDetail(null);
    setDetailError(null);
    api
      .seriesDetail(selected, controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) setDetail(value);
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted)
          setDetailError(err instanceof Error ? err.message : String(err));
      });
    return () => controller.abort();
  }, [selected, artworkRevision]);

  async function refreshArtwork() {
    if (selected === null || refreshingArtwork) return;
    setRefreshingArtwork(true);
    setDetailError(null);
    try {
      if (detail?.metadata?.tmdbId)
        await metadataApi.refresh(detail.metadata.key, detail.metadata.version);
      else await api.invalidateSeriesArtwork(selected);
      setArtworkRevision((value) => value + 1);
    } catch (error) {
      setDetailError((error as Error).message);
    } finally {
      setRefreshingArtwork(false);
    }
  }

  return (
    <Card>
      <CardContent>
        <Stack
          direction="row"
          justifyContent="space-between"
          alignItems="center"
          flexWrap="wrap"
          sx={{ gap: 1, mb: 2 }}
        >
          <Typography variant="h6">Tracked series</Typography>
          <Button href="/settings/history">Advanced history management</Button>
        </Stack>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 2 }}>
          <TextField
            size="small"
            label="Search series"
            value={query}
            onChange={(event) => {
              setQuery(event.target.value);
              setPage(0);
            }}
            fullWidth
          />
          <TextField
            select
            size="small"
            label="Configuration"
            value={filter}
            onChange={(event) => {
              setFilter(event.target.value as typeof filter);
              setPage(0);
            }}
            sx={{ minWidth: 180 }}
          >
            <MenuItem value="all">All</MenuItem>
            <MenuItem value="configured">Configured</MenuItem>
            <MenuItem value="unconfigured">Unconfigured</MenuItem>
          </TextField>
          <TextField
            select
            size="small"
            label="Name order"
            value={order}
            onChange={(event) => {
              setOrder(event.target.value as typeof order);
              setPage(0);
            }}
            sx={{ minWidth: 160 }}
          >
            <MenuItem value="asc">A to Z</MenuItem>
            <MenuItem value="desc">Z to A</MenuItem>
          </TextField>
        </Stack>
        <RefreshMissingMetadata
          keys={items
            .filter(
              (item) =>
                item.metadata &&
                item.metadata.selection !== 'cleared' &&
                !item.metadata.information?.posterUrl,
            )
            .map((item) => item.metadata!.key)}
          onFinished={() => setArtworkRevision((value) => value + 1)}
        />
        {error ? (
          <Alert severity="warning">{error}</Alert>
        ) : loading ? (
          <LoadingState label="Loading series" posters />
        ) : items.length === 0 ? (
          <EmptyState
            title="No matching series."
            description="Try another name or change the configuration filter. Series appear here when discovered by FlexGet."
          />
        ) : (
          <Box
            sx={{
              display: 'grid',
              gridTemplateColumns: {
                xs: 'repeat(2, minmax(0, 1fr))',
                sm: 'repeat(auto-fill, minmax(170px, 1fr))',
              },
              gap: 2,
            }}
          >
            {items.map((series) => (
              <Card key={series.id} data-media-card variant="outlined" sx={{ height: '100%' }}>
                <CardActionArea
                  onClick={() => {
                    if (onSelect) onSelect(series.id);
                    else setSelected(series.id);
                  }}
                  aria-label={`View ${series.name}`}
                  sx={{
                    height: '100%',
                    p: { xs: 1, sm: 1.5 },
                    display: 'flex',
                    flexDirection: 'column',
                    justifyContent: 'flex-start',
                    gap: { xs: 1, sm: 1.5 },
                  }}
                >
                  <MediaThumbnail url={series.artwork_url} name={series.name} size="poster" />
                  <Box sx={{ width: '100%', minWidth: 0 }}>
                    <Typography variant="subtitle2" sx={{ overflowWrap: 'anywhere' }}>
                      {series.name}
                    </Typography>
                    <Typography
                      variant="caption"
                      color="text.secondary"
                      sx={{ overflowWrap: 'anywhere' }}
                    >
                      {series.in_tasks.length
                        ? `Tasks: ${series.in_tasks.join(', ')}`
                        : 'Not configured in any task'}
                    </Typography>
                  </Box>
                </CardActionArea>
              </Card>
            ))}
          </Box>
        )}
        <TablePagination
          component="div"
          count={total}
          page={page}
          rowsPerPage={perPage}
          onPageChange={(_, next) => setPage(next)}
          onRowsPerPageChange={(event) => {
            setPerPage(Number(event.target.value));
            setPage(0);
          }}
          rowsPerPageOptions={[10, 20, 50, 100]}
        />
        <Dialog
          open={selected !== null}
          onClose={closeDetail}
          fullWidth
          maxWidth="md"
          aria-labelledby="series-detail-title"
        >
          <DialogTitle id="series-detail-title">{detail?.name ?? 'Series details'}</DialogTitle>
          <DialogContent>
            {detailError ? (
              <Alert severity="warning">Series details unavailable: {detailError}</Alert>
            ) : !detail ? (
              <LoadingState label="Loading series details" />
            ) : (
              <Stack spacing={2}>
                <Stack direction={{ xs: 'column', sm: 'row' }} spacing={3}>
                  <Box sx={{ width: { xs: 120, sm: 175 }, flexShrink: 0 }}>
                    <MediaThumbnail url={detail.artwork_url} name={detail.name} size="poster" />
                  </Box>
                  <Stack spacing={1.5} sx={{ minWidth: 0 }}>
                    <Typography variant="body2">
                      Artwork: {artworkStatusLabel(detail.artwork_status)}
                    </Typography>
                    {detail.metadata?.information && (
                      <Box>
                        <Typography variant="subtitle1">
                          {detail.metadata.information.title}{' '}
                          {detail.metadata.information.year
                            ? `(${detail.metadata.information.year})`
                            : ''}
                        </Typography>
                        <Typography variant="caption">
                          TMDb TV ID: {detail.metadata.tmdbId} ?{' '}
                          {detail.metadata.selection === 'manual'
                            ? 'Manual match'
                            : 'Verified automatic match'}
                        </Typography>
                        <Typography variant="body2">
                          {detail.metadata.information.overview}
                        </Typography>
                      </Box>
                    )}
                    {detail.history_state && (
                      <Typography variant="body2">
                        History:{' '}
                        {detail.history_state === 'complete'
                          ? 'Imported history available'
                          : detail.history_state === 'initializedempty'
                            ? 'History begins at a confirmed boundary'
                            : detail.history_state.replaceAll('-', ' ')}
                      </Typography>
                    )}
                  </Stack>
                </Stack>
                {!!detail.refusals?.length && (
                  <Alert
                    severity="warning"
                    action={
                      <Button href={`/series/${encodeURIComponent(detail.id)}/history`}>
                        Review history
                      </Button>
                    }
                  >
                    Some history cannot safely be used. Acquisitions remain protected until
                    reviewed.{' '}
                    <Typography variant="caption" component="div">
                      {detail.refusals.map((value) => value.replaceAll('-', ' ')).join(', ')}
                    </Typography>
                  </Alert>
                )}
                {detail.episodes && (
                  <Box>
                    <Typography variant="subtitle1">Known episode history</Typography>
                    {detail.episodes.length ? (
                      <List>
                        {detail.episodes.map((episode, index) => (
                          <ListItemText
                            key={index}
                            primary={identifierText(episode.identifier)}
                            secondary={`${episode.quality || 'Quality unknown'} · proper ${episode.properCount} · ${episode.downloaded === true ? 'Downloaded in imported history' : ['handoff-confirmed', 'handed-off'].includes(episode.state) ? 'Successful torrent client handoff — completion unknown' : episode.state === 'external' ? 'Known external acquisition — completion unknown' : episode.state.replaceAll('-', ' ')}`}
                          />
                        ))}
                      </List>
                    ) : (
                      <Typography color="text.secondary">
                        No recorded episode history. Missing records do not prove an episode was
                        never downloaded.
                      </Typography>
                    )}
                  </Box>
                )}
                {!!detail.seasons?.length && (
                  <Box>
                    <Typography variant="subtitle1">Season history</Typography>
                    {detail.seasons.map((season) => (
                      <Typography key={season.season} variant="body2">
                        Season {season.season}:{' '}
                        {season.packDownloaded
                          ? 'Season pack downloaded in imported history'
                          : 'Season recorded; completion unknown'}
                      </Typography>
                    ))}
                  </Box>
                )}
                <Typography variant="subtitle1">Alternate names</Typography>
                {detail.alternate_names.length ? (
                  <List>
                    {detail.alternate_names.map((name, index) => (
                      <ListItemText key={index} primary={name} />
                    ))}
                  </List>
                ) : (
                  <Typography color="text.secondary">No alternate names.</Typography>
                )}
                <Typography variant="subtitle1">Associated tasks</Typography>
                {detail.in_tasks.length ? (
                  <List>
                    {detail.in_tasks.map((name, index) => (
                      <ListItemText key={index} primary={name} />
                    ))}
                  </List>
                ) : (
                  <Typography color="text.secondary">Not configured in any task.</Typography>
                )}
              </Stack>
            )}
          </DialogContent>
          <DialogActions>
            {detail && typeof detail.id === 'string' && (
              <Button href={`/series/${encodeURIComponent(detail.id)}/history`}>
                History and acquisition protection
              </Button>
            )}
            {detail?.metadata && (
              <Button onClick={() => setMetadataKey(detail.metadata!.key)}>Search TMDb</Button>
            )}
            <Button disabled={refreshingArtwork} onClick={refreshArtwork}>
              Refresh artwork
            </Button>
            <Button onClick={closeDetail}>Close</Button>
          </DialogActions>
        </Dialog>
        <MetadataMatchDialog
          targetKey={metadataKey}
          onClose={() => setMetadataKey(null)}
          onChanged={() => setArtworkRevision((value) => value + 1)}
        />
      </CardContent>
    </Card>
  );
}
