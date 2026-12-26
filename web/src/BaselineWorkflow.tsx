import {
  Alert,
  Box,
  Button,
  Checkbox,
  Divider,
  FormControlLabel,
  Paper,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { useMemo, useRef, useState } from 'react';
import {
  nativeSeriesApi,
  newRequestId,
  type BaselinePreview,
  type BaselineProposal,
  type Evidence,
  type NativeApiError,
} from './nativeSeriesApi';
import { basisLabel, sentence } from './nativeSeriesPresentation';
import {
  FailureAlert,
  Section,
  StatusChip,
  UncertainOutcome,
  asFailure,
  useConfirmation,
} from './NativeSeriesCommon';
import {
  CoverageInputs,
  blankCoverage,
  coverageIncomplete,
  coverageParts,
  standardChannels,
  withRequiredChannels,
  type CoverageForm,
} from './CoverageInputs';

// The coverage inputs are shared with the reconciliation coverage assessment (S9.1 Stage 8 final R3).
export {
  cutoffInstant,
  exclusionStatement,
  knowledgeStatement,
  standardChannels,
} from './CoverageInputs';

export type BaselineMode =
  | { kind: 'establish' }
  | { kind: 'supersede'; supersedes: string; invalidations: string[] };

/**
 * The guided audited-baseline workflow (and its supersession). The server alone decides
 * coverage, eligibility and refusals. A preview binds the exact proposal; any change to an
 * input invalidates it; confirmation reuses the exact previewed proposal, revision and
 * request identity, and never obtains a replacement preview by itself.
 */
export default function BaselineWorkflow({
  seriesId,
  mode,
  evidence,
  onDone,
  onCancel,
}: {
  seriesId: string;
  mode: BaselineMode;
  evidence: Evidence | null;
  onDone: () => void;
  onCancel: () => void;
}) {
  const [coverage, setCoverage] = useState<CoverageForm>(blankCoverage);
  const [reason, setReason] = useState('');
  const [resolution, setResolution] = useState<string[]>(
    mode.kind === 'supersede' ? mode.invalidations.map(() => '') : [],
  );
  const [supersessionReason, setSupersessionReason] = useState('');
  const [previewing, setPreviewing] = useState(false);
  const [preview, setPreview] = useState<{
    value: BaselinePreview;
    proposal: BaselineProposal;
    key: string;
  } | null>(null);
  const [previewError, setPreviewError] = useState<NativeApiError | null>(null);
  const [acknowledged, setAcknowledged] = useState(false);
  const [done, setDone] = useState<{ id: string; repeated: boolean } | null>(null);
  const request = useRef<{ key: string; revision: string; id: string } | null>(null);
  const confirmation = useConfirmation();
  const proposal: BaselineProposal | null = useMemo(() => {
    const parts = coverageParts(coverage);
    return parts ? { seriesId, ...parts, reason } : null;
  }, [coverage, seriesId, reason]);
  const body =
    proposal && mode.kind === 'supersede'
      ? {
          seriesId,
          supersedes: mode.supersedes,
          replacement: proposal,
          reason: supersessionReason,
          resolution,
        }
      : proposal;
  const key = JSON.stringify(body);
  // A preview binds the exact input it was made of; any change makes it outdated.
  const outdated = preview !== null && preview.key !== key;
  const incomplete =
    !proposal ||
    !reason.trim() ||
    coverageIncomplete(coverage) ||
    (mode.kind === 'supersede' &&
      (!supersessionReason.trim() || resolution.some((r) => !r.trim())));

  async function runPreview() {
    if (!body || !proposal) return;
    setPreviewing(true);
    setPreviewError(null);
    setPreview(null);
    setAcknowledged(false);
    try {
      const value =
        mode.kind === 'supersede'
          ? await nativeSeriesApi.previewSupersession(
              body as Parameters<typeof nativeSeriesApi.previewSupersession>[0],
            )
          : await nativeSeriesApi.previewBaseline(proposal);
      setPreview({ value, proposal, key });
      // Every channel the server requires gets its own form, unselected.
      setCoverage((f) => withRequiredChannels(f, value.requiredChannels));
    } catch (e) {
      setPreviewError(asFailure(e));
    } finally {
      setPreviewing(false);
    }
  }

  async function confirm() {
    if (!preview || outdated || !preview.value.eligible) return;
    const previewed = JSON.parse(preview.key) as typeof body;
    // The same proposal and revision keep the same request identity (idempotent repetition).
    if (
      !request.current ||
      request.current.key !== preview.key ||
      request.current.revision !== preview.value.revision
    )
      request.current = {
        key: preview.key,
        revision: preview.value.revision,
        id: newRequestId(mode.kind === 'supersede' ? 'supersede' : 'baseline'),
      };
    const id = request.current.id;
    const result = await confirmation.run(() =>
      mode.kind === 'supersede'
        ? nativeSeriesApi.confirmSupersession(
            previewed as Parameters<typeof nativeSeriesApi.confirmSupersession>[0],
            preview.value.revision,
            id,
          )
        : nativeSeriesApi.confirmBaseline(
            previewed as BaselineProposal,
            preview.value.revision,
            id,
          ),
    );
    if (result?.value) {
      setDone({ id: result.value.baselineId, repeated: result.value.repeated });
      onDone();
    } else if (result?.error?.kind === 'stale' || result?.error?.kind === 'concurrent') {
      // A stale preview describes evidence that no longer holds: it cannot be confirmed.
      setPreview(null);
      setPreviewError(result.error);
    }
  }

  if (done)
    return (
      <Alert
        severity="success"
        action={
          <Button color="inherit" size="small" onClick={onCancel}>
            Close
          </Button>
        }
      >
        {mode.kind === 'supersede' ? 'The replacement baseline' : 'The audited baseline'} {done.id}{' '}
        {done.repeated ? 'was already recorded by this request' : 'was recorded'}. It concerns
        acquisitions strictly before the cutoff; later application activity is kept and the series
        is not described as empty. Nothing was activated.
        {mode.kind === 'supersede' &&
          ' The earlier member, its audit and its invalidations stay visible and never become current again.'}
      </Alert>
    );

  return (
    <Stack spacing={2}>
      <Alert severity="info">
        {mode.kind === 'supersede'
          ? 'Supersession records a replacement interpretation of the current, challenged member. The original audit, its invalidations and all later application activity stay. The replacement needs a fresh eligible preview; when every recorded challenge is a precautionary review fence, the server decides after a complete fresh assessment whether the same interpretation may be re-established.'
          : 'An audited baseline records bounded knowledge of acquisitions strictly before a cutoff. It is not universal absence, and it never hides later application activity.'}
      </Alert>
      {mode.kind === 'supersede' && (
        <Section title="Challenges of the current member">
          {mode.invalidations.map((reasonCode, i) => (
            <TextField
              key={reasonCode + i}
              size="small"
              fullWidth
              sx={{ mb: 1 }}
              label={`How the replacement resolves “${sentence(reasonCode)}”`}
              value={resolution[i]}
              onChange={(e) =>
                setResolution((r) => r.map((v, j) => (j === i ? e.target.value : v)))
              }
            />
          ))}
          <TextField
            size="small"
            fullWidth
            label="Reason for the replacement"
            value={supersessionReason}
            onChange={(e) => setSupersessionReason(e.target.value)}
          />
        </Section>
      )}
      <CoverageInputs
        value={coverage}
        onChange={setCoverage}
        technicalChannels={preview?.value.technicalSources.map((t) => t.channel) ?? []}
        evidence={evidence}
        purpose="baseline"
      />
      <TextField
        size="small"
        label="Reason for this baseline"
        multiline
        minRows={2}
        value={reason}
        onChange={(e) => setReason(e.target.value)}
      />
      <Divider />
      <Stack direction="row" spacing={1}>
        <Button
          variant="outlined"
          disabled={incomplete || previewing || confirmation.busy}
          onClick={() => void runPreview()}
        >
          {previewing ? 'Previewing…' : 'Preview'}
        </Button>
        <Button color="inherit" onClick={onCancel} disabled={confirmation.busy}>
          Cancel
        </Button>
      </Stack>
      {incomplete && (
        <Typography variant="caption" color="text.secondary">
          A preview needs an explicit cutoff, a reason, and for every channel a disposition,
          availability, scope and at least one reference
          {mode.kind === 'supersede' ? ', and a resolution of every challenge' : ''}.
        </Typography>
      )}
      {previewError && <FailureAlert error={previewError} />}
      {preview && (
        <Paper variant="outlined" sx={{ p: 2 }} aria-label="Preview">
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            Preview {preview.value.revision.slice(0, 12)}
          </Typography>
          {outdated && (
            <Alert severity="warning" sx={{ my: 1 }}>
              An input changed after this preview. It no longer describes what would be confirmed;
              preview again.
            </Alert>
          )}
          {preview.value.eligible ? (
            <Alert severity="success" sx={{ my: 1 }}>
              Eligible: the server found no refusal. Review the summary below before confirming.
            </Alert>
          ) : (
            <Alert severity="error" sx={{ my: 1 }}>
              Refused: {preview.value.refusals.map(sentence).join('; ')}. A refused preview cannot
              be confirmed.
            </Alert>
          )}
          <Typography variant="body2">
            Cutoff {preview.proposal.cutoff}: acquisitions strictly before it.{' '}
            {preview.value.dependsOnAttestation
              ? 'This baseline depends on operator attestation.'
              : 'No channel depends on attestation.'}{' '}
            Exclusions: {preview.proposal.exclusions.length}.
          </Typography>
          {preview.value.supersededInvalidations && (
            <Typography variant="body2">
              Supersedes {preview.value.supersedes}; recorded challenges:{' '}
              {preview.value.supersededInvalidations.map(sentence).join('; ') || 'none'}.
            </Typography>
          )}
          <Box sx={{ mt: 1 }}>
            {preview.value.channels.map((c) => (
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
          </Box>
          {preview.value.requiredChannels.some(
            (id) => !preview.proposal.coverage.some((c) => c.id === id),
          ) && (
            <Alert severity="info" sx={{ my: 1 }}>
              The server requires further channels; a form was added for each. Complete them and
              preview again.
            </Alert>
          )}
          <Typography variant="caption" display="block" color="text.secondary">
            Technical findings: {preview.value.technicalFindings.map(sentence).join('; ')}.
          </Typography>
          {preview.value.eligible && !outdated && (
            <Box sx={{ mt: 1.5 }}>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={acknowledged}
                    onChange={(e) => setAcknowledged(e.target.checked)}
                  />
                }
                label="I confirm this audited baseline exactly as previewed. It is bounded knowledge, not universal absence, and activates nothing."
              />
              {confirmation.error && confirmation.error.kind !== 'outcome-unknown' && (
                <FailureAlert error={confirmation.error} />
              )}
              {confirmation.uncertain && (
                <UncertainOutcome
                  onRefresh={() => {
                    confirmation.settle();
                    setPreview(null);
                    onDone();
                  }}
                />
              )}
              <Button
                variant="contained"
                sx={{ mt: 1 }}
                disabled={!acknowledged || confirmation.busy || confirmation.uncertain}
                onClick={() => void confirm()}
              >
                {confirmation.busy
                  ? 'Confirming…'
                  : mode.kind === 'supersede'
                    ? 'Confirm supersession'
                    : 'Confirm baseline'}
              </Button>
            </Box>
          )}
        </Paper>
      )}
    </Stack>
  );
}
