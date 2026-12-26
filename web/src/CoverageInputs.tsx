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
import { memo, useCallback, type Dispatch, type SetStateAction } from 'react';
import type { CoverageChannel, Evidence, HistoricalExclusion } from './nativeSeriesApi';
import { sentence } from './nativeSeriesPresentation';
import { Section } from './NativeSeriesCommon';

/**
 * The bounded historical coverage inputs shared by the audited baseline and the optional
 * coverage assessment of a reconciliation (S9.1 Stage 8 final R3): one implementation of the
 * cutoff, the per-channel dispositions with their explicit statements, and the historical
 * exclusions. The server validates both with the same baseline policy; nothing here decides
 * coverage, and no statement is ever made on the operator's behalf.
 */

/** The exact statements the server requires. They are shown, and sent only when acknowledged. */
export const knowledgeStatement =
  'I have sufficient knowledge of this defined channel and know of no relevant acquisitions strictly before the specified cutoff.';
export const exclusionStatement =
  'I have sufficient knowledge to attest that this exact execution and entry do not concern the target series or any applicable canonical or alternate name.';

export const standardChannels: { id: string; label: string; help: string }[] = [
  {
    id: 'python',
    label: 'Python historical sources',
    help: 'The configured Python database. Its current snapshot need not retain every series it ever held.',
  },
  {
    id: 'ledger',
    label: 'Application execution ledger',
    help: 'Retained execution receipts and submission intents. It retains only what happened after it existed.',
  },
  {
    id: 'activity',
    label: 'Original application activity',
    help: 'Retained original observations. Activity predating durable observation left no records.',
  },
  {
    id: 'manual',
    label: 'Historical manual acquisitions',
    help: 'Manual additions outside configured tasks.',
  },
  { id: 'external', label: 'External media', help: 'Media acquired outside this application.' },
  {
    id: 'other',
    label: 'Other channels',
    help: 'Any other way the series could have been acquired.',
  },
];

export type ChannelForm = {
  id: string;
  disposition: string;
  availability: string;
  scope: string;
  references: string;
  knowledgeBasis: string;
  technicalLimitation: string;
  limitations: string;
  contradictions: string;
  acknowledged: boolean;
  sufficient: boolean;
};
export type ExclusionForm = {
  executionId: string;
  entryId: string;
  knowledgeBasis: string;
  references: string;
  acknowledged: boolean;
  sufficient: boolean;
};
export type CoverageForm = {
  cutoff: string;
  zone: 'local' | 'utc';
  channels: ChannelForm[];
  exclusions: ExclusionForm[];
};

export const blankChannel = (id: string): ChannelForm => ({
  id,
  disposition: '',
  availability: '',
  scope: '',
  references: '',
  knowledgeBasis: '',
  technicalLimitation: '',
  limitations: '',
  contradictions: '',
  acknowledged: false,
  sufficient: false,
});
const blankExclusion = (executionId = '', entryId = ''): ExclusionForm => ({
  executionId,
  entryId,
  knowledgeBasis: '',
  references: '',
  acknowledged: false,
  sufficient: false,
});

/** Nothing preselected: no cutoff, no disposition, no statement. */
export const blankCoverage = (): CoverageForm => ({
  cutoff: '',
  zone: 'local',
  channels: standardChannels.map((c) => blankChannel(c.id)),
  exclusions: [],
});

export const lines = (text: string) =>
  text
    .split(/[\n,]/)
    .map((s) => s.trim())
    .filter(Boolean);

const dispositions: [string, string][] = [
  ['technical', 'Technical: established by a server source'],
  ['attested', 'Operator attested coverage'],
  ['not-applicable', 'Operator attested: not applicable'],
  ['unknown', 'Unknown coverage'],
  ['temporarily-unavailable', 'Evidence temporarily unavailable'],
  ['contradictory', 'Contradictory evidence'],
];
const availabilities: [string, string][] = [
  ['available', 'Available now'],
  ['historically-unavailable', 'No longer retained'],
  ['not-applicable', 'Not applicable to this series'],
  ['temporarily-unavailable', 'Temporarily unavailable'],
  ['unknown', 'Unknown'],
];

/**
 * The cutoff as entered and as sent: the entered wall time is read in the chosen zone and sent
 * as one exact UTC instant, which is shown before preview.
 */
export function cutoffInstant(value: string, zone: 'local' | 'utc'): string | null {
  if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(value)) return null;
  const date = new Date(zone === 'utc' ? value + ':00Z' : value);
  return Number.isNaN(date.getTime()) ? null : date.toISOString();
}

/** The proposal parts of a coverage form, exactly as sent; null without an explicit cutoff. */
export function coverageParts(
  form: CoverageForm,
): { cutoff: string; coverage: CoverageChannel[]; exclusions: HistoricalExclusion[] } | null {
  const instant = cutoffInstant(form.cutoff, form.zone);
  if (!instant) return null;
  return {
    cutoff: instant,
    coverage: form.channels.map<CoverageChannel>((c) => ({
      id: c.id,
      disposition: c.disposition || 'unknown',
      availability: c.availability || 'unknown',
      scope: c.scope,
      through: instant,
      references: lines(c.references),
      knowledgeBasis: c.knowledgeBasis,
      // Sent only when the operator made it; never filled in on their behalf.
      statement: c.acknowledged ? knowledgeStatement : '',
      sufficientKnowledge: c.sufficient,
      technicalLimitation: c.technicalLimitation,
      limitations: lines(c.limitations),
      contradictions: lines(c.contradictions),
    })),
    exclusions: form.exclusions.map<HistoricalExclusion>((x) => ({
      executionId: x.executionId.trim(),
      entryId: x.entryId.trim(),
      statement: x.acknowledged ? exclusionStatement : '',
      knowledgeBasis: x.knowledgeBasis,
      references: lines(x.references),
      sufficientKnowledge: x.sufficient,
    })),
  };
}

/** What a preview needs before it can be requested: never a judgement of the coverage itself. */
export const coverageIncomplete = (form: CoverageForm) =>
  !cutoffInstant(form.cutoff, form.zone) ||
  form.channels.some(
    (c) => !c.disposition || !c.availability || !c.scope.trim() || !lines(c.references).length,
  ) ||
  form.exclusions.some(
    (x) =>
      !x.executionId.trim() ||
      !x.entryId.trim() ||
      !lines(x.references).length ||
      !x.knowledgeBasis.trim(),
  );

/** Adds an unselected form for every channel the server requires that has none yet. */
export const withRequiredChannels = (form: CoverageForm, required: string[]): CoverageForm => {
  const missing = required.filter((id) => !form.channels.some((c) => c.id === id));
  return missing.length
    ? { ...form, channels: [...form.channels, ...missing.map(blankChannel)] }
    : form;
};

type TextKey =
  | 'scope'
  | 'references'
  | 'knowledgeBasis'
  | 'technicalLimitation'
  | 'limitations'
  | 'contradictions';
/**
 * One text field of a channel. Memoized with primitive props, so editing one field re-renders
 * that field only: a multiline field measures its own height (a style read and a reflow) every
 * time it renders, and a channel has four of them (S9.1 Stage 8 final R5).
 */
const ChannelText = memo(function ChannelText({
  id,
  field,
  value,
  onChange,
  label,
  helperText,
  multiline = false,
  minRows,
  fullWidth = false,
}: {
  id: string;
  field: TextKey;
  value: string;
  onChange: (id: string, patch: Partial<ChannelForm>) => void;
  label: string;
  helperText?: string;
  multiline?: boolean;
  minRows?: number;
  fullWidth?: boolean;
}) {
  return (
    <TextField
      size="small"
      fullWidth={fullWidth}
      label={label}
      helperText={helperText}
      multiline={multiline}
      minRows={minRows}
      value={value}
      onChange={(e) => onChange(id, { [field]: e.target.value })}
    />
  );
});

// Memoized with a stable change handler: editing one channel re-renders only that channel.
const ChannelEditor = memo(function ChannelEditor({
  value,
  onChange,
  label,
  help,
  technicalSource,
}: {
  value: ChannelForm;
  onChange: (id: string, patch: Partial<ChannelForm>) => void;
  label: string;
  help: string;
  technicalSource: boolean;
}) {
  const set = (patch: Partial<ChannelForm>) => onChange(value.id, patch);
  const attesting = value.disposition === 'attested' || value.disposition === 'not-applicable';
  return (
    <Paper variant="outlined" sx={{ p: 2 }} component="fieldset" aria-label={`Channel ${label}`}>
      <Typography variant="subtitle2" component="legend">
        {label}{' '}
        <Typography component="span" variant="caption" color="text.secondary">
          ({value.id})
        </Typography>
      </Typography>
      <Typography variant="caption" color="text.secondary" display="block" sx={{ mb: 1.5 }}>
        {help}
      </Typography>
      <Stack spacing={1.5}>
        <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5}>
          <TextField
            select
            size="small"
            label="Coverage disposition"
            value={value.disposition}
            onChange={(e) => set({ disposition: e.target.value })}
            sx={{ minWidth: 260 }}
          >
            {dispositions.map(([v, l]) => (
              <MenuItem key={v} value={v}>
                {l}
              </MenuItem>
            ))}
          </TextField>
          <TextField
            select
            size="small"
            label="Historical availability"
            value={value.availability}
            onChange={(e) => set({ availability: e.target.value })}
            sx={{ minWidth: 220 }}
          >
            {availabilities.map(([v, l]) => (
              <MenuItem key={v} value={v}>
                {l}
              </MenuItem>
            ))}
          </TextField>
        </Stack>
        {value.disposition === 'technical' && (
          <Alert severity={technicalSource ? 'info' : 'warning'}>
            Technical coverage is established only by a server-owned source for this channel and
            cutoff; a selection here is not evidence.{' '}
            {technicalSource
              ? 'The last preview reported a server source for this channel.'
              : 'No server source was reported for this channel; the preview will refuse it.'}
          </Alert>
        )}
        <ChannelText
          id={value.id}
          field="scope"
          value={value.scope}
          onChange={onChange}
          label="Applicable scope"
          helperText="Which acquisitions of which names this channel covers."
        />
        <ChannelText
          id={value.id}
          field="references"
          value={value.references}
          onChange={onChange}
          label="Reviewed evidence references"
          helperText="At least one; separate with commas or lines. Opaque references, never credentials or tracker addresses."
          multiline
          minRows={1}
        />
        {attesting && (
          <>
            <ChannelText
              id={value.id}
              field="knowledgeBasis"
              value={value.knowledgeBasis}
              onChange={onChange}
              label="Basis of your knowledge"
              multiline
              minRows={2}
            />
            <ChannelText
              id={value.id}
              field="technicalLimitation"
              value={value.technicalLimitation}
              onChange={onChange}
              label="Technical limitation"
              helperText="What retained technical records cannot establish for this channel."
            />
            <Box>
              <Typography variant="body2" sx={{ fontStyle: 'italic', mb: 0.5 }}>
                Required statement: “{knowledgeStatement}”
              </Typography>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={value.acknowledged}
                    onChange={(e) => set({ acknowledged: e.target.checked })}
                  />
                }
                label="I make this statement for this channel."
              />
              <FormControlLabel
                control={
                  <Checkbox
                    checked={value.sufficient}
                    onChange={(e) => set({ sufficient: e.target.checked })}
                  />
                }
                label="I have sufficient knowledge of this channel."
              />
            </Box>
          </>
        )}
        <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5}>
          <ChannelText
            id={value.id}
            field="limitations"
            value={value.limitations}
            onChange={onChange}
            label="Known limitations"
            helperText="Optional; one per line."
            multiline
            fullWidth
          />
          <ChannelText
            id={value.id}
            field="contradictions"
            value={value.contradictions}
            onChange={onChange}
            label="Known contradictions"
            helperText="Any contradiction refuses the coverage."
            multiline
            fullWidth
          />
        </Stack>
      </Stack>
    </Paper>
  );
});

/**
 * The cutoff, channel and exclusion inputs. <c>onChange</c> is a state setter, so the channel
 * handler stays stable. <c>purpose</c> words the cutoff for what is being assessed.
 */
export function CoverageInputs({
  value,
  onChange,
  technicalChannels,
  evidence,
  purpose,
}: {
  value: CoverageForm;
  onChange: Dispatch<SetStateAction<CoverageForm>>;
  technicalChannels: string[];
  evidence: Evidence | null;
  purpose: 'baseline' | 'reconciliation';
}) {
  const instant = cutoffInstant(value.cutoff, value.zone);
  const updateChannel = useCallback(
    (id: string, patch: Partial<ChannelForm>) =>
      onChange((f) => ({
        ...f,
        channels: f.channels.map((c) => (c.id === id ? { ...c, ...patch } : c)),
      })),
    [onChange],
  );
  const setExclusion = (i: number, patch: Partial<ExclusionForm>) =>
    onChange((f) => ({
      ...f,
      exclusions: f.exclusions.map((y, j) => (j === i ? { ...y, ...patch } : y)),
    }));
  const receipts = evidence?.historicalReceipts ?? [];
  return (
    <>
      <Section title="Historical cutoff">
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.5}>
          <TextField
            size="small"
            type="datetime-local"
            label="Cutoff"
            InputLabelProps={{ shrink: true }}
            value={value.cutoff}
            onChange={(e) => onChange((f) => ({ ...f, cutoff: e.target.value }))}
          />
          <TextField
            select
            size="small"
            label="Read the cutoff as"
            value={value.zone}
            onChange={(e) => onChange((f) => ({ ...f, zone: e.target.value as 'local' | 'utc' }))}
          >
            <MenuItem value="local">This browser's local time</MenuItem>
            <MenuItem value="utc">UTC</MenuItem>
          </TextField>
        </Stack>
        <Typography variant="body2" sx={{ mt: 1 }}>
          {instant
            ? `Sent to the server as ${instant}. The ${
                purpose === 'baseline' ? 'baseline' : 'coverage assessment'
              } concerns acquisitions strictly before this instant.`
            : 'Choose an explicit cutoff. There is no default.'}
        </Typography>
      </Section>
      <Section title="Evidence coverage, per channel">
        <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>
          Nothing is preselected. Technical coverage is established by the server only; your
          attestation is recorded as an attestation, never as technical verification.
        </Typography>
        <Stack spacing={1.5}>
          {value.channels.map((c) => {
            const known = standardChannels.find((s) => s.id === c.id);
            return (
              <ChannelEditor
                key={c.id}
                value={c}
                label={
                  known?.label ??
                  (c.id.startsWith('historical-source:')
                    ? 'Earlier historical source'
                    : sentence(c.id))
                }
                help={
                  known?.help ??
                  'Required by the server for this series: an earlier imported source or a server technical source.'
                }
                technicalSource={technicalChannels.includes(c.id)}
                onChange={updateChannel}
              />
            );
          })}
        </Stack>
      </Section>
      <Section title="Historical exclusions">
        <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>
          An exclusion resolves only whether one exact historical execution and entry concerns this
          series. It cannot clear reservations, settle an uncertain submission, contradict a
          verified attribution or establish acquisition chronology.
        </Typography>
        {value.exclusions.map((x, i) => (
          <Paper variant="outlined" key={i} sx={{ p: 1.5, mb: 1 }}>
            <Stack spacing={1}>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1}>
                <TextField
                  size="small"
                  label="Execution"
                  value={x.executionId}
                  onChange={(e) => setExclusion(i, { executionId: e.target.value })}
                />
                <TextField
                  size="small"
                  label="Entry"
                  value={x.entryId}
                  onChange={(e) => setExclusion(i, { entryId: e.target.value })}
                />
              </Stack>
              <TextField
                size="small"
                label="Basis of your knowledge"
                value={x.knowledgeBasis}
                onChange={(e) => setExclusion(i, { knowledgeBasis: e.target.value })}
              />
              <TextField
                size="small"
                label="Supporting references"
                value={x.references}
                onChange={(e) => setExclusion(i, { references: e.target.value })}
              />
              <Typography variant="body2" sx={{ fontStyle: 'italic' }}>
                Required statement: “{exclusionStatement}”
              </Typography>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={x.acknowledged}
                    onChange={(e) => setExclusion(i, { acknowledged: e.target.checked })}
                  />
                }
                label="I make this statement for this execution and entry."
              />
              <FormControlLabel
                control={
                  <Checkbox
                    checked={x.sufficient}
                    onChange={(e) => setExclusion(i, { sufficient: e.target.checked })}
                  />
                }
                label="I have sufficient knowledge of this entry."
              />
              <Button
                size="small"
                color="inherit"
                sx={{ alignSelf: 'flex-start' }}
                onClick={() =>
                  onChange((f) => ({ ...f, exclusions: f.exclusions.filter((_, j) => j !== i) }))
                }
              >
                Remove this exclusion
              </Button>
            </Stack>
          </Paper>
        ))}
        <Stack direction="row" flexWrap="wrap" sx={{ gap: 1 }}>
          {receipts
            .filter(
              (r) =>
                !value.exclusions.some(
                  (x) => x.executionId === r.executionId && x.entryId === r.entryId,
                ),
            )
            .slice(0, 10)
            .map((r) => (
              <Button
                key={r.executionId + r.entryId}
                size="small"
                variant="outlined"
                onClick={() =>
                  onChange((f) => ({
                    ...f,
                    exclusions: [...f.exclusions, blankExclusion(r.executionId, r.entryId)],
                  }))
                }
              >
                Exclude receipt {r.executionId}/{r.entryId}…
              </Button>
            ))}
          <Button
            size="small"
            onClick={() =>
              onChange((f) => ({ ...f, exclusions: [...f.exclusions, blankExclusion()] }))
            }
          >
            Add another exclusion…
          </Button>
        </Stack>
      </Section>
    </>
  );
}
