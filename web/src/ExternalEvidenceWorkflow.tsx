import {
  Alert,
  Box,
  Button,
  Checkbox,
  FormControlLabel,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { useRef, useState } from 'react';
import {
  nativeSeriesApi,
  newRequestId,
  type Evidence,
  type ExternalProposal,
  type FilesystemPreview,
  type NativeApiError,
} from './nativeSeriesApi';
import { externalKindLabel, sentence } from './nativeSeriesPresentation';
import {
  Bounded,
  FailureAlert,
  Section,
  StatusChip,
  UncertainOutcome,
  asFailure,
  useConfirmation,
} from './NativeSeriesCommon';
import { canonicalIdentifier, identifierText, isSequence } from './releaseIdentifiers';

const opaque = (value: string) => /^[A-Za-z0-9_.:-]{1,128}$/.test(value);

type ExternalRecord = Evidence['externalEpisodeEvidence'][number];

function StatusChange({
  seriesId,
  record,
  others,
  onChanged,
}: {
  seriesId: string;
  record: ExternalRecord;
  others: ExternalRecord[];
  onChanged: () => void;
}) {
  const [status, setStatus] = useState<'' | 'disputed' | 'withdrawn' | 'superseded'>('');
  const [supersededBy, setSupersededBy] = useState('');
  const [reason, setReason] = useState('');
  const [acknowledged, setAcknowledged] = useState(false);
  const [done, setDone] = useState(false);
  const request = useRef<{ key: string; id: string } | null>(null);
  const confirmation = useConfirmation();
  const replacements = others.filter((o) => o.id !== record.id && o.episode === record.episode);
  async function submit() {
    if (!status) return;
    const body = {
      seriesId,
      evidenceId: record.id,
      status,
      supersededBy: status === 'superseded' ? supersededBy : null,
      reason,
      revision: record.statusRevision,
    };
    const key = JSON.stringify(body);
    if (!request.current || request.current.key !== key)
      request.current = { key, id: newRequestId('external-status') };
    const id = request.current.id;
    const result = await confirmation.run(() =>
      nativeSeriesApi.changeExternalStatus({ ...body, requestId: id }),
    );
    if (result?.value) {
      setDone(true);
      onChanged();
    }
  }
  if (done)
    return <Alert severity="success">The status change was recorded; earlier statuses stay.</Alert>;
  return (
    <Stack spacing={1} sx={{ mt: 1 }}>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1}>
        <TextField
          select
          size="small"
          label="Change status"
          value={status}
          onChange={(e) => {
            setStatus(e.target.value as typeof status);
            setAcknowledged(false);
          }}
          sx={{ minWidth: 200 }}
        >
          <MenuItem value="disputed">Disputed</MenuItem>
          <MenuItem value="withdrawn">Withdrawn</MenuItem>
          <MenuItem value="superseded" disabled={replacements.length === 0}>
            Superseded by other evidence of {identifierText(record.episode)}
          </MenuItem>
        </TextField>
        {status === 'superseded' && (
          <TextField
            select
            size="small"
            label="Superseded by"
            value={supersededBy}
            onChange={(e) => setSupersededBy(e.target.value)}
            sx={{ minWidth: 220 }}
          >
            {replacements.map((o) => (
              <MenuItem key={o.id} value={o.id}>
                {o.id} ({externalKindLabel(o.kind).label})
              </MenuItem>
            ))}
          </TextField>
        )}
      </Stack>
      {status && (
        <>
          <TextField
            size="small"
            label="Reason"
            value={reason}
            onChange={(e) => setReason(e.target.value)}
          />
          <Typography variant="caption" color="text.secondary">
            The evidence and its earlier statuses are kept; nothing is deleted. A status change may
            make a reconciliation outdated and the historical reference and qualification
            inapplicable.
          </Typography>
          <FormControlLabel
            control={
              <Checkbox
                checked={acknowledged}
                onChange={(e) => setAcknowledged(e.target.checked)}
              />
            }
            label={`I record this evidence as ${status}.`}
          />
          {confirmation.error && confirmation.error.kind !== 'outcome-unknown' && (
            <FailureAlert error={confirmation.error} />
          )}
          {confirmation.uncertain && (
            <UncertainOutcome
              onRefresh={() => {
                confirmation.settle();
                onChanged();
              }}
            />
          )}
          <Button
            size="small"
            variant="contained"
            sx={{ alignSelf: 'flex-start' }}
            disabled={
              !acknowledged ||
              !reason.trim() ||
              (status === 'superseded' && !supersededBy) ||
              confirmation.busy ||
              confirmation.uncertain
            }
            onClick={() => void submit()}
          >
            {confirmation.busy ? 'Recording…' : 'Record status change'}
          </Button>
        </>
      )}
    </Stack>
  );
}

function FilesystemInspection({
  seriesId,
  scopes,
  onChanged,
}: {
  seriesId: string;
  scopes: Evidence['filesystemScopes'];
  onChanged: () => void;
}) {
  const [taskId, setTaskId] = useState('');
  const [preview, setPreview] = useState<{ taskId: string; value: FilesystemPreview } | null>(null);
  const [error, setError] = useState<NativeApiError | null>(null);
  const [inspecting, setInspecting] = useState(false);
  const [acknowledged, setAcknowledged] = useState(false);
  const [recorded, setRecorded] = useState<number | null>(null);
  const request = useRef<{ revision: string; id: string } | null>(null);
  const confirmation = useConfirmation();
  if (scopes === null)
    return (
      <Alert severity="warning">
        The configuration cannot be read, so the configured filesystem scopes are unknown.
      </Alert>
    );
  if (scopes.length === 0)
    return (
      <Typography variant="body2" color="text.secondary">
        No configured task naming this series checks existing files, so there is no filesystem scope
        to inspect. No other path can be inspected from here.
      </Typography>
    );
  async function inspect() {
    setInspecting(true);
    setError(null);
    setPreview(null);
    setAcknowledged(false);
    try {
      setPreview({ taskId, value: await nativeSeriesApi.previewFilesystem(seriesId, taskId) });
    } catch (e) {
      setError(asFailure(e));
    } finally {
      setInspecting(false);
    }
  }
  async function record() {
    if (!preview) return;
    if (!request.current || request.current.revision !== preview.value.revision)
      request.current = { revision: preview.value.revision, id: newRequestId('filesystem') };
    const id = request.current.id;
    const result = await confirmation.run(() =>
      nativeSeriesApi.confirmFilesystem(seriesId, preview.taskId, preview.value.revision, id),
    );
    if (result?.value) {
      setRecorded(result.value.evidenceIds.length);
      onChanged();
    } else if (result?.error?.kind === 'stale') setPreview(null);
  }
  return (
    <Stack spacing={1.5}>
      <Typography variant="body2" color="text.secondary">
        A bounded inspection of a configured task's filesystem scope. It can establish that an
        episode file is present; it cannot establish universal historical absence, an acquisition,
        its time or release attributes. A missing or unreadable directory is unavailable, not empty.
      </Typography>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1}>
        <TextField
          select
          size="small"
          label="Configured task scope"
          value={taskId}
          onChange={(e) => {
            setTaskId(e.target.value);
            setPreview(null);
          }}
          sx={{ minWidth: 240 }}
        >
          {scopes.map((s) => (
            <MenuItem key={s.taskId} value={s.taskId}>
              {s.task}
            </MenuItem>
          ))}
        </TextField>
        <Button variant="outlined" disabled={!taskId || inspecting} onClick={() => void inspect()}>
          {inspecting ? 'Inspecting…' : 'Inspect'}
        </Button>
      </Stack>
      {error && <FailureAlert error={error} />}
      {recorded !== null && (
        <Alert severity="success">
          {recorded} episode presence records were recorded as filesystem presence: not
          acquisitions, with unknown attributes.
        </Alert>
      )}
      {preview && recorded === null && (
        <Paper variant="outlined" sx={{ p: 1.5 }}>
          <Typography variant="body2">
            Unambiguous presence:{' '}
            {preview.value.episodes.length
              ? preview.value.episodes.map(identifierText).join(', ')
              : 'none'}
            .
          </Typography>
          <Typography variant="body2">
            Evidence gaps:{' '}
            {preview.value.gaps.length ? preview.value.gaps.map(sentence).join('; ') : 'none found'}
            . Ambiguous identity or episode stays a gap and is never recorded.
          </Typography>
          <Typography variant="caption" color="text.secondary" display="block">
            Provenance: {sentence(preview.value.provenance)}. Historical absence established: no.
          </Typography>
          {preview.value.canRecord ? (
            <>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={acknowledged}
                    onChange={(e) => setAcknowledged(e.target.checked)}
                  />
                }
                label="Record this exact inspection as episode presence only."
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
                size="small"
                variant="contained"
                disabled={!acknowledged || confirmation.busy || confirmation.uncertain}
                onClick={() => void record()}
              >
                {confirmation.busy ? 'Recording…' : 'Record presence'}
              </Button>
            </>
          ) : (
            <Typography variant="body2">Nothing unambiguous to record.</Typography>
          )}
        </Paper>
      )}
    </Stack>
  );
}

function OperatorEvidence({
  seriesId,
  identification,
  onChanged,
}: {
  seriesId: string;
  identification: string;
  onChanged: () => void;
}) {
  const sequence = isSequence(identification);
  const [kind, setKind] = useState<'' | 'operator-presence' | 'operator-acquisition'>('');
  const [episode, setEpisode] = useState('');
  const [source, setSource] = useState('');
  const [statement, setStatement] = useState('');
  const [reason, setReason] = useState('');
  const [quality, setQuality] = useState('');
  const [proper, setProper] = useState('');
  const [preview, setPreview] = useState<{
    key: string;
    proposal: ExternalProposal;
    revision: string;
  } | null>(null);
  const [error, setError] = useState<NativeApiError | null>(null);
  const [acknowledged, setAcknowledged] = useState(false);
  const [recorded, setRecorded] = useState(false);
  const request = useRef<{ key: string; revision: string; id: string } | null>(null);
  const confirmation = useConfirmation();
  const properCount = proper.trim() === '' ? null : Number(proper);
  const proposal: ExternalProposal | null = kind
    ? {
        seriesId,
        episode,
        kind,
        source,
        statement,
        reason,
        quality: quality.trim() || null,
        properCount,
      }
    : null;
  const key = JSON.stringify(proposal);
  const problems = [
    !kind && 'choose the kind of evidence',
    !canonicalIdentifier(episode, identification) &&
      (sequence ? 'a number without leading zeros' : 'an episode in the form S01E07'),
    !opaque(source) && 'a source reference of letters, digits and . _ : -',
    statement.trim().length < 10 && 'your own statement',
    !reason.trim() && 'a reason',
    properCount !== null &&
      (!Number.isInteger(properCount) || properCount < 0 || properCount > 100) &&
      'a proper count from 0 to 100, or none',
  ].filter(Boolean) as string[];
  async function runPreview() {
    if (!proposal) return;
    setError(null);
    setPreview(null);
    setAcknowledged(false);
    try {
      const value = await nativeSeriesApi.previewExternal(proposal);
      setPreview({ key, proposal, revision: value.revision });
    } catch (e) {
      setError(asFailure(e));
    }
  }
  async function confirm() {
    if (!preview || preview.key !== key) return;
    if (
      !request.current ||
      request.current.key !== preview.key ||
      request.current.revision !== preview.revision
    )
      request.current = {
        key: preview.key,
        revision: preview.revision,
        id: newRequestId('external'),
      };
    const id = request.current.id;
    const result = await confirmation.run(() =>
      nativeSeriesApi.confirmExternal(preview.proposal, preview.revision, id),
    );
    if (result?.value) {
      setRecorded(true);
      onChanged();
    } else if (result?.error?.kind === 'stale') setPreview(null);
  }
  if (recorded)
    return (
      <Alert severity="success">
        The evidence was recorded as operator attested. Its acquisition time is unknown; it is
        unordered and does not establish historical completeness.
      </Alert>
    );
  return (
    <Stack spacing={1.5}>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1}>
        <TextField
          select
          size="small"
          label="Kind of evidence"
          value={kind}
          onChange={(e) => setKind(e.target.value as typeof kind)}
          sx={{ minWidth: 260 }}
        >
          <MenuItem value="operator-presence">Operator attested presence</MenuItem>
          <MenuItem value="operator-acquisition">Operator attested acquisition</MenuItem>
        </TextField>
        <TextField
          size="small"
          label={sequence ? 'Number' : 'Episode'}
          placeholder={sequence ? '42' : 'S01E07'}
          value={episode}
          onChange={(e) => setEpisode(e.target.value.trim())}
          error={episode.length > 0 && !canonicalIdentifier(episode, identification)}
        />
        <TextField
          size="small"
          label="Source reference"
          value={source}
          onChange={(e) => setSource(e.target.value.trim())}
          error={source.length > 0 && !opaque(source)}
        />
      </Stack>
      <TextField
        size="small"
        label="Your statement"
        helperText="Write what you attest, in your own words. It is recorded as an attestation, not as technical verification."
        multiline
        minRows={2}
        value={statement}
        onChange={(e) => setStatement(e.target.value)}
      />
      <TextField
        size="small"
        label="Reason"
        value={reason}
        onChange={(e) => setReason(e.target.value)}
      />
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1}>
        <TextField
          size="small"
          label="Quality (attested, optional)"
          helperText="Leave empty when unknown; nothing is inferred."
          value={quality}
          onChange={(e) => setQuality(e.target.value)}
        />
        <TextField
          size="small"
          label="Proper count (attested, optional)"
          helperText="Leave empty when unknown."
          value={proper}
          onChange={(e) => setProper(e.target.value)}
        />
      </Stack>
      <Typography variant="caption" color="text.secondary">
        No acquisition time can be recorded: a claimed time is not an independently verified
        chronology, so the server refuses one.
      </Typography>
      {problems.length > 0 && (
        <Typography variant="caption" color="text.secondary">
          Still needed: {problems.join('; ')}.
        </Typography>
      )}
      <Button
        variant="outlined"
        sx={{ alignSelf: 'flex-start' }}
        disabled={problems.length > 0 || confirmation.busy}
        onClick={() => void runPreview()}
      >
        Preview
      </Button>
      {error && <FailureAlert error={error} />}
      {preview && (
        <Paper variant="outlined" sx={{ p: 1.5 }}>
          {preview.key !== key ? (
            <Alert severity="warning">An input changed after the preview; preview again.</Alert>
          ) : (
            <>
              <Typography variant="body2">
                Basis: operator attested. Acquisition time: unknown. Historical completeness:
                unchanged.{' '}
                {preview.proposal.quality
                  ? `Quality ${preview.proposal.quality} (attested). `
                  : 'Quality unknown. '}
                {preview.proposal.properCount !== null && preview.proposal.properCount !== undefined
                  ? `Proper count ${preview.proposal.properCount} (attested).`
                  : 'Proper count unknown.'}
              </Typography>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={acknowledged}
                    onChange={(e) => setAcknowledged(e.target.checked)}
                  />
                }
                label="I record this attestation exactly as previewed."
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
                size="small"
                variant="contained"
                disabled={!acknowledged || confirmation.busy || confirmation.uncertain}
                onClick={() => void confirm()}
              >
                {confirmation.busy ? 'Recording…' : 'Record attestation'}
              </Button>
            </>
          )}
        </Paper>
      )}
    </Stack>
  );
}

export default function ExternalEvidenceWorkflow({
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
  const records = evidence.externalEpisodeEvidence;
  return (
    <Stack spacing={1}>
      <Alert severity="info">
        External evidence is kept apart from release history: filesystem presence is not an
        acquisition, an operator attestation is not technical verification, and neither is an
        ordered release or a completed download. Recorded evidence is never deleted.
      </Alert>
      <Section title={`Recorded external evidence (${records.length})`}>
        <Bounded
          items={records}
          label="Evidence"
          empty="No external episode evidence is recorded."
          render={(r) => {
            const current = r.statuses.length ? r.statuses[r.statuses.length - 1].status : null;
            return (
              <Paper key={r.id} variant="outlined" sx={{ p: 1.5, mb: 1 }}>
                <Stack
                  direction="row"
                  spacing={1}
                  alignItems="center"
                  flexWrap="wrap"
                  sx={{ gap: 1 }}
                >
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>
                    {identifierText(r.episode)}
                  </Typography>
                  <StatusChip value={externalKindLabel(r.kind)} />
                  <StatusChip
                    value={
                      current
                        ? { label: `Status: ${current}`, tone: 'warning', known: true }
                        : { label: 'Status: recorded', tone: 'default', known: true }
                    }
                  />
                </Stack>
                <Typography variant="caption" display="block">
                  Recorded {new Date(r.recorded).toLocaleString()}; acquired{' '}
                  {r.acquired ? new Date(r.acquired).toLocaleString() : 'unknown (not established)'}
                  ; quality {r.quality ?? 'unknown'}; proper count {r.properCount ?? 'unknown'};
                  attributes {sentence(r.attributeBasis)}
                  {r.fingerprint ? `; reference ${r.fingerprint.slice(0, 12)}` : ''}.
                </Typography>
                {r.statuses.length > 0 && (
                  <Box component="ol" sx={{ m: 0, pl: 3 }}>
                    {r.statuses.map((s) => (
                      <Typography component="li" variant="caption" key={s.id}>
                        {new Date(s.recorded).toLocaleString()}: {s.status}
                        {s.supersededBy ? ` by ${s.supersededBy}` : ''}
                      </Typography>
                    ))}
                  </Box>
                )}
                {canMutate && (
                  <StatusChange
                    seriesId={seriesId}
                    record={r}
                    others={records}
                    onChanged={onChanged}
                  />
                )}
              </Paper>
            );
          }}
        />
      </Section>
      {canMutate ? (
        <>
          <Section title="Inspect a configured filesystem scope">
            <FilesystemInspection
              seriesId={seriesId}
              scopes={evidence.filesystemScopes}
              onChanged={onChanged}
            />
          </Section>
          <Section title="Record operator evidence">
            <OperatorEvidence
              seriesId={seriesId}
              identification={evidence.identification}
              onChanged={onChanged}
            />
          </Section>
        </>
      ) : (
        <Alert severity="info">Recording external evidence needs a listed recovery operator.</Alert>
      )}
    </Stack>
  );
}
