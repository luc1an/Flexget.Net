import { Fragment, useCallback, useEffect, useId, useMemo, useState } from 'react';
import { imdbDiagnostic, imdbDiagnostics } from './imdbDiagnostics';
import {
  Alert,
  Box,
  Button,
  Chip,
  Collapse,
  IconButton,
  InputAdornment,
  MenuItem,
  Paper,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TablePagination,
  TableRow,
  TextField,
  Tooltip,
  Typography,
} from '@mui/material';
import ExpandMoreIcon from '@mui/icons-material/ExpandMore';
import ExpandLessIcon from '@mui/icons-material/ExpandLess';
import SearchIcon from '@mui/icons-material/Search';
import { MetadataMatchDialog } from './MetadataMatchDialog';
import { RefreshMissingMetadata } from './RefreshMissingMetadata';
import type { MetadataAssociation } from './metadataApi';
import { MediaThumbnail } from './MediaThumbnail';
import { artworkStatusLabel } from './artworkPresentation';
import type { SimulationEntry, SimulationResult } from './simulationApi';
import { orderingModeDescription, orderingModeLabel } from './ordering';
import { type ManualSimulationEntry } from './ManualTorrentAdd';
import { ManualTorrentDialog } from './ManualTorrentDialog';
import { identifierText } from './releaseIdentifiers';

const decisionColor = {
  accepted: 'success',
  rejected: 'error',
  undecided: 'warning',
  skipped: 'default',
} as const;
const displayDecisions = ['accepted', 'rejected', 'undecided', 'skipped'] as const;
// Presentation only: unmatched entries retain FlexGet's neutral undecided state.
const displayDecision = (entry: SimulationEntry) =>
  entry.decision === 'undecided' && entry.subscription === 'unmatched' ? 'skipped' : entry.decision;
const decisionLabel = (entry: SimulationEntry) =>
  displayDecision(entry) === 'skipped' ? 'Skipped — not subscribed' : label(entry.decision);
const reasons: Record<string, string> = {
  ImdbWatchlistMatch: 'Movie is on your IMDb watchlist',
  ImdbWatchlistRejected: 'Rejected by IMDb watchlist rule',
  'imdb-watchlist-no-match': 'Movie is not on your IMDb watchlist',
  'imdb-watchlist-id-missing': 'Cannot match watchlist without an IMDb ID',
  // The IMDb list outcomes, with what the operator can do about each.
  ...imdbDiagnostics,
  'no-accepting-rule': 'No rule accepted this entry',
  'feed-id': 'ID supplied by feed',
  'tmdb-match': 'Matched by TMDb',
  'lookup-not-configured': 'TMDb lookup not configured',
  'lookup-disabled': 'Movie title lookup disabled by task',
  'lookup-no-match': 'No matching movie found',
  'lookup-ambiguous': 'Ambiguous movie match',
  'lookup-unavailable': 'Movie lookup unavailable',
  'lookup-timeout': 'Movie lookup timed out',
  'lookup-limit': 'Movie lookup limit reached',
  'id-conflict': 'Conflicting movie IDs',
  'title-year-unrecognized': 'Movie title or year not recognized',
  'checked-no-match': 'Not found in imported movie history',
  'previously-seen': 'Found in imported movie history',
  'missing-id': 'Cannot check history without a movie ID',
  'duplicate-in-feed': 'Duplicate movie in this feed',
  'state-MovieIdMissing': 'Movie ID missing for strict duplicate checking',
  EpisodeExists: 'Episode already exists on disk',
  SeriesLowerCandidate: 'Lower-quality candidate',
  EpisodeFirstMatch: 'First eligible episode',
  EpisodeQualityDownloaded: 'Quality already downloaded',
  EpisodeAlreadyDownloaded: 'Episode previously downloaded',
  EpisodeWorseQuality: 'Lower than downloaded quality',
  EpisodeUpgrade: 'Quality upgrade',
  EpisodeProper: 'Proper replacement',
  EpisodeBeforeBegin: 'Before the episode boundary',
  'sequence-begin-only-requires-native-history':
    'The history of this numbered series has only its first number to acquire, which is verified after the activation of native history',
  SeriesQualityMismatch: 'Quality not permitted',
  SeriesSeasonPackDisabled: 'Season packs disabled',
  'series-not-subscribed': 'Series not subscribed',
  'exists_series:filesystem-adapter-unavailable': 'Filesystem check unavailable',
  'configuration:root-sections-not-evaluated': 'Root configuration not yet evaluated',
};
const label = (value: string) => {
  const text = value.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/[-_:]+/g, ' ');
  return text.charAt(0).toUpperCase() + text.slice(1);
};
const reasonText = (value: string) =>
  Object.hasOwn(reasons, value) ? reasons[value] : label(value);

function EntryDetails({
  entry: e,
  id,
  manageMetadata,
}: {
  entry: SimulationEntry;
  id: string;
  manageMetadata: (key: string) => void;
}) {
  return (
    <Box id={id} sx={{ p: { xs: 2, sm: 3 }, bgcolor: 'action.hover' }}>
      <Stack spacing={1.5}>
        <Typography variant="subtitle2" sx={{ overflowWrap: 'anywhere' }}>
          {e.title}
        </Typography>
        {displayDecision(e) === 'skipped' && (
          <Typography variant="body2">
            Skipped — not subscribed. The series filter did not accept this entry. Engine state:
            undecided.
          </Typography>
        )}
        <Typography variant="body2">Reason: {e.reason}</Typography>
        {e.artworkStatus && (
          <Typography variant="body2">Artwork: {artworkStatusLabel(e.artworkStatus)}</Typography>
        )}
        {e.reason === 'state-MovieIdMissing' && (
          <Alert severity="warning">
            Strict seen_movies matching requires an IMDb, TMDb or Trakt movie ID. This entry has no
            verified ID after feed extraction and any configured TMDb lookup. This is not evidence
            that the movie was already downloaded. Check the movie metadata trace below for the
            lookup outcome; title lookup requires a TMDb read token or API key configured on the
            server.
          </Alert>
        )}
        {e.movie ? (
          <Stack spacing={1}>
            {e.metadata && (
              <Button
                sx={{ alignSelf: 'flex-start' }}
                onClick={() => manageMetadata(e.metadata!.key)}
              >
                Search TMDb
              </Button>
            )}
            {e.metadata?.title && (
              <Typography variant="body2">
                Saved metadata: {e.metadata.title}
                {e.metadata.year ? ` (${e.metadata.year})` : ''} ? TMDb ID {e.metadata.tmdbId}
              </Typography>
            )}
            <Typography variant="body2">
              Movie: {e.movie.title ?? 'Title withheld or unrecognized'}
              {e.movie.year !== null ? ` (${e.movie.year})` : ''}
            </Typography>
            <Typography variant="body2">Movie metadata: {reasonText(e.movie.metadata)}</Typography>
            <Typography variant="body2">
              Movie duplicate check: {reasonText(e.movie.history)}
            </Typography>
            {e.movie.watchlist && e.movie.watchlist !== 'not-configured' && (
              <Typography variant="body2">IMDb watchlist: {label(e.movie.watchlist)}</Typography>
            )}
            {e.reason === 'no-accepting-rule' && (
              <Alert severity="info">
                Movie identification and duplicate checking do not accept an entry. No supported
                accepting rule accepted this movie, so it remains undecided.
              </Alert>
            )}
          </Stack>
        ) : (
          <>
            <Typography variant="body2">
              Subscription: {e.subscription ?? 'Not evaluated'} · Eligibility:{' '}
              {e.eligibility ?? 'Not evaluated'}
            </Typography>
            <Typography variant="body2">
              Ranking: {e.ranking ?? 'Not ranked'} · SQLite history: {e.history ?? 'Not evaluated'}
            </Typography>
            <Typography variant="body2">
              SQLite completeness: {label(e.sqliteHistoryStatus ?? 'not-evaluated')}
            </Typography>
            <Typography variant="body2">
              Series identification: {label(e.seriesIdentification ?? 'not-evaluated')}
            </Typography>
            <Typography variant="body2">
              Downloaded quality comparison: {label(e.downloadedQuality ?? 'unknown')}
            </Typography>
            <Typography variant="body2">
              Upgrade eligibility: {label(e.upgradeEligibility ?? 'unknown')}
            </Typography>
            <Typography variant="body2">
              Filesystem: {label(e.filesystem ?? 'not-configured')}
            </Typography>
            <Typography variant="body2">
              Downloaded releases: {e.downloadedReleases ?? 'Unknown'}
            </Typography>
          </>
        )}
        <Typography variant="body2" color="text.secondary">
          Evidence:{' '}
          {e.sourceVerified
            ? 'Supported offline subset'
            : e.provisional
              ? 'Incomplete / unsupported'
              : e.decision === 'undecided'
                ? 'No verified acceptance/rejection'
                : 'Native preview selection policy; full runtime parity not established'}
          {e.provisional ? ' · provisional' : ''}
        </Typography>
        {e.unsupportedRules.length > 0 && (
          <Alert severity="warning">
            <Typography variant="subtitle2">Unsupported rules</Typography>
            {e.unsupportedRules.map((r) => (
              <Typography variant="body2" key={r} sx={{ overflowWrap: 'anywhere' }}>
                {r}
              </Typography>
            ))}
          </Alert>
        )}
        <Typography variant="subtitle2">Diagnostic trace</Typography>
        {e.trace.length === 0 ? (
          <Typography variant="body2" color="text.secondary">
            No trace available.
          </Typography>
        ) : (
          <Box component="ol" sx={{ m: 0, pl: 2.5 }}>
            {e.trace.map((t, i) => (
              <Typography
                component="li"
                variant="body2"
                key={i}
                sx={{ py: 0.25, overflowWrap: 'anywhere', fontFamily: 'monospace' }}
              >
                {t}
              </Typography>
            ))}
          </Box>
        )}
      </Stack>
    </Box>
  );
}

export function SimulationReport({ value }: { value: SimulationResult }) {
  const [metadataKey, setMetadataKey] = useState<string | null>(null);
  const [metadataChanges, setMetadataChanges] = useState<Record<string, MetadataAssociation>>({});
  const [downloadEntry, setDownloadEntry] = useState<ManualSimulationEntry | null>(null);
  const [search, setSearch] = useState(''),
    [decision, setDecision] = useState('all'),
    [subscription, setSubscription] = useState('all');
  const [page, setPage] = useState(0),
    [perPage, setPerPage] = useState(20),
    [expanded, setExpanded] = useState<string | null>(null),
    [showLimitations, setShowLimitations] = useState(false);
  const reportId = useId();
  const visibleNames = value.privacy.startsWith('explicit-opt-in-');
  const moviesOnly = value.entries.length > 0 && value.entries.every((e) => e.movie);
  const skipped = value.entries.filter((e) => displayDecision(e) === 'skipped').length;
  const counts = { ...value.summary, undecided: value.summary.undecided - skipped, skipped };
  useEffect(() => {
    setMetadataKey(null);
    setMetadataChanges({});
    setSearch('');
    setDecision('all');
    setSubscription('all');
    setPage(0);
    setExpanded(null);
    setShowLimitations(false);
  }, [value.simulationId]);
  const filtered = useMemo(() => {
    const query = search.trim().toLocaleLowerCase();
    return value.entries
      .map((entry) => {
        const saved = entry.metadata ? metadataChanges[entry.metadata.key] : null;
        return saved
          ? {
              ...entry,
              artworkUrl: saved.information?.posterUrl ?? null,
              metadata: {
                key: saved.key,
                tmdbId: saved.tmdbId,
                selection: saved.selection,
                title: saved.information?.title ?? null,
                year: saved.information?.year ?? null,
                posterUrl: saved.information?.posterUrl ?? null,
              },
            }
          : entry;
      })
      .filter(
        (e) =>
          (decision === 'all' || displayDecision(e) === decision) &&
          (subscription === 'all' || (e.subscription ?? 'not-evaluated') === subscription) &&
          (!query ||
            [
              e.id,
              e.title,
              visibleNames ? e.series : null,
              visibleNames ? e.movie?.title : null,
              e.movie?.year,
              e.movie ? reasonText(e.movie.metadata) : null,
              e.movie ? reasonText(e.movie.history) : null,
              e.episode === null ? null : identifierText(e.episode),
              e.quality,
              e.reason,
              label(e.reason),
              reasonText(e.reason),
              decisionLabel(e),
              e.ranking,
              e.history,
            ]
              .filter(Boolean)
              .join(' ')
              .toLocaleLowerCase()
              .includes(query)),
      );
  }, [value.entries, search, decision, subscription, visibleNames, metadataChanges]);
  const safePage = Math.min(page, Math.max(0, Math.ceil(filtered.length / perPage) - 1));
  const nameOf = useCallback(
    (e: SimulationEntry) =>
      e.movie
        ? visibleNames
          ? e.movie.title
            ? `${e.movie.title}${e.movie.year !== null ? ` (${e.movie.year})` : ''}`
            : 'Unidentified movie'
          : 'Movie names hidden'
        : visibleNames
          ? (e.series ?? 'Unidentified series')
          : 'Series names hidden',
    [visibleNames],
  );
  // The report shows the candidates in the order the API returned them. The
  // grouping only joins neighbours of one series: a series that appears again
  // after another series keeps its own group, so the order of the report is
  // always the order of the response.
  const runs = useMemo(() => {
    const result: { name: string; from: number; to: number }[] = [];
    filtered.forEach((entry, index) => {
      const name = nameOf(entry);
      const last = result[result.length - 1];
      if (last && last.name === name) last.to = index + 1;
      else result.push({ name, from: index, to: index + 1 });
    });
    return result;
  }, [filtered, nameOf]);
  const pageStart = safePage * perPage;
  const pageEnd = pageStart + perPage;
  const groups = runs
    .map((run, index) => ({
      name: run.name,
      index,
      entries: filtered.slice(Math.max(run.from, pageStart), Math.min(run.to, pageEnd)),
      allInGroup: filtered.slice(run.from, run.to),
    }))
    .filter((group) => group.entries.length > 0);
  const reset = () => {
    setSearch('');
    setDecision('all');
    setSubscription('all');
    setPage(0);
  };

  return (
    <Stack spacing={2.5}>
      <MetadataMatchDialog
        targetKey={metadataKey}
        onClose={() => setMetadataKey(null)}
        onChanged={(value) => setMetadataChanges((current) => ({ ...current, [value.key]: value }))}
      />
      {moviesOnly && (
        <RefreshMissingMetadata
          keys={value.entries
            .filter(
              (entry) =>
                entry.metadata &&
                entry.metadata.selection !== 'cleared' &&
                !entry.metadata.posterUrl,
            )
            .map((entry) => entry.metadata!.key)}
          onFinished={(updates) =>
            setMetadataChanges((current) => ({
              ...current,
              ...Object.fromEntries((updates ?? []).map((item) => [item.key, item])),
            }))
          }
        />
      )}
      {value.inputSource && (
        <Typography variant="body2" color="text.secondary">
          Input:{' '}
          {value.inputSource === 'configured'
            ? 'Manually fetched configured RSS feed'
            : 'Captured RSS XML'}
        </Typography>
      )}
      <Box>
        <Typography variant="body2" color="text.secondary">
          Ordering: {orderingModeLabel(value.orderingMode)}
        </Typography>
        <Typography variant="caption" color="text.secondary">
          {orderingModeDescription(value.orderingMode)}
        </Typography>
      </Box>
      <Alert severity={value.status === 'partial' ? 'warning' : 'info'}>
        Simulation only — effects disabled.{' '}
        {value.status === 'partial'
          ? 'Unsubscribed entries are shown as skipped. Other provisional or unsupported assessments remain in the details.'
          : 'Supported offline decisions evaluated.'}
      </Alert>
      <Stack direction={{ xs: 'column', sm: 'row' }} justifyContent="space-between" spacing={1}>
        <Box>
          <Typography variant="h6">
            {moviesOnly ? 'Movies and releases' : 'Series and releases'}
          </Typography>
          <Typography variant="body2" color="text.secondary">
            {counts.accepted} accepted · {counts.rejected} rejected · {counts.undecided} undecided
            {counts.skipped > 0 && <> · {counts.skipped} skipped</>}
          </Typography>
        </Box>
        <Chip
          label={value.status === 'partial' ? 'Partial results' : 'Evaluation complete'}
          variant="outlined"
          color={value.status === 'partial' ? 'warning' : 'success'}
          sx={{ alignSelf: 'flex-start' }}
        />
      </Stack>
      <Typography variant="caption" color="text.secondary" sx={{ overflowWrap: 'anywhere' }}>
        {value.task} · {value.simulationTime} · {value.sourceGeneration}
      </Typography>
      <Typography variant="body2" color="text.secondary">
        {visibleNames
          ? 'Actual feed titles are visible to your authenticated session and in the last 10 in-memory simulation reports. URLs, configuration values and legacy identifiers remain withheld.'
          : 'Titles, URLs, configuration values and legacy identifiers are withheld. Entry numbers refer to the supplied RSS order.'}{' '}
        Results expire on restart or eviction from the last 10 runs.
      </Typography>
      {value.unsupportedRules.some((r) => imdbDiagnostic(r) !== null) && (
        // The IMDb list could not be used: said plainly, not only as a limitation code.
        <Alert severity="warning" aria-label="IMDb list">
          {value.unsupportedRules
            .filter((r) => imdbDiagnostic(r) !== null)
            .map((r) => (
              <Typography variant="body2" key={r}>
                {imdbDiagnostic(r)}
              </Typography>
            ))}
        </Alert>
      )}
      {value.unsupportedRules.length > 0 && (
        <Box>
          <Button
            size="small"
            onClick={() => setShowLimitations((v) => !v)}
            aria-expanded={showLimitations}
            aria-controls={`${reportId}-limitations`}
            endIcon={showLimitations ? <ExpandLessIcon /> : <ExpandMoreIcon />}
          >
            Compatibility limitations ({value.unsupportedRules.length})
          </Button>
          <Collapse in={showLimitations} unmountOnExit>
            <Alert id={`${reportId}-limitations`} severity="warning" sx={{ mt: 1 }}>
              {value.unsupportedRules.map((r) => (
                <Typography variant="body2" key={r} sx={{ overflowWrap: 'anywhere' }}>
                  {r}
                </Typography>
              ))}
            </Alert>
          </Collapse>
        </Box>
      )}
      {value.entries.length === 0 ? (
        <Typography>No entries in the captured feed.</Typography>
      ) : (
        <>
          <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5}>
            <TextField
              size="small"
              label="Search releases"
              placeholder={
                moviesOnly ? 'Movie, year, quality or reason' : 'Series, episode, quality or reason'
              }
              value={search}
              onChange={(e) => {
                setSearch(e.target.value);
                setPage(0);
              }}
              slotProps={{
                input: {
                  startAdornment: (
                    <InputAdornment position="start">
                      <SearchIcon fontSize="small" />
                    </InputAdornment>
                  ),
                },
                htmlInput: { maxLength: 256 },
              }}
              sx={{ flex: 1 }}
            />
            <TextField
              select
              size="small"
              label="Decision"
              value={decision}
              onChange={(e) => {
                setDecision(e.target.value);
                setPage(0);
              }}
              sx={{ minWidth: 160 }}
            >
              <MenuItem value="all">All decisions</MenuItem>
              {displayDecisions.map((d) => (
                <MenuItem key={d} value={d}>
                  {label(d)} ({counts[d]})
                </MenuItem>
              ))}
            </TextField>
            {!moviesOnly && (
              <TextField
                select
                size="small"
                label="Subscription"
                value={subscription}
                onChange={(e) => {
                  setSubscription(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 180 }}
              >
                <MenuItem value="all">All subscriptions</MenuItem>
                <MenuItem value="matched">Subscribed</MenuItem>
                <MenuItem value="unmatched">Not subscribed</MenuItem>
                <MenuItem value="not-evaluated">Not evaluated</MenuItem>
              </TextField>
            )}
            <Button
              onClick={reset}
              disabled={!search && decision === 'all' && subscription === 'all'}
            >
              Clear filters
            </Button>
          </Stack>
          <Typography variant="caption" color="text.secondary" aria-live="polite">
            {filtered.length} of {value.entries.length} releases match
            {!visibleNames ? ' · Series grouping is unavailable while names are hidden.' : ''}
          </Typography>
          {filtered.length === 0 ? (
            <Alert severity="info">No releases match these filters.</Alert>
          ) : (
            <Stack spacing={2}>
              {groups.map(({ name, index, entries, allInGroup }) => {
                const movieGroup = entries.every((e) => e.movie);
                return (
                  <Paper
                    key={`${name}-${index}`}
                    variant="outlined"
                    sx={{ overflow: 'hidden' }}
                    component="section"
                    aria-label={name}
                  >
                    <Stack
                      direction={{ xs: 'column', sm: 'row' }}
                      spacing={1.5}
                      justifyContent="space-between"
                      sx={{ p: 2, bgcolor: 'action.hover' }}
                    >
                      <Stack direction="row" spacing={1} alignItems="center" sx={{ minWidth: 0 }}>
                        <MediaThumbnail
                          url={entries.find((entry) => entry.artworkUrl)?.artworkUrl}
                          name={name}
                        />
                        <Box sx={{ minWidth: 0 }}>
                          <Typography
                            variant="subtitle1"
                            fontWeight={600}
                            sx={{ overflowWrap: 'anywhere' }}
                          >
                            {name}
                          </Typography>
                          {movieGroup && entries[0].metadata?.title && (
                            <Typography variant="caption" display="block">
                              TMDb: {entries[0].metadata.title}
                            </Typography>
                          )}
                          <Typography variant="caption" color="text.secondary">
                            {entries.length === allInGroup.length
                              ? `${entries.length} releases`
                              : `${entries.length} shown of ${allInGroup.length} matching releases`}
                          </Typography>
                        </Box>
                      </Stack>
                      <Stack
                        direction="row"
                        spacing={0.75}
                        alignItems="center"
                        sx={{ flexShrink: 0 }}
                      >
                        {displayDecisions
                          .filter((d) => allInGroup.some((e) => displayDecision(e) === d))
                          .map((d) => (
                            <Chip
                              key={d}
                              size="small"
                              variant="outlined"
                              color={decisionColor[d]}
                              label={`${allInGroup.filter((e) => displayDecision(e) === d).length} ${d}`}
                            />
                          ))}
                      </Stack>
                    </Stack>
                    <TableContainer>
                      <Table
                        size="small"
                        aria-label={`Releases for ${name}`}
                        sx={{ minWidth: 900 }}
                      >
                        <TableHead>
                          <TableRow>
                            {[
                              movieGroup ? 'Movie / entry' : 'Episode / entry',
                              'Quality',
                              'Decision',
                              movieGroup ? 'Metadata' : 'Selection',
                              movieGroup ? 'Movie history' : 'SQLite history',
                              movieGroup ? 'Watchlist' : 'Filesystem',
                              'Reason',
                              'Details',
                              'Download',
                            ].map((h) => (
                              <TableCell key={h}>{h}</TableCell>
                            ))}
                          </TableRow>
                        </TableHead>
                        <TableBody>
                          {entries.map((e) => (
                            <Fragment key={e.id}>
                              <TableRow
                                hover
                                sx={
                                  e.decision === 'accepted'
                                    ? { bgcolor: 'action.selected' }
                                    : undefined
                                }
                              >
                                <TableCell>
                                  <Typography
                                    variant="body2"
                                    fontWeight={600}
                                    sx={{ overflowWrap: 'anywhere', minWidth: 180, maxWidth: 360 }}
                                  >
                                    {e.movie
                                      ? e.title
                                      : e.episode === null
                                        ? 'Unavailable'
                                        : identifierText(e.episode)}
                                  </Typography>
                                  <Typography variant="caption" color="text.secondary">
                                    {e.id}
                                  </Typography>
                                </TableCell>
                                <TableCell>
                                  <Typography variant="body2" sx={{ minWidth: 100 }}>
                                    {e.quality ?? 'Unknown'}
                                  </Typography>
                                </TableCell>
                                <TableCell>
                                  <Chip
                                    size="small"
                                    color={decisionColor[displayDecision(e)]}
                                    variant={e.decision === 'accepted' ? 'filled' : 'outlined'}
                                    label={decisionLabel(e)}
                                  />
                                </TableCell>
                                <TableCell>
                                  <Typography
                                    variant="body2"
                                    color={
                                      e.ranking === 'best-eligible'
                                        ? 'success.main'
                                        : 'text.secondary'
                                    }
                                  >
                                    {e.movie
                                      ? reasonText(e.movie.metadata)
                                      : label(e.ranking ?? 'not-ranked')}
                                  </Typography>
                                </TableCell>
                                <TableCell>
                                  <Typography variant="body2">
                                    {e.movie
                                      ? reasonText(e.movie.history)
                                      : label(e.history ?? 'not-evaluated')}
                                  </Typography>
                                  <Typography variant="caption" color="text.secondary">
                                    {!e.movie && label(e.sqliteHistoryStatus ?? 'not-evaluated')}
                                  </Typography>
                                </TableCell>
                                <TableCell>
                                  <Typography variant="body2">
                                    {e.movie
                                      ? label(e.movie.watchlist ?? 'not-configured')
                                      : label(e.filesystem ?? 'not-configured')}
                                  </Typography>
                                </TableCell>
                                <TableCell sx={{ maxWidth: 260 }}>
                                  <Tooltip title={e.reason}>
                                    <Typography variant="body2" sx={{ overflowWrap: 'anywhere' }}>
                                      {displayDecision(e) === 'skipped'
                                        ? 'Series not subscribed'
                                        : reasonText(e.reason)}
                                    </Typography>
                                  </Tooltip>
                                  {e.provisional && displayDecision(e) !== 'skipped' && (
                                    <Typography variant="caption" color="warning.main">
                                      Provisional
                                    </Typography>
                                  )}
                                </TableCell>
                                <TableCell>
                                  <IconButton
                                    size="small"
                                    aria-label={`Details for ${e.title}`}
                                    aria-expanded={expanded === e.id}
                                    aria-controls={`${reportId}-${e.id}`}
                                    onClick={() => setExpanded((v) => (v === e.id ? null : e.id))}
                                  >
                                    {expanded === e.id ? <ExpandLessIcon /> : <ExpandMoreIcon />}
                                  </IconButton>
                                </TableCell>
                                <TableCell>
                                  <Button
                                    size="small"
                                    variant="outlined"
                                    disabled={e.downloadAvailable === false}
                                    aria-label={`Download ${e.title}`}
                                    onClick={() =>
                                      setDownloadEntry({
                                        simulationId: value.simulationId,
                                        entryId: e.id,
                                        title: e.title,
                                        decision: decisionLabel(e),
                                        reason: e.reason,
                                      })
                                    }
                                  >
                                    Download
                                  </Button>
                                </TableCell>
                              </TableRow>
                              <TableRow>
                                <TableCell
                                  colSpan={9}
                                  sx={{ p: 0, borderBottom: expanded === e.id ? undefined : 0 }}
                                >
                                  <Collapse in={expanded === e.id} unmountOnExit>
                                    <EntryDetails
                                      entry={e}
                                      id={`${reportId}-${e.id}`}
                                      manageMetadata={setMetadataKey}
                                    />
                                  </Collapse>
                                </TableCell>
                              </TableRow>
                            </Fragment>
                          ))}
                        </TableBody>
                      </Table>
                    </TableContainer>
                  </Paper>
                );
              })}
            </Stack>
          )}
          <TablePagination
            component="div"
            count={filtered.length}
            page={safePage}
            rowsPerPage={perPage}
            labelRowsPerPage="Releases per page"
            rowsPerPageOptions={[20, 50, 100]}
            onPageChange={(_, p) => setPage(p)}
            onRowsPerPageChange={(e) => {
              setPerPage(Number(e.target.value));
              setPage(0);
            }}
          />
        </>
      )}
      {downloadEntry && (
        <ManualTorrentDialog
          open
          simulationEntry={downloadEntry}
          onClose={() => setDownloadEntry(null)}
        />
      )}
    </Stack>
  );
}
