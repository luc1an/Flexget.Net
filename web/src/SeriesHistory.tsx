import {
  Alert,
  Box,
  Button,
  Checkbox,
  FormControlLabel,
  Link as MuiLink,
  Paper,
  Stack,
  Tab,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  Tabs,
  Typography,
} from '@mui/material';
import { useCallback, useEffect, useState } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { LoadingState } from './Presentation';
import {
  nativeSeriesApi,
  type Capabilities,
  type ChainMember,
  type Evidence,
  type NativeApiError,
  type ReferenceDescriptor,
} from './nativeSeriesApi';
import {
  actionLabel,
  applicabilityLabel,
  basisLabel,
  historyLabel,
  kindLabel,
  outcomeLabel,
  sentence,
} from './nativeSeriesPresentation';
import {
  Bounded,
  FailureAlert,
  Field,
  Section,
  StatusChip,
  UncertainOutcome,
  asFailure,
  useConfirmation,
} from './NativeSeriesCommon';
import { RelatedWorkspaces, useCapabilities } from './HistoryDiagnostics';
import BaselineWorkflow, { type BaselineMode } from './BaselineWorkflow';
import ExternalEvidenceWorkflow from './ExternalEvidenceWorkflow';
import ReconciliationWorkflow from './ReconciliationWorkflow';
import { identifierText } from './releaseIdentifiers';

/**
 * The next supported action from the reference descriptor's typed fields, by the same rules
 * as the server's overview (docs/native-series-management-ui.md). Guidance only.
 */
export function nextActionFor(reference: ReferenceDescriptor | null): string {
  if (!reference) return 'evidence-unavailable';
  const a = reference.applicability;
  switch (reference.kind) {
    case 'incomplete':
      return 'establish-history';
    case 'unsupported':
      return 'review-unsupported-history';
    case 'inapplicable':
      return a === 'baseline-inapplicable'
        ? 'supersede-baseline'
        : a === 'baseline-context-changed'
          ? 'reassess-baseline'
          : 'evidence-unavailable';
    case 'reviewed-reconciliation':
      return a === 'applicable'
        ? 'none-reviewed-history'
        : a.startsWith('outdated:') || a.startsWith('contradictory:')
          ? 'review-reconciliation'
          : 'evidence-unavailable';
    case 'verified-python-import':
    case 'audited-native-baseline':
      return a !== 'applicable'
        ? 'review-source-evidence'
        : reference.refusal === 'external-episode-evidence-unordered'
          ? 'review-external-evidence'
          : 'none-history-established';
    default:
      return 'evidence-unavailable';
  }
}

const tabs = [
  'overview',
  'evidence',
  'reference',
  'baselines',
  'external',
  'reconciliation',
] as const;
type TabName = (typeof tabs)[number];
const tabLabels: Record<TabName, string> = {
  overview: 'Overview',
  evidence: 'Historical evidence',
  reference: 'Historical reference',
  baselines: 'Baselines',
  external: 'External evidence',
  reconciliation: 'Unsupported history',
};
const refusalText = (r: { code: string; episode: string | null }) =>
  sentence(r.code) + (r.episode ? ` (${identifierText(r.episode)})` : '');
const release = (v: string | null) => (v === null ? 'unknown' : identifierText(v));
const unknown = (v: unknown) => (v === null || v === undefined ? 'unknown' : String(v));
const short = (v: string | null | undefined, n = 12) => (v ? v.slice(0, n) : 'unknown');

function Distinctions({
  evidence,
  reference,
  authority,
}: {
  evidence: Evidence | null;
  reference: ReferenceDescriptor | null;
  authority: string;
}) {
  const history = evidence ? historyLabel(evidence.historyState.toLowerCase()) : null;
  return (
    <TableContainer component={Paper} variant="outlined">
      <Table size="small" aria-label="What is and is not established">
        <TableBody>
          <TableRow>
            <TableCell>Identity registration</TableCell>
            <TableCell>
              Registered native identity{evidence ? ` (${evidence.origin})` : ''}
            </TableCell>
          </TableRow>
          <TableRow>
            <TableCell>History establishment</TableCell>
            <TableCell>{history ? <StatusChip value={history} /> : 'unknown'}</TableCell>
          </TableRow>
          <TableRow>
            <TableCell>Historical reference</TableCell>
            <TableCell>
              {!reference ? (
                'unknown'
              ) : (
                <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap>
                  <Typography variant="body2">Provenance:</Typography>
                  <StatusChip value={kindLabel(reference.kind)} />
                  <Typography variant="body2">Applies now:</Typography>
                  <StatusChip value={applicabilityLabel(reference.applicability)} />
                </Stack>
              )}
            </TableCell>
          </TableRow>
          <TableRow>
            <TableCell>Ordered release evidence</TableCell>
            <TableCell>
              {!evidence
                ? 'unknown'
                : evidence.orderedHistoryRefusals.length === 0
                  ? 'No refusal of ordered history was found'
                  : `Refused: ${evidence.orderedHistoryRefusals.map(refusalText).join('; ')}`}
            </TableCell>
          </TableRow>
          <TableRow>
            <TableCell>Authority</TableCell>
            <TableCell>{authority}.</TableCell>
          </TableRow>
        </TableBody>
      </Table>
    </TableContainer>
  );
}

function Chain({ chain }: { chain: ChainMember[] }) {
  if (chain.length === 0)
    return (
      <Typography variant="body2" color="text.secondary">
        No baseline has been established.
      </Typography>
    );
  return (
    <Stack spacing={1} component="ol" sx={{ m: 0, p: 0, listStyle: 'none' }}>
      {chain.map((m, i) => (
        <Paper
          component="li"
          key={m.id}
          variant="outlined"
          sx={{ p: 1.5, borderColor: m.current ? 'primary.main' : undefined }}
        >
          <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" sx={{ gap: 1 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              {i + 1}. {m.id}
            </Typography>
            {m.current ? (
              <StatusChip value={{ label: 'Current member', tone: 'info', known: true }} />
            ) : (
              <StatusChip
                value={{
                  label: 'Superseded (kept, never current again)',
                  tone: 'default',
                  known: true,
                }}
              />
            )}
            {m.invalidations.length > 0 && (
              <StatusChip
                value={{
                  label: `${m.invalidations.length} recorded challenges`,
                  tone: 'error',
                  known: true,
                }}
              />
            )}
            {!m.auditReadable && (
              <StatusChip value={{ label: 'Audit unreadable', tone: 'error', known: true }} />
            )}
          </Stack>
          <Typography variant="caption" display="block">
            Confirmed {new Date(m.confirmed).toLocaleString()} by the owner of this series;{' '}
            {m.original ? 'original baseline' : `replaces ${m.supersedes}`}; cutoff{' '}
            {unknown(m.cutoff)} (
            {m.cutoffSemantics ? sentence(m.cutoffSemantics) : 'unknown semantics'});{' '}
            {m.dependsOnAttestation === null
              ? 'attestation dependence unknown'
              : m.dependsOnAttestation
                ? 'depends on operator attestation'
                : 'no attestation'}
            ; exclusions {unknown(m.exclusions)}.
          </Typography>
          {m.channels && (
            <Stack direction="row" flexWrap="wrap" sx={{ gap: 0.5, mt: 0.5 }}>
              {m.channels.map((c) => (
                <StatusChip
                  key={c.channel}
                  value={{
                    ...basisLabel(c.basis),
                    label: `${c.channel}: ${basisLabel(c.basis).label}`,
                  }}
                />
              ))}
            </Stack>
          )}
          {m.coverage?.some((c) => c.limitations > 0) && (
            <Typography variant="caption" display="block">
              Channels with stated limitations:{' '}
              {m.coverage
                .filter((c) => c.limitations > 0)
                .map((c) => c.id)
                .join(', ')}
              .
            </Typography>
          )}
          {m.invalidations.length > 0 && (
            <Typography variant="caption" display="block" color="error">
              Challenges: {m.invalidations.map(sentence).join('; ')}.
            </Typography>
          )}
          {m.resolution && (
            <Typography variant="caption" display="block">
              Resolved challenges {m.supersededInvalidations?.map(sentence).join('; ') || 'none'}{' '}
              by: {m.resolution.join('; ')}.
            </Typography>
          )}
        </Paper>
      ))}
    </Stack>
  );
}

function Reassess({ seriesId, onDone }: { seriesId: string; onDone: () => void }) {
  const [acknowledged, setAcknowledged] = useState(false);
  const [result, setResult] = useState<boolean | null>(null);
  const confirmation = useConfirmation();
  async function run() {
    const outcome = await confirmation.run(() => nativeSeriesApi.reassess(seriesId));
    if (outcome?.value) {
      setResult(outcome.value.applicable);
      setAcknowledged(false);
      onDone();
    }
  }
  return (
    <Box>
      <Typography variant="body2" sx={{ mb: 0.5 }}>
        Reassessment is not a read: when the current evidence no longer supports the current member,
        it records a durable invalidation. A recorded challenge is never undone.
      </Typography>
      <FormControlLabel
        control={
          <Checkbox checked={acknowledged} onChange={(e) => setAcknowledged(e.target.checked)} />
        }
        label="Reassess now and record any challenge found."
      />
      {confirmation.error && confirmation.error.kind !== 'outcome-unknown' && (
        <FailureAlert error={confirmation.error} />
      )}
      {confirmation.uncertain && (
        <UncertainOutcome
          onRefresh={() => {
            confirmation.settle();
            onDone();
          }}
        />
      )}
      {result !== null && (
        <Alert severity={result ? 'success' : 'warning'} sx={{ mb: 1 }}>
          {result
            ? 'The current member applies.'
            : 'The current member does not apply; its challenge is recorded.'}
        </Alert>
      )}
      <Button
        size="small"
        variant="outlined"
        disabled={!acknowledged || confirmation.busy || confirmation.uncertain}
        onClick={() => void run()}
      >
        {confirmation.busy ? 'Reassessing…' : 'Reassess'}
      </Button>
    </Box>
  );
}

function EvidenceTab({ evidence }: { evidence: Evidence }) {
  return (
    <>
      <Section title={`Imported historical releases (${evidence.importedReleases.length})`}>
        <Bounded
          items={evidence.importedReleases}
          label="Releases"
          empty="No imported release."
          render={(r, i) => (
            <Typography variant="body2" key={i}>
              {r.identifier}: quality {unknown(r.quality)}, proper {unknown(r.properCount)},{' '}
              {r.downloaded ? 'downloaded in the source' : 'not downloaded in the source'}, import
              run {short(r.importRun)} ({r.origin})
            </Typography>
          )}
        />
      </Section>
      <Section
        title={`Original application observations (${evidence.originalObservations.length})`}
      >
        <Bounded
          items={evidence.originalObservations}
          label="Observations"
          empty="No original observation of this series is retained."
          render={(o) => (
            <Typography variant="body2" key={o.executionId + o.entryId + o.sequence}>
              Sequence {o.sequence}: {release(o.episode)}, quality {unknown(o.quality)}, proper{' '}
              {unknown(o.properCount)}, title digest {short(o.titleDigest)}; {o.executionId}/
              {o.entryId}; association {sentence(o.association)}
              {o.unverified ? `; unverified: ${sentence(o.unverified)}` : ''}
            </Typography>
          )}
        />
      </Section>
      <Section
        title={`Application outcomes (${evidence.applicationOutcomes.length}; ${evidence.confirmedApplicationHandoffs} confirmed handoffs)`}
      >
        <Typography variant="caption" color="text.secondary" display="block" sx={{ mb: 0.5 }}>
          A confirmed handoff means Transmission accepted the torrent. It is not a completed
          download.
        </Typography>
        <Bounded
          items={evidence.applicationOutcomes}
          label="Outcomes"
          empty="No application outcome of this series is retained."
          render={(o) => (
            <Typography variant="body2" key={o.executionId + o.entryId}>
              {o.confirmedHandoff
                ? 'Confirmed handoff (not a completed download)'
                : sentence(o.state)}
              : {release(o.episode)}, quality {unknown(o.quality)}, proper {unknown(o.properCount)};
              created {new Date(o.created).toLocaleString()}, resolved{' '}
              {o.resolved ? new Date(o.resolved).toLocaleString() : 'unresolved'}; discovery
              sequence {unknown(o.originalDiscoverySequence)}; reservations {o.reservations};{' '}
              {o.executionId}/{o.entryId}
            </Typography>
          )}
        />
      </Section>
      <Section title={`Historical manual receipts (${evidence.historicalReceipts.length})`}>
        <Typography variant="caption" color="text.secondary" display="block" sx={{ mb: 0.5 }}>
          A receipt is associated with this series only as a candidate. Its release identity,
          quality, proper count, title digest and discovery order are unknown; a manual
          classification is not history.
        </Typography>
        <Bounded
          items={evidence.historicalReceipts}
          label="Receipts"
          empty="No historical receipt is associated with this series."
          render={(r) => (
            <Typography variant="body2" key={r.executionId + r.entryId}>
              {r.executionId}/{r.entryId} ({r.origin}, {sentence(r.status)}, started{' '}
              {new Date(r.receiptStarted).toLocaleString()}): classified{' '}
              {r.classifiedSeason !== null && r.classifiedEpisode !== null
                ? `S${String(r.classifiedSeason).padStart(2, '0')}E${String(r.classifiedEpisode).padStart(2, '0')}`
                : r.classifiedNumber
                  ? identifierText(r.classifiedNumber)
                  : 'unknown'}
              ; release identity {r.releaseIdentity}; quality unknown; proper count unknown;
              discovery order unknown; association {sentence(r.association)}; reservations{' '}
              {r.reservations}
              {r.predatesObservations ? '; predates durable observation' : ''}
            </Typography>
          )}
        />
      </Section>
      <Section title="Recorded reconciliations">
        {evidence.reconciliations.length === 0 ? (
          <Typography variant="body2" color="text.secondary">
            None.
          </Typography>
        ) : (
          evidence.reconciliations.map((r) => (
            <Stack
              key={r.id}
              direction="row"
              spacing={1}
              alignItems="center"
              flexWrap="wrap"
              sx={{ gap: 1 }}
            >
              <Typography variant="body2">{r.id}</Typography>
              <StatusChip value={outcomeLabel(r.outcome)} />
              <StatusChip value={applicabilityLabel(r.applicability)} />
            </Stack>
          ))
        )}
      </Section>
      <Section title="Evidence gaps and ordered history refusals">
        {evidence.orderedHistoryRefusals.length === 0 ? (
          <Typography variant="body2">No refusal of ordered history was found.</Typography>
        ) : (
          evidence.orderedHistoryRefusals.map((r, i) => (
            <Typography variant="body2" key={r.code + (r.episode ?? '') + i}>
              {refusalText(r)}
            </Typography>
          ))
        )}
      </Section>
    </>
  );
}

function ReferenceTab({
  reference,
  revisions,
}: {
  reference: ReferenceDescriptor;
  revisions: Evidence['referenceRevisions'] | null;
}) {
  return (
    <>
      <Section title="Historical reference">
        <Field name="Reference kind (provenance)">
          <StatusChip value={kindLabel(reference.kind)} />
        </Field>
        <Field name="Current applicability">
          <StatusChip value={applicabilityLabel(reference.applicability)} />
        </Field>
        <Field name="Reference identity">{reference.referenceId ?? 'none'}</Field>
        <Field name="Audit">{reference.auditId ?? 'none'}</Field>
        <Field name="Material revision">{reference.revision}</Field>
        <Field name="Revision token">{short(reference.revisionToken, 16)}</Field>
        <Field name="Evidence digest">
          {reference.evidenceDigest ? short(reference.evidenceDigest, 16) : 'none'}
        </Field>
        <Field name="Provenance">{sentence(reference.provenance)}</Field>
        <Field name="Applicable historical scope">{sentence(reference.scope)}</Field>
        <Field name="Source generation">{reference.generation ?? 'none'}</Field>
        <Field name="Required attributes">
          {reference.requiredAttributes.map(sentence).join(', ')}
        </Field>
        <Field name="Known limitations">
          {reference.limitations.length
            ? reference.limitations.map(sentence).join('; ')
            : 'none stated'}
        </Field>
      </Section>
      <Section title="Material reference revisions">
        <Typography variant="caption" color="text.secondary" display="block" sx={{ mb: 0.5 }}>
          A material historical change records a revision that never reverts; it may make historical
          interpretations inapplicable. Ordinary verified application activity records none and is
          not a reinterpretation.
        </Typography>
        {revisions === null ? (
          <Typography variant="body2">unknown</Typography>
        ) : (
          <Bounded
            items={revisions}
            label="Revisions"
            empty="No material revision is recorded."
            render={(r) => (
              <Typography variant="body2" key={r.sequence}>
                #{r.sequence} {sentence(r.kind)}, {new Date(r.recorded).toLocaleString()}
              </Typography>
            )}
          />
        )}
      </Section>
    </>
  );
}

export default function SeriesHistory() {
  const { id = '' } = useParams();
  const [search, setSearch] = useSearchParams();
  const requested = search.get('tab') as TabName | null;
  const tab: TabName = requested && tabs.includes(requested) ? requested : 'overview';
  const { capabilities, error: capabilityError } = useCapabilities();
  const [evidence, setEvidence] = useState<Evidence | null>(null);
  const [reference, setReference] = useState<ReferenceDescriptor | null>(null);
  const [evidenceError, setEvidenceError] = useState<NativeApiError | null>(null);
  const [referenceError, setReferenceError] = useState<NativeApiError | null>(null);
  // S2A: the installation decides which history executes; no series has an authority of its own.
  const authority = 'Decided by the installation, not per series';
  // The first reading shows a loading state; a later one keeps the page (and any workflow
  // result on it) mounted and says that the current state is being read.
  const [loading, setLoading] = useState(true);
  const [refreshing, setRefreshing] = useState(false);
  const [workflow, setWorkflow] = useState<BaselineMode | null>(null);
  useEffect(() => {
    setLoading(true);
    setEvidence(null);
    setReference(null);
  }, [id]);
  const load = useCallback(
    async (signal?: AbortSignal) => {
      setRefreshing(true);
      const [e, r] = await Promise.allSettled([
        nativeSeriesApi.evidence(id, signal),
        nativeSeriesApi.reference(id, signal),
      ]);
      if (signal?.aborted) return;
      setEvidence(e.status === 'fulfilled' ? e.value : null);
      setEvidenceError(e.status === 'rejected' ? asFailure(e.reason) : null);
      setReference(r.status === 'fulfilled' ? r.value : null);
      setReferenceError(r.status === 'rejected' ? asFailure(r.reason) : null);
      setLoading(false);
      setRefreshing(false);
    },
    [id],
  );
  useEffect(() => {
    if (!capabilities?.recoveryOperator) return;
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [capabilities, load]);
  const refresh = () => void load();
  const name = evidence?.canonicalName ?? id;
  const head = evidence?.baselineChain.find((m) => m.current) ?? null;
  const history = evidence?.historyState.toLowerCase();
  const can = (c: keyof Capabilities) => capabilities?.[c] === true;
  return (
    <Stack spacing={2.5}>
      <Box>
        <MuiLink component={Link} to="/series">
          ← Series library
        </MuiLink>
        <Typography
          variant="h5"
          component="h2"
          sx={{ fontWeight: 700, mt: 1, overflowWrap: 'anywhere' }}
        >
          {name}
        </Typography>
        <Typography variant="caption" color="text.secondary">
          Native identity {id}
        </Typography>
      </Box>
      <RelatedWorkspaces />
      {capabilityError && <FailureAlert error={capabilityError} />}
      {capabilities && !capabilities.recoveryOperator && (
        <Alert severity="warning">
          Historical evidence is read by listed recovery operators. Your account is not one.
        </Alert>
      )}
      {capabilities?.recoveryOperator && (
        <>
          <Tabs
            value={tab}
            onChange={(_, value: TabName) => {
              setWorkflow(null);
              setSearch({ tab: value }, { replace: true });
            }}
            variant="scrollable"
            allowScrollButtonsMobile
            aria-label="Series detail"
          >
            {tabs.map((t) => (
              <Tab key={t} value={t} label={tabLabels[t]} />
            ))}
          </Tabs>
          {loading && <LoadingState label="Reading the evidence of this series" />}
          {!loading && refreshing && (
            <Typography variant="caption" role="status" color="text.secondary">
              Reading the current state…
            </Typography>
          )}
          {evidenceError && <FailureAlert error={evidenceError} onRetry={refresh} />}
          {referenceError && <FailureAlert error={referenceError} onRetry={refresh} />}
          {!loading && tab === 'overview' && (
            <>
              <Section title="Identity">
                <Field name="Canonical name">{evidence?.canonicalName ?? 'unknown'}</Field>
                <Field name="Native identity">{id}</Field>
                <Field name="Applicable aliases">
                  {evidence
                    ? evidence.aliases.length
                      ? evidence.aliases.join(', ')
                      : 'none'
                    : 'unknown'}
                </Field>
                <Field name="Configured tasks">
                  {!evidence
                    ? 'unknown'
                    : evidence.configuredTasks === null
                      ? 'unknown: the configuration cannot be read'
                      : evidence.configuredTasks.length
                        ? evidence.configuredTasks.join(', ')
                        : 'not configured'}
                </Field>
                <Field name="Identification mode">{evidence?.identification ?? 'unknown'}</Field>
                {evidence?.beginIdentifier && (
                  <Field name="Begins at">{identifierText(evidence.beginIdentifier)}</Field>
                )}
                <Field name="Lifecycle state">{evidence?.lifecycle ?? 'unknown'}</Field>
                <Field name="Historical state">
                  {history ? <StatusChip value={historyLabel(history)} /> : 'unknown'}
                </Field>
                <Field name="Historical reference">
                  {reference ? <StatusChip value={kindLabel(reference.kind)} /> : 'unknown'}
                </Field>
                <Field name="Reference applicability">
                  {reference ? (
                    <StatusChip value={applicabilityLabel(reference.applicability)} />
                  ) : (
                    'unknown'
                  )}
                </Field>
                <Field name="Authority state">{authority}</Field>
                <Field name="Recommended next action">
                  <StatusChip value={actionLabel(nextActionFor(reference))} />
                </Field>
                <Field name="Relevant limitations">
                  {reference
                    ? reference.limitations.length
                      ? reference.limitations.map(sentence).join('; ')
                      : 'none stated'
                    : 'unknown'}
                </Field>
              </Section>
              <Section title="What is and is not established">
                <Distinctions evidence={evidence} reference={reference} authority={authority} />
              </Section>
            </>
          )}
          {!loading && tab === 'evidence' && evidence && <EvidenceTab evidence={evidence} />}
          {!loading && tab === 'reference' && reference && (
            <ReferenceTab reference={reference} revisions={evidence?.referenceRevisions ?? null} />
          )}
          {!loading && tab === 'baselines' && evidence && (
            <>
              <Section title="Baseline chain (historical order)">
                <Typography variant="caption" color="text.secondary" display="block" sx={{ mb: 1 }}>
                  Superseded members are kept with their challenges; they are history, not
                  deletions.
                </Typography>
                <Chain chain={evidence.baselineChain} />
                {evidence.baseline && (
                  <Typography variant="body2" component="div" sx={{ mt: 1 }}>
                    Current member applicability:{' '}
                    <StatusChip value={applicabilityLabel(evidence.baseline.applicability)} />
                  </Typography>
                )}
              </Section>
              {can('recoveryOperator') && head && !workflow && (
                <Section title="Reassess the current member">
                  <Reassess seriesId={id} onDone={refresh} />
                </Section>
              )}
              {can('recoveryOperator') && !workflow && (
                <Stack direction="row" spacing={1}>
                  {history === 'none' && (
                    <Button variant="contained" onClick={() => setWorkflow({ kind: 'establish' })}>
                      Establish an audited baseline…
                    </Button>
                  )}
                  {head && head.invalidations.length > 0 && (
                    <Button
                      variant="contained"
                      onClick={() =>
                        setWorkflow({
                          kind: 'supersede',
                          supersedes: head.id,
                          invalidations: head.invalidations,
                        })
                      }
                    >
                      Supersede the challenged baseline…
                    </Button>
                  )}
                  {head && head.invalidations.length === 0 && (
                    <Typography variant="body2" color="text.secondary">
                      Supersession is offered only for a current member with a recorded challenge.
                      Reassess first when evidence changed.
                    </Typography>
                  )}
                  {history !== 'none' && !head && (
                    <Typography variant="body2" color="text.secondary">
                      An audited baseline is established only for a registered series without
                      history.
                    </Typography>
                  )}
                </Stack>
              )}
              {workflow && (
                <BaselineWorkflow
                  key={JSON.stringify(workflow)}
                  seriesId={id}
                  mode={workflow}
                  evidence={evidence}
                  onDone={refresh}
                  onCancel={() => setWorkflow(null)}
                />
              )}
            </>
          )}
          {!loading && tab === 'external' && evidence && (
            <ExternalEvidenceWorkflow
              seriesId={id}
              evidence={evidence}
              canMutate={can('recoveryOperator')}
              onChanged={refresh}
            />
          )}
          {!loading &&
            tab === 'reconciliation' &&
            evidence &&
            (history === 'incomplete' || history === 'conflicted' ? (
              <ReconciliationWorkflow
                seriesId={id}
                evidence={evidence}
                canMutate={can('recoveryOperator')}
                onChanged={refresh}
              />
            ) : (
              <Alert severity="info">
                Reconciliation concerns unsupported or conflicted imported history only. This series
                has {historyLabel(history ?? null).label.toLowerCase()}.
              </Alert>
            ))}
        </>
      )}
    </Stack>
  );
}
