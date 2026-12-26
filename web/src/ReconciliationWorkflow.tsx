import {
  Alert,
  Box,
  Button,
  Checkbox,
  FormControlLabel,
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
  Typography,
} from '@mui/material';
import {
  memo,
  useCallback,
  useEffect,
  useRef,
  useState,
  type Dispatch,
  type SetStateAction,
} from 'react';
import { LoadingState } from './Presentation';
import {
  nativeSeriesApi,
  newRequestId,
  type Evidence,
  type NativeApiError,
  type ReconciliationMapping,
  type ReconciliationPreview,
  type ReconciliationProposal,
  type Representation,
} from './nativeSeriesApi';
import { applicabilityLabel, basisLabel, outcomeLabel, sentence } from './nativeSeriesPresentation';
import {
  FailureAlert,
  Field,
  Section,
  StatusChip,
  UncertainOutcome,
  asFailure,
  useConfirmation,
} from './NativeSeriesCommon';
import { canonicalIdentifier, identifierText, isSequence } from './releaseIdentifiers';
import {
  CoverageInputs,
  blankCoverage,
  coverageIncomplete,
  coverageParts,
  standardChannels,
  withRequiredChannels,
  type CoverageForm,
} from './CoverageInputs';

type MappingForm = {
  interpretation: '' | ReconciliationMapping['interpretation'];
  episode: string;
  basis: string;
  references: string;
};
const blank: MappingForm = { interpretation: '', episode: '', basis: '', references: '' };
const unknownText = (v: unknown) => (v === null || v === undefined ? 'unknown' : String(v));

// Memoized: editing the proposal or the coverage never re-renders the original rows.
const OriginalRepresentation = memo(function OriginalRepresentation({
  value,
  page,
  onPage,
}: {
  value: Representation;
  page: number;
  onPage: (page: number) => void;
}) {
  return (
    <>
      <Field name="Original source identity">Python series {value.pythonSeriesId}</Field>
      <Field name="Stored identification">{value.storedIdentification ?? 'none stored'}</Field>
      <Field name="Effective identification">{value.identification}</Field>
      <Field name="Begin representation">
        {value.beginRow === null ? 'none' : `row ${value.beginRow}`}
      </Field>
      <Field name="Import run">{value.originalRun ?? 'unknown'}</Field>
      <Field name="Source fingerprint">
        original {value.originalFingerprint?.slice(0, 19) ?? 'unknown'}, current{' '}
        {value.currentFingerprint.slice(0, 19)}
      </Field>
      <Field name="Original source verified">
        {value.originalSourceVerified
          ? 'Yes: the active source is the one originally imported'
          : 'No: the active source is not the original one, so no mapping can be established'}
      </Field>
      <Field name="Source generation">{value.generation ?? 'none'}</Field>
      <Field name="Rows">
        {value.totalRows} original episode rows with {value.releaseRows} original release rows
      </Field>
      <Field name="Import diagnostics">
        {value.diagnostics.length
          ? value.diagnostics
              .map(
                (d) =>
                  `${sentence(d.code)} (${d.occurrences}, first row ${d.firstRowId ?? 'unknown'})`,
              )
              .join('; ')
          : 'none'}
      </Field>
      <TableContainer sx={{ mt: 1 }}>
        <Table size="small" aria-label="Original episode rows">
          <TableHead>
            <TableRow>
              {[
                'Row',
                'Identifier',
                'Season',
                'Number',
                'Type',
                'Begin',
                'Original release rows',
              ].map((h) => (
                <TableCell key={h}>{h}</TableCell>
              ))}
            </TableRow>
          </TableHead>
          <TableBody>
            {value.rows.map((r) => (
              <TableRow key={r.id}>
                <TableCell>{r.id}</TableCell>
                <TableCell>{unknownText(r.identifier)}</TableCell>
                <TableCell>{unknownText(r.season)}</TableCell>
                <TableCell>{unknownText(r.number)}</TableCell>
                <TableCell>{unknownText(r.type)}</TableCell>
                <TableCell>{r.begin ? 'yes' : 'no'}</TableCell>
                <TableCell>
                  {r.releases.length === 0
                    ? 'none'
                    : r.releases.map((x) => (
                        <Typography variant="caption" display="block" key={x.id}>
                          #{x.id}: quality {unknownText(x.quality)}, proper{' '}
                          {unknownText(x.properCount)}, downloaded {unknownText(x.downloaded)},
                          title digest {x.titleDigest?.slice(0, 12) ?? 'unknown'}
                        </Typography>
                      ))}
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>
      {value.totalRows > value.perPage && (
        <Stack direction="row" spacing={1} alignItems="center">
          <Button size="small" disabled={page <= 1} onClick={() => onPage(page - 1)}>
            Previous rows
          </Button>
          <Typography variant="caption">
            Rows {(page - 1) * value.perPage + 1} to{' '}
            {Math.min(value.totalRows, page * value.perPage)} of {value.totalRows}
          </Typography>
          <Button
            size="small"
            disabled={page * value.perPage >= value.totalRows}
            onClick={() => onPage(page + 1)}
          >
            Next rows
          </Button>
        </Stack>
      )}
    </>
  );
});

/** The proposed interpretation of each original row; re-rendered only when a mapping changes. */
const MappingRows = memo(function MappingRows({
  rows,
  identification,
  forms,
  onForms,
}: {
  rows: Representation['rows'];
  identification: string;
  forms: Record<number, MappingForm>;
  onForms: Dispatch<SetStateAction<Record<number, MappingForm>>>;
}) {
  const sequence = isSequence(identification);
  return (
    <>
      {rows.map((r) => {
        const f = forms[r.id] ?? blank;
        const set = (patch: Partial<MappingForm>) =>
          onForms((all) => ({ ...all, [r.id]: { ...(all[r.id] ?? blank), ...patch } }));
        return (
          <Paper key={r.id} variant="outlined" sx={{ p: 1.5, mb: 1 }}>
            <Typography variant="body2" sx={{ mb: 1 }}>
              Row {r.id}: identifier {unknownText(r.identifier)}, type {unknownText(r.type)},{' '}
              {r.releases.length} original release rows
            </Typography>
            <Stack direction={{ xs: 'column', md: 'row' }} spacing={1}>
              <TextField
                select
                size="small"
                label="Interpretation"
                value={f.interpretation}
                onChange={(e) =>
                  set({ interpretation: e.target.value as MappingForm['interpretation'] })
                }
                sx={{ minWidth: 220 }}
              >
                <MenuItem value="">Not addressed</MenuItem>
                <MenuItem value="unresolved">Unresolved representation</MenuItem>
                <MenuItem value="not-an-acquisition">Not an acquisition</MenuItem>
                <MenuItem value="episode">
                  {sequence ? 'Canonical number' : 'Canonical episode'}
                </MenuItem>
              </TextField>
              {f.interpretation === 'episode' && (
                <TextField
                  size="small"
                  label={sequence ? 'Number' : 'Episode'}
                  placeholder={sequence ? '42' : 'S01E01'}
                  value={f.episode}
                  error={f.episode.length > 0 && !canonicalIdentifier(f.episode, identification)}
                  onChange={(e) => set({ episode: e.target.value.trim() })}
                />
              )}
              {f.interpretation && (
                <>
                  <TextField
                    size="small"
                    label="Basis"
                    value={f.basis}
                    onChange={(e) => set({ basis: e.target.value })}
                    sx={{ flex: 1 }}
                  />
                  <TextField
                    size="small"
                    label="Evidence references"
                    value={f.references}
                    onChange={(e) => set({ references: e.target.value })}
                    sx={{ flex: 1 }}
                  />
                </>
              )}
            </Stack>
          </Paper>
        );
      })}
    </>
  );
});

/**
 * Review of unsupported imported history. The original representation is shown apart from
 * any proposed interpretation; the server alone decides what the original rows support. A
 * confirmed reconciliation leaves history state unchanged and does not establish ordered history.
 */
export default function ReconciliationWorkflow({
  seriesId,
  evidence,
  canMutate,
  onChanged,
}: {
  seriesId: string;
  evidence: Evidence;
  canMutate: boolean;
  onChanged: () => void;
}) {
  const [page, setPage] = useState(1);
  const [representation, setRepresentation] = useState<Representation | null>(null);
  const [error, setError] = useState<NativeApiError | null>(null);
  const [forms, setForms] = useState<Record<number, MappingForm>>({});
  const [reason, setReason] = useState('');
  // The optional bounded coverage assessment: off until the operator asks for it.
  const [withCoverage, setWithCoverage] = useState(false);
  const [coverage, setCoverage] = useState<CoverageForm>(blankCoverage);
  const [preview, setPreview] = useState<{
    key: string;
    proposal: ReconciliationProposal;
    value: ReconciliationPreview;
  } | null>(null);
  const [previewError, setPreviewError] = useState<NativeApiError | null>(null);
  const [previewing, setPreviewing] = useState(false);
  const [acknowledged, setAcknowledged] = useState(false);
  const [recorded, setRecorded] = useState<string | null>(null);
  const request = useRef<{ key: string; revision: string; id: string } | null>(null);
  const confirmation = useConfirmation();
  const load = useCallback(
    async (signal?: AbortSignal) => {
      setError(null);
      try {
        const value = await nativeSeriesApi.representation(seriesId, page, signal);
        if (!signal?.aborted) setRepresentation(value);
      } catch (e) {
        if (!signal?.aborted) setError(asFailure(e));
      }
    },
    [seriesId, page],
  );
  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);
  const mappings: ReconciliationMapping[] = Object.entries(forms)
    .filter(([, f]) => f.interpretation)
    .map(([row, f]) => ({
      sourceRowId: Number(row),
      interpretation: f.interpretation as ReconciliationMapping['interpretation'],
      episode: f.interpretation === 'episode' ? f.episode : null,
      basis: f.basis,
      references: f.references
        .split(/[\n,]/)
        .map((s) => s.trim())
        .filter(Boolean),
    }))
    .sort((a, b) => a.sourceRowId - b.sourceRowId);
  const parts = withCoverage ? coverageParts(coverage) : null;
  const proposal: ReconciliationProposal = parts
    ? { seriesId, mappings, reason, ...parts }
    : { seriesId, mappings, reason };
  // Any change to a row, the reason, the cutoff, a channel, an exclusion or a statement
  // makes an earlier preview outdated.
  const key = JSON.stringify([withCoverage, proposal]);
  const invalid =
    !reason.trim() ||
    mappings.some(
      (m) =>
        !m.basis.trim() ||
        (m.interpretation === 'episode' &&
          !canonicalIdentifier(m.episode ?? '', representation?.identification)),
    ) ||
    (withCoverage && coverageIncomplete(coverage));
  async function runPreview() {
    setPreviewing(true);
    setPreviewError(null);
    setPreview(null);
    setAcknowledged(false);
    try {
      const value = await nativeSeriesApi.previewReconciliation(proposal);
      setPreview({ key, proposal, value });
      // Every channel the coverage policy requires gets its own form, unselected.
      if (withCoverage && value.coverage) {
        const required = value.coverage.requiredChannels;
        setCoverage((f) => withRequiredChannels(f, required));
      }
    } catch (e) {
      setPreviewError(asFailure(e));
    } finally {
      setPreviewing(false);
    }
  }
  async function confirm() {
    if (!preview || preview.key !== key || !preview.value.eligible) return;
    if (
      !request.current ||
      request.current.key !== preview.key ||
      request.current.revision !== preview.value.revision
    )
      request.current = {
        key: preview.key,
        revision: preview.value.revision,
        id: newRequestId('reconciliation'),
      };
    const id = request.current.id;
    const result = await confirmation.run(() =>
      nativeSeriesApi.confirmReconciliation(preview.proposal, preview.value.revision, id),
    );
    if (result?.value) {
      setRecorded(result.value.outcome);
      onChanged();
    } else if (result?.error?.kind === 'stale' || result?.error?.kind === 'concurrent') {
      setPreview(null);
      setPreviewError(result.error);
    }
  }
  return (
    <Stack spacing={2}>
      <Alert severity="info">
        A reconciliation records a reviewed interpretation of original imported rows. The server
        decides what each original row supports; references and classifications cannot override
        incompatible original semantics. A confirmed reconciliation does not change the history
        state, does not complete ordered history and does not qualify the series.
      </Alert>
      <Section title="Recorded reconciliations">
        {evidence.reconciliations.length === 0 ? (
          <Typography variant="body2" color="text.secondary">
            None recorded.
          </Typography>
        ) : (
          evidence.reconciliations.map((r) => (
            <Stack
              key={r.id}
              direction="row"
              spacing={1}
              alignItems="center"
              flexWrap="wrap"
              sx={{ gap: 1, mb: 0.5 }}
            >
              <Typography variant="body2">
                {r.id}, {new Date(r.confirmed).toLocaleString()}:
              </Typography>
              <StatusChip value={outcomeLabel(r.outcome)} />
              <StatusChip value={applicabilityLabel(r.applicability)} />
              <Typography variant="caption" color="text.secondary">
                History state unchanged
              </Typography>
            </Stack>
          ))
        )}
      </Section>
      <Section title="Original representation (as imported, unchanged)">
        {error && <FailureAlert error={error} onRetry={() => void load()} />}
        {!representation && !error && <LoadingState label="Reading the original representation" />}
        {representation && (
          <OriginalRepresentation value={representation} page={page} onPage={setPage} />
        )}
      </Section>
      {canMutate && representation && (
        <Section title="Proposed interpretation">
          <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>
            Rows you leave unaddressed stay unresolved. Interpretations are kept across row pages.
          </Typography>
          <MappingRows
            rows={representation.rows}
            identification={representation.identification}
            forms={forms}
            onForms={setForms}
          />
          <TextField
            size="small"
            fullWidth
            label="Reason for this reconciliation"
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            sx={{ my: 1 }}
          />
          <Paper variant="outlined" sx={{ p: 1.5, mb: 1 }}>
            <FormControlLabel
              control={
                <Checkbox
                  checked={withCoverage}
                  onChange={(e) => setWithCoverage(e.target.checked)}
                />
              }
              label="Also request a bounded historical coverage assessment (optional)"
            />
            <Typography variant="body2" color="text.secondary">
              The server assesses coverage of acquisitions strictly before a cutoff under the
              audited baseline policy. It needs every original row accounted for, no original row
              recording a download, and no external presence without chronology. Coverage does not
              establish an audited baseline, does not change the history state, does not complete
              ordered history and does not qualify the series.
            </Typography>
            {withCoverage && (
              <Stack spacing={2} sx={{ mt: 1.5 }}>
                <CoverageInputs
                  value={coverage}
                  onChange={setCoverage}
                  technicalChannels={
                    preview?.value.coverage?.technicalSources.map((t) => t.channel) ?? []
                  }
                  evidence={evidence}
                  purpose="reconciliation"
                />
              </Stack>
            )}
          </Paper>
          <Button
            variant="outlined"
            disabled={invalid || previewing || confirmation.busy}
            onClick={() => void runPreview()}
          >
            {previewing ? 'Previewing…' : 'Preview'}
          </Button>
          {previewError && (
            <Box sx={{ mt: 1 }}>
              <FailureAlert error={previewError} />
            </Box>
          )}
          {recorded && (
            <Alert severity="success" sx={{ mt: 1 }}>
              The reconciliation was recorded with outcome “{outcomeLabel(recorded).label}”. The
              history state is unchanged; this does not establish ordered release history.
            </Alert>
          )}
          {preview && !recorded && (
            <Paper variant="outlined" sx={{ p: 1.5, mt: 1.5 }} aria-label="Reconciliation preview">
              {preview.key !== key && (
                <Alert severity="warning">An input changed after the preview; preview again.</Alert>
              )}
              <Stack direction="row" spacing={1} alignItems="center" sx={{ mb: 1 }}>
                <Typography variant="subtitle2">Outcome</Typography>
                <StatusChip value={outcomeLabel(preview.value.outcome)} />
              </Stack>
              <Typography variant="body2">
                Server outcomes:{' '}
                {preview.value.outcomes.length
                  ? preview.value.outcomes.map((o) => outcomeLabel(o).label).join('; ')
                  : 'none'}
                .
              </Typography>
              <TableContainer>
                <Table size="small" aria-label="Outcome per original row">
                  <TableHead>
                    <TableRow>
                      {['Row', 'Interpretation', 'Outcome', 'Still unknown', 'Why'].map((h) => (
                        <TableCell key={h}>{h}</TableCell>
                      ))}
                    </TableRow>
                  </TableHead>
                  <TableBody>
                    {preview.value.rows.slice(0, 50).map((r) => (
                      <TableRow key={r.sourceRowId}>
                        <TableCell>{r.sourceRowId}</TableCell>
                        <TableCell>
                          {sentence(r.interpretation)}
                          {r.episode ? ` ${identifierText(r.episode)}` : ''}
                        </TableCell>
                        <TableCell>
                          <StatusChip value={outcomeLabel(r.outcome)} />
                        </TableCell>
                        <TableCell>
                          {r.unknown.length ? r.unknown.map(sentence).join(', ') : '—'}
                        </TableCell>
                        <TableCell>{r.reasons.map(sentence).join('; ')}</TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              </TableContainer>
              {preview.value.rows.length > 50 && (
                <Typography variant="caption">
                  First 50 of {preview.value.rows.length} rows shown.
                </Typography>
              )}
              <Typography variant="body2" sx={{ mt: 1 }}>
                External presence:{' '}
                {preview.value.presenceEpisodes.map(identifierText).join(', ') || 'none'} (presence
                only, never a release).
              </Typography>
              {preview.value.coverage ? (
                <Box sx={{ mt: 1 }} aria-label="Coverage assessment">
                  <Typography variant="subtitle2">
                    Coverage assessment, acquisitions strictly before {preview.proposal.cutoff}
                  </Typography>
                  <Typography variant="body2">
                    {preview.value.outcomes.includes('coverage-established')
                      ? 'Coverage established by the server.'
                      : 'Coverage not established.'}{' '}
                    {preview.value.coverage.dependsOnAttestation
                      ? 'It depends on operator attestation.'
                      : 'No channel depends on attestation.'}{' '}
                    It is not an audited baseline and leaves the history state unchanged.
                  </Typography>
                  {preview.value.coverage.refusals.length > 0 && (
                    <Typography variant="body2">
                      Coverage refusals: {preview.value.coverage.refusals.map(sentence).join('; ')}.
                    </Typography>
                  )}
                  {preview.value.coverage.channels.map((c) => (
                    <Stack
                      key={c.channel}
                      direction={{ xs: 'column', sm: 'row' }}
                      spacing={1}
                      alignItems={{ sm: 'center' }}
                      sx={{ py: 0.5 }}
                    >
                      <Typography variant="body2" sx={{ minWidth: 200 }}>
                        {standardChannels.find((s) => s.id === c.channel)?.label ?? c.channel}
                      </Typography>
                      <StatusChip value={basisLabel(c.basis)} />
                      <Typography variant="caption" color="text.secondary">
                        Inspected: {c.inspections.map(sentence).join('; ')}
                      </Typography>
                    </Stack>
                  ))}
                  <Typography variant="caption" display="block" color="text.secondary">
                    Technical findings:{' '}
                    {preview.value.coverage.technicalFindings.map(sentence).join('; ') || 'none'}.
                  </Typography>
                  {preview.value.coverage.requiredChannels.some(
                    (id) => !(preview.proposal.coverage ?? []).some((c) => c.id === id),
                  ) && (
                    <Alert severity="info" sx={{ my: 1 }}>
                      The server requires further channels; a form was added for each. Complete them
                      and preview again.
                    </Alert>
                  )}
                </Box>
              ) : (
                withCoverage || (
                  <Typography variant="body2" color="text.secondary">
                    No coverage assessment was requested.
                  </Typography>
                )
              )}
              {preview.value.receiptLimitations.length > 0 && (
                <Typography variant="body2">
                  Historical manual receipts (classifications, never history):{' '}
                  {preview.value.receiptLimitations.length}.
                </Typography>
              )}
              {preview.value.limitations.length > 0 && (
                <Typography variant="body2">
                  Limitations: {preview.value.limitations.map(sentence).join('; ')}.
                </Typography>
              )}
              {preview.value.contradictions.length > 0 && (
                <Alert severity="error">
                  Contradictions: {preview.value.contradictions.map(sentence).join('; ')}.
                </Alert>
              )}
              {preview.value.eligible ? (
                preview.key === key && (
                  <Box sx={{ mt: 1 }}>
                    <FormControlLabel
                      control={
                        <Checkbox
                          checked={acknowledged}
                          onChange={(e) => setAcknowledged(e.target.checked)}
                        />
                      }
                      label="I record this reviewed interpretation. The history state stays unchanged and nothing is qualified."
                    />
                    {confirmation.error && confirmation.error.kind !== 'outcome-unknown' && (
                      <FailureAlert error={confirmation.error} />
                    )}
                    {confirmation.uncertain && (
                      <UncertainOutcome
                        onRefresh={() => {
                          confirmation.settle();
                          setPreview(null);
                          onChanged();
                        }}
                      />
                    )}
                    <Button
                      variant="contained"
                      disabled={!acknowledged || confirmation.busy || confirmation.uncertain}
                      onClick={() => void confirm()}
                    >
                      {confirmation.busy ? 'Recording…' : 'Record reconciliation'}
                    </Button>
                  </Box>
                )
              ) : (
                <Alert severity="warning" sx={{ mt: 1 }}>
                  Not confirmable:{' '}
                  {preview.value.refusals.map(sentence).join('; ') ||
                    sentence(preview.value.outcome)}
                  . The evidence gaps stay as they are; nothing is fabricated.
                </Alert>
              )}
            </Paper>
          )}
        </Section>
      )}
    </Stack>
  );
}
