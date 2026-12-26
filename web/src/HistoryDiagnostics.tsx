import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Box,
  Button,
  Checkbox,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  FormControlLabel,
  Link as MuiLink,
  MenuItem,
  Paper,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  TextField,
  Tooltip,
  Typography,
} from '@mui/material';
import { useCallback, useEffect, useRef, useState } from 'react';
import ExpandMoreIcon from '@mui/icons-material/ExpandMore';
import { Link, useNavigate } from 'react-router-dom';
import { LoadingState, EmptyState } from './Presentation';
import {
  nativeSeriesApi,
  overviewFilters,
  overviewSummaryKeys,
  type Capabilities,
  type NativeApiError,
  type Overview,
  type OverviewFilter,
  type OverviewRow,
  type RegistrationPreview,
} from './nativeSeriesApi';
import {
  actionLabel,
  applicabilityLabel,
  filterLabels,
  historyLabel,
  identityLabel,
  kindLabel,
  sentence,
  summaryMeaning,
} from './nativeSeriesPresentation';
import {
  FailureAlert,
  StatusChip,
  UncertainOutcome,
  asFailure,
  useConfirmation,
} from './NativeSeriesCommon';

export const perPage = 25;

/** Direct navigation between the related management workspaces. */
export function RelatedWorkspaces() {
  const links: [string, string][] = [
    ['Series library', '/series'],
    ['Acquisition recovery', '/settings/recovery'],
  ];
  return (
    <Stack
      component="nav"
      aria-label="Related workspaces"
      direction="row"
      flexWrap="wrap"
      sx={{ gap: 1 }}
    >
      {links.map(([label, to]) => (
        <Button key={to} size="small" variant="outlined" component={Link} to={to}>
          {label}
        </Button>
      ))}
    </Stack>
  );
}

export function useCapabilities() {
  const [capabilities, setCapabilities] = useState<Capabilities | null>(null);
  const [error, setError] = useState<NativeApiError | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    nativeSeriesApi
      .capabilities(controller.signal)
      .then(setCapabilities)
      .catch((e: unknown) => {
        if (!controller.signal.aborted) setError(asFailure(e));
      });
    return () => controller.abort();
  }, []);
  return { capabilities, error };
}

/**
 * Explicit, identity-only registration of a configured series through the existing preview
 * and confirmation endpoints. Registration never establishes history, imports releases,
 * resolves contradictions, qualifies a series or enables native acceptance.
 */
export function RegistrationDialog({
  name,
  open,
  onClose,
  onRegistered,
}: {
  name: string | null;
  open: boolean;
  onClose: () => void;
  onRegistered: () => void;
}) {
  const [preview, setPreview] = useState<RegistrationPreview | null>(null);
  const [loadError, setLoadError] = useState<NativeApiError | null>(null);
  const [selected, setSelected] = useState(name ?? '');
  const [understood, setUnderstood] = useState(false);
  const [result, setResult] = useState<{ reused: boolean; historyState: string } | null>(null);
  const confirmation = useConfirmation();
  const load = useCallback(async () => {
    setPreview(null);
    setLoadError(null);
    setUnderstood(false);
    confirmation.settle();
    try {
      setPreview(await nativeSeriesApi.registrationPreview());
    } catch (e) {
      setLoadError(asFailure(e));
    }
  }, [confirmation.settle]);
  useEffect(() => {
    if (!open) return;
    setSelected(name ?? '');
    setResult(null);
    void load();
  }, [open, name, load]);
  const entry = preview?.series.find((s) => s.name === selected);
  const missing = name !== null && preview !== null && !preview.names.includes(name);
  async function confirm() {
    if (!preview || !selected) return;
    const outcome = await confirmation.run(() =>
      nativeSeriesApi.register(selected, preview.configurationDigest),
    );
    if (outcome?.value) {
      setResult({ reused: outcome.value.reused, historyState: outcome.value.historyState });
      onRegistered();
    }
  }
  return (
    <Dialog open={open} onClose={confirmation.busy ? undefined : onClose} fullWidth maxWidth="sm">
      <DialogTitle>Register a configured series</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <Alert severity="info">
            Registration establishes a native identity only. It does not establish historical
            coverage (not even empty coverage), import missing releases, resolve historical
            contradictions, qualify the series or enable native acceptance.
          </Alert>
          {loadError && <FailureAlert error={loadError} onRetry={() => void load()} />}
          {!preview && !loadError && <LoadingState label="Loading the registration preview" />}
          {preview && !result && (
            <>
              {missing && (
                <Alert severity="warning">
                  “{name}” is not a configured series name in the current configuration.
                </Alert>
              )}
              <TextField
                select
                label="Configured series"
                value={selected}
                onChange={(e) => {
                  setSelected(e.target.value);
                  setUnderstood(false);
                }}
              >
                {preview.names.map((n) => (
                  <MenuItem key={n} value={n}>
                    {n}
                  </MenuItem>
                ))}
              </TextField>
              {entry && (
                <Box>
                  <Typography variant="body2">
                    Named by: {entry.tasks.length ? entry.tasks.join(', ') : 'no task'}
                  </Typography>
                  <Typography variant="body2">
                    Alternate names declared:{' '}
                    {entry.alternateNames.length ? entry.alternateNames.join(', ') : 'none'}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    The server decides the final names, including alternates linked through other
                    rules, and refuses when any is ambiguous or protected. An existing identity of
                    the same name is reused, never duplicated.
                  </Typography>
                </Box>
              )}
              <Typography variant="caption" color="text.secondary">
                Bound to configuration {preview.configurationDigest.slice(0, 12)}. A changed
                configuration is refused; read the preview again.
              </Typography>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={understood}
                    onChange={(e) => setUnderstood(e.target.checked)}
                  />
                }
                label="I understand that registration establishes identity only."
              />
              {confirmation.error && confirmation.error.kind !== 'outcome-unknown' && (
                <FailureAlert error={confirmation.error} />
              )}
              {confirmation.uncertain && (
                <UncertainOutcome
                  onRefresh={() => {
                    onRegistered();
                    void load();
                  }}
                />
              )}
            </>
          )}
          {result && (
            <Alert severity="success">
              {result.reused
                ? 'An existing native identity was reused; no second identity was created.'
                : 'The native identity was registered.'}{' '}
              History state: {sentence(result.historyState)}. No baseline or historical coverage
              follows from this.
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={confirmation.busy}>
          {result ? 'Close' : 'Cancel'}
        </Button>
        {!result && (
          <Button
            variant="contained"
            disabled={
              !preview ||
              !selected ||
              !understood ||
              confirmation.busy ||
              confirmation.uncertain ||
              confirmation.error?.kind === 'stale'
            }
            onClick={() => void confirm()}
          >
            {confirmation.busy ? 'Registering…' : 'Register identity'}
          </Button>
        )}
        {confirmation.error?.kind === 'stale' && (
          <Button onClick={() => void load()}>Read the preview again</Button>
        )}
      </DialogActions>
    </Dialog>
  );
}

type SummaryKey = (typeof overviewSummaryKeys)[number];
/**
 * The primary indicators. Each is one documented count; overlapping counts are never added
 * into a total. Evidence unavailable is always primary, so an unavailable state is never hidden.
 */
const primaryKeys: SummaryKey[] = [
  'configured',
  'missingIdentity',
  'applicableReferences',
  'historyNotEstablished',
  'inapplicableReferences',
  'evidenceUnavailable',
];

// The compatible duplicate of the imported count and the native total are not repeated.
const hiddenKeys: SummaryKey[] = ['nativeSeries', 'verifiedImported'];

function Counts({ value, keys, label }: { value: Overview; keys: SummaryKey[]; label: string }) {
  return (
    <Box
      component="dl"
      aria-label={label}
      sx={{
        display: 'grid',
        gridTemplateColumns: 'repeat(auto-fill, minmax(170px, 1fr))',
        gap: 1,
        m: 0,
      }}
    >
      {keys.map((key) => {
        const count = value.summary[key];
        const meaning = summaryMeaning[key];
        return (
          <Tooltip key={key} title={meaning.meaning}>
            <Paper variant="outlined" sx={{ p: 1.25 }}>
              <Typography component="dt" variant="caption" color="text.secondary">
                {meaning.label}
              </Typography>
              <Typography component="dd" variant="h6" sx={{ m: 0 }}>
                {count === null ? (
                  <Typography component="span" variant="body2" color="warning.main">
                    unknown
                  </Typography>
                ) : (
                  count
                )}
              </Typography>
            </Paper>
          </Tooltip>
        );
      })}
    </Box>
  );
}

function Summary({ value }: { value: Overview }) {
  const primary = primaryKeys;
  const secondary = overviewSummaryKeys.filter(
    (k) => !primary.includes(k) && !hiddenKeys.includes(k),
  );
  return (
    <Stack spacing={1}>
      <Counts value={value} keys={primary} label="Overview summary" />
      <Accordion disableGutters variant="outlined">
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography variant="body2">
            All counts ({secondary.length} more). Categories overlap; counts are never added.
          </Typography>
        </AccordionSummary>
        <AccordionDetails>
          <Counts value={value} keys={secondary} label="Secondary overview counts" />
        </AccordionDetails>
      </Accordion>
    </Stack>
  );
}

function RowView({
  row,
  canRegister,
  onRegister,
  previous,
}: {
  row: OverviewRow;
  canRegister: boolean;
  onRegister: (name: string) => void;
  /** A row of an earlier reading: shown for reference, with no guidance acted on. */
  previous: boolean;
}) {
  const navigate = useNavigate();
  const action = actionLabel(row.nextAction);
  return (
    <TableRow hover>
      <TableCell sx={{ minWidth: 180 }}>
        {row.seriesId ? (
          <MuiLink component={Link} to={`/series/${encodeURIComponent(row.seriesId)}/history`}>
            {row.canonicalName ?? row.name}
          </MuiLink>
        ) : (
          row.name
        )}
        <Typography variant="caption" display="block" color="text.secondary">
          {row.configured === null
            ? 'Configuration unreadable: tasks unknown'
            : row.tasks.length
              ? row.tasks.join(', ')
              : 'No configured task'}
        </Typography>
      </TableCell>
      <TableCell>
        <StatusChip value={identityLabel(row.identity)} />
      </TableCell>
      <TableCell>
        {row.historyState ? <StatusChip value={historyLabel(row.historyState)} /> : '—'}
      </TableCell>
      <TableCell>
        {row.reference ? (
          <StatusChip value={kindLabel(row.reference.kind)} />
        ) : row.referenceProblem ? (
          <StatusChip value={{ label: 'Unavailable', tone: 'warning', known: true }} />
        ) : (
          '—'
        )}
      </TableCell>
      <TableCell>
        {row.reference ? (
          <StatusChip value={applicabilityLabel(row.reference.applicability)} />
        ) : (
          '—'
        )}
      </TableCell>
      <TableCell sx={{ maxWidth: 260 }}>
        {row.gaps.length === 0 ? (
          <Typography variant="caption" color="text.secondary">
            None recorded
          </Typography>
        ) : (
          row.gaps.slice(0, 3).map((g) => (
            <Typography variant="caption" display="block" key={g}>
              {sentence(g)}
            </Typography>
          ))
        )}
        {row.gaps.length > 3 && (
          <Typography variant="caption" color="text.secondary">
            and {row.gaps.length - 3} more
          </Typography>
        )}
      </TableCell>
      <TableCell sx={{ minWidth: 160 }}>
        {previous ? (
          <Typography variant="caption" color="text.secondary">
            From the previous reading; read again for current guidance
          </Typography>
        ) : (
          <StatusChip value={action} />
        )}
        {row.nextAction === 'register-identity' && canRegister && !previous && (
          <Button
            size="small"
            onClick={() => onRegister(row.name)}
            sx={{ display: 'block', mt: 0.5 }}
          >
            Register…
          </Button>
        )}
        {row.seriesId && (
          <Button
            size="small"
            onClick={() => navigate(`/series/${encodeURIComponent(row.seriesId!)}/history`)}
            sx={{ display: 'block', mt: 0.5 }}
            aria-label={`Open ${row.canonicalName ?? row.name}`}
          >
            Open
          </Button>
        )}
      </TableCell>
    </TableRow>
  );
}

export default function HistoryDiagnostics() {
  const { capabilities, error: capabilityError } = useCapabilities();
  const [filter, setFilter] = useState<OverviewFilter>('configured');
  const [input, setInput] = useState('');
  const [query, setQuery] = useState('');
  const [page, setPage] = useState(1);
  const [overview, setOverview] = useState<Overview | null>(null);
  // The parameters of the reading shown; a failed reading of the same parameters keeps it,
  // marked as previous. A reading of other parameters never shows another's rows.
  const shownKey = useRef('');
  const [previous, setPrevious] = useState(false);
  const [error, setError] = useState<NativeApiError | null>(null);
  const [loading, setLoading] = useState(false);
  const [registering, setRegistering] = useState<string | null | undefined>(undefined);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const timer = setTimeout(() => {
      setQuery(input);
      setPage(1);
    }, 300);
    return () => clearTimeout(timer);
  }, [input]);
  useEffect(() => {
    if (!capabilities?.recoveryOperator) return;
    const controller = new AbortController();
    const key = JSON.stringify([page, filter, query]);
    setLoading(true);
    setError(null);
    nativeSeriesApi
      .overview({ page, perPage, filter, query }, controller.signal)
      .then((value) => {
        if (controller.signal.aborted) return;
        setOverview(value);
        shownKey.current = key;
        setPrevious(false);
      })
      .catch((e: unknown) => {
        if (controller.signal.aborted) return;
        setError(asFailure(e));
        if (shownKey.current === key) setPrevious(true);
        else {
          setOverview(null);
          shownKey.current = '';
          setPrevious(false);
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [capabilities, page, filter, query, revision]);
  const activeFilters = (filter !== 'configured' ? 1 : 0) + (query.trim() ? 1 : 0);
  const first = overview ? (overview.page - 1) * overview.perPage + 1 : 0;
  const last = overview ? first + overview.items.length - 1 : 0;
  return (
    <Stack spacing={2.5}>
      <Alert severity="info">
        Advanced history diagnostics help resolve missing or contradictory acquisition records.
        These tools do not prove a download completed or authorize execution.
      </Alert>
      <RelatedWorkspaces />
      {capabilityError && <FailureAlert error={capabilityError} />}
      {!capabilities && !capabilityError && <LoadingState label="Reading your permissions" />}
      {capabilities && !capabilities.recoveryOperator && (
        <Alert severity="warning">
          The series overview and historical evidence are read by listed recovery operators. Your
          account is not one.
          {capabilities.seriesImportOperator &&
            ' As a series import operator you can still register a configured series.'}
        </Alert>
      )}
      {capabilities?.seriesImportOperator && (
        <Box>
          <Button variant="outlined" onClick={() => setRegistering(null)}>
            Register a configured series…
          </Button>
        </Box>
      )}
      {capabilities?.recoveryOperator && (
        <>
          {/* Wraps at intermediate widths instead of squeezing the controls (S9.1 Stage 8 final R6). */}
          <Stack
            direction={{ xs: 'column', md: 'row' }}
            spacing={1.5}
            alignItems={{ md: 'center' }}
            flexWrap="wrap"
            useFlexGap
          >
            <TextField
              size="small"
              label="Search series"
              value={input}
              onChange={(e) => setInput(e.target.value)}
              inputProps={{ maxLength: 128 }}
              sx={{ minWidth: { md: 260 } }}
            />
            <TextField
              select
              size="small"
              label="Show"
              value={filter}
              onChange={(e) => {
                setFilter(e.target.value as OverviewFilter);
                setPage(1);
              }}
              sx={{ minWidth: { md: 300 } }}
            >
              {overviewFilters.map((f) => (
                <MenuItem key={f} value={f}>
                  {filterLabels[f]}
                </MenuItem>
              ))}
            </TextField>
            <Button onClick={() => setRevision((v) => v + 1)} disabled={loading}>
              Read again
            </Button>
          </Stack>
          {error && <FailureAlert error={error} onRetry={() => setRevision((v) => v + 1)} />}
          {loading && !overview && <LoadingState label="Reading every configured series" />}
          {loading && overview && (
            <Typography variant="body2" color="text.secondary" role="status">
              Reading again…
            </Typography>
          )}
          {overview && previous && (
            <Alert severity="warning" role="status" aria-label="Previous reading">
              These are the results of the previous reading, read{' '}
              {new Date(overview.assessedAt).toLocaleString()}. They are not the current assessed
              evidence, and no action is offered from them. Read again for a current reading.
            </Alert>
          )}
          {overview && (
            <>
              {overview.configuration === 'unavailable' && (
                <Alert severity="warning">
                  The configuration cannot be read. Configured series and their tasks are unknown;
                  native series are still listed. This is not an empty library.
                </Alert>
              )}

              <Summary value={overview} />
              <Typography variant="body2" aria-live="polite">
                {overview.filtered === 0
                  ? 'No series match'
                  : `Series ${first} to ${last} of ${overview.filtered} matching`}{' '}
                “{filterLabels[overview.filter] ?? overview.filter}”
                {query.trim() ? ` and “${query.trim()}”` : ''}; {overview.total} series in all.{' '}
                {activeFilters} active {activeFilters === 1 ? 'filter' : 'filters'}. Read{' '}
                {new Date(overview.assessedAt).toLocaleString()}.
              </Typography>
              {overview.items.length === 0 ? (
                <EmptyState
                  title="No series match these filters"
                  description="The denominator above still counts every series."
                />
              ) : (
                <TableContainer
                  component={Paper}
                  variant="outlined"
                  // A previous reading is shown muted: its statuses are not current evidence.
                  sx={previous ? { opacity: 0.55 } : undefined}
                >
                  <Table size="small" aria-label="History diagnostics">
                    <TableHead>
                      <TableRow>
                        {[
                          'Series and configured tasks',
                          'Identity',
                          'Historical state',
                          'Reference kind (provenance)',
                          'Applies now',
                          'Outstanding gaps',
                          'Next action',
                        ].map((h) => (
                          <TableCell key={h}>{h}</TableCell>
                        ))}
                      </TableRow>
                    </TableHead>
                    <TableBody>
                      {overview.items.map((row) => (
                        <RowView
                          key={row.normalized + (row.seriesId ?? '')}
                          row={row}
                          canRegister={capabilities.seriesImportOperator}
                          onRegister={setRegistering}
                          previous={previous}
                        />
                      ))}
                    </TableBody>
                  </Table>
                </TableContainer>
              )}
              {overview.filtered > overview.perPage && (
                <Stack direction="row" spacing={1} alignItems="center">
                  <Button disabled={page <= 1 || loading} onClick={() => setPage(page - 1)}>
                    Previous
                  </Button>
                  <Typography variant="caption">
                    Page {overview.page} of {Math.ceil(overview.filtered / overview.perPage)}
                  </Typography>
                  <Button
                    disabled={page * overview.perPage >= overview.filtered || loading}
                    onClick={() => setPage(page + 1)}
                  >
                    Next
                  </Button>
                </Stack>
              )}
            </>
          )}
        </>
      )}
      <RegistrationDialog
        open={registering !== undefined}
        name={registering ?? null}
        onClose={() => setRegistering(undefined)}
        onRegistered={() => setRevision((v) => v + 1)}
      />
    </Stack>
  );
}
