// The status vocabulary of the Native Series Management workspace (S9.1 Stage 8). Every label
// is of an exact backend value. A value this page does not know is shown as unrecognized with a
// warning tone: it is never coerced into a success.

export type Tone = 'success' | 'info' | 'warning' | 'error' | 'default';
export type Label = { label: string; tone: Tone; known: boolean; description?: string };

export const sentence = (code: string) => code.replaceAll('-', ' ').replaceAll(':', ': ');

function unknown(code: string): Label {
  return {
    label: `Unrecognized: ${sentence(code)}`,
    tone: 'warning',
    known: false,
    description:
      'This page does not know this value. It is shown as the server stated it and never treated as satisfied.',
  };
}

function lookup(
  table: Record<string, Omit<Label, 'known'>>,
  code: string | null | undefined,
): Label {
  if (code == null) return { label: 'Unknown', tone: 'warning', known: false };
  return Object.hasOwn(table, code) ? { ...table[code], known: true } : unknown(code);
}

const identities: Record<string, Omit<Label, 'known'>> = {
  registered: { label: 'Registered identity', tone: 'default' },
  'missing-identity': {
    label: 'Missing identity',
    tone: 'warning',
    description: 'A configured series name without a native identity.',
  },
  'ambiguous-identity': {
    label: 'Ambiguous identity',
    tone: 'error',
    description: 'More than one native identity claims this configured name.',
  },
  'historical-only': {
    label: 'No longer configured',
    tone: 'default',
    description: 'A native series no configured task names any more. Its history stays.',
  },
};
export const identityLabel = (code: string) => lookup(identities, code);

const historyStates: Record<string, Omit<Label, 'known'>> = {
  none: { label: 'No history', tone: 'default', description: 'No historical reference yet.' },
  complete: { label: 'Imported history', tone: 'default' },
  incomplete: { label: 'Unsupported imported history', tone: 'warning' },
  conflicted: { label: 'Conflicted imported history', tone: 'error' },
  initializedempty: {
    label: 'Audited baseline',
    tone: 'default',
    description:
      'Bounded knowledge before a cutoff, never universal absence. Later application activity stays.',
  },
};
export const historyLabel = (code: string | null) => lookup(historyStates, code);

const kinds: Record<string, Omit<Label, 'known'>> = {
  // Provenance only: whether the imported history applies now is its applicability.
  'verified-python-import': {
    label: 'Imported Python history',
    tone: 'default',
    description:
      'Provenance: imported from the Python source and verified when imported. Whether it applies now is shown separately as its applicability.',
  },
  'audited-native-baseline': { label: 'Audited baseline', tone: 'default' },
  'reviewed-reconciliation': {
    label: 'Reviewed reconciliation',
    tone: 'info',
    description:
      'A reviewed interpretation of unsupported imported history. It does not establish ordered release history.',
  },
  unsupported: { label: 'Unsupported history', tone: 'warning' },
  incomplete: { label: 'No historical reference', tone: 'default' },
  inapplicable: {
    label: 'Inapplicable baseline',
    tone: 'error',
    description: 'An audited baseline that does not apply now. Its audit and challenges stay.',
  },
};
export const kindLabel = (code: string) => lookup(kinds, code);

/** Applicability of a reference or reconciliation, by its exact value or reason prefix. */
export function applicabilityLabel(code: string): Label {
  const exact: Record<string, Omit<Label, 'known'>> = {
    applicable: { label: 'Applicable', tone: 'success' },
    superseded: {
      label: 'Superseded',
      tone: 'default',
      description: 'A later reconciliation is the reviewed interpretation; this audit stays.',
    },
    unsupported: { label: 'Not applicable: unsupported', tone: 'default' },
    unavailable: { label: 'No reference', tone: 'default' },
    'baseline-inapplicable': {
      label: 'Inapplicable: a challenge is recorded',
      tone: 'error',
    },
    'baseline-context-changed': {
      label: 'Inapplicable: evidence changed (not yet recorded)',
      tone: 'warning',
      description: 'Reassessment records the challenge durably.',
    },
    'baseline-evidence-unavailable': {
      label: 'Unavailable: evidence cannot be read',
      tone: 'warning',
      description:
        'Fails closed. At very large retained ledgers this is the historical ledger limit (TD1), not an empty history.',
    },
    'baseline-audit-unavailable': { label: 'Unavailable: audit unreadable', tone: 'error' },
    'baseline-audit-invalid': { label: 'Invalid: audit does not match', tone: 'error' },
  };
  if (Object.hasOwn(exact, code)) return { ...exact[code], known: true };
  const [prefix, ...rest] = code.split(':');
  const reason = rest.join(':');
  const tones: Record<string, Tone> = {
    outdated: 'warning',
    contradictory: 'error',
    invalid: 'error',
    unverified: 'warning',
    'source-evidence-contradicted': 'error',
  };
  if (reason && Object.hasOwn(tones, prefix))
    return {
      label: `${prefix[0].toUpperCase()}${prefix.slice(1)}: ${sentence(reason)}`,
      tone: tones[prefix],
      known: true,
    };
  if (code.startsWith('source-evidence-'))
    return { label: `Source evidence: ${sentence(code.slice(16))}`, tone: 'error', known: true };
  return unknown(code);
}

const actions: Record<string, Omit<Label, 'known'>> = {
  'none-history-established': {
    label: 'History established',
    tone: 'default',
    description: 'Execution remains subject to installation controls.',
  },
  'register-identity': {
    label: 'Register the identity',
    tone: 'info',
    description: 'Registration establishes identity only.',
  },
  'resolve-configured-identity': {
    label: 'Resolve the configured identity',
    tone: 'warning',
    description: 'Review the configuration: several identities claim this name.',
  },
  'establish-history': {
    label: 'Establish history',
    tone: 'info',
    description: 'Import its Python history, or establish an audited baseline.',
  },
  'review-unsupported-history': { label: 'Review unsupported history', tone: 'info' },
  'supersede-baseline': {
    label: 'Supersede the baseline',
    tone: 'warning',
    description: 'A challenge is recorded; a replacement needs a fresh eligible preview.',
  },
  'reassess-baseline': {
    label: 'Reassess the baseline',
    tone: 'warning',
    description: 'Reassessment may record a durable invalidation.',
  },
  'review-reconciliation': { label: 'Review the reconciliation again', tone: 'warning' },
  'review-source-evidence': { label: 'Review the source evidence', tone: 'warning' },
  'review-external-evidence': {
    label: 'Review external evidence',
    tone: 'info',
    description: 'External evidence is unordered and keeps the reference ineligible.',
  },
  'evidence-unavailable': { label: 'Evidence unavailable', tone: 'warning' },
  'none-reviewed-history': {
    label: 'Reviewed history; ordered acceptance unavailable',
    tone: 'default',
  },
  'none-not-configured': { label: 'None: not configured', tone: 'default' },
};
export const actionLabel = (code: string) => lookup(actions, code);

const bases: Record<string, Omit<Label, 'known'>> = {
  'technical-established': { label: 'Technical (server established)', tone: 'success' },
  'operator-attested': { label: 'Operator attested', tone: 'info' },
  'operator-attested-not-applicable': { label: 'Operator attested: not applicable', tone: 'info' },
  unknown: { label: 'Unknown: not established', tone: 'warning' },
};
export const basisLabel = (code: string) => lookup(bases, code);

const externalKinds: Record<string, Omit<Label, 'known'>> = {
  'filesystem-presence': {
    label: 'Filesystem presence',
    tone: 'default',
    description: 'A file was present. Not an acquisition, its time or attributes.',
  },
  'operator-presence': { label: 'Operator attested presence', tone: 'info' },
  'operator-acquisition': {
    label: 'Operator attested acquisition',
    tone: 'info',
    description: 'An operator statement, not independent technical verification.',
  },
};
export const externalKindLabel = (code: string) => lookup(externalKinds, code);

const outcomes: Record<string, Omit<Label, 'known'>> = {
  'unsupported-retained': { label: 'Unsupported retained', tone: 'default' },
  'mapping-insufficient': { label: 'Mapping insufficient', tone: 'warning' },
  'placeholder-accounted': { label: 'Placeholder accounted for', tone: 'info' },
  'episode-identity-established': { label: 'Episode identity established', tone: 'info' },
  'episode-presence-established': { label: 'Episode presence established', tone: 'info' },
  'ordered-release-evidence': { label: 'Ordered release evidence established', tone: 'info' },
  'coverage-established': { label: 'Historical coverage established', tone: 'info' },
  contradictory: { label: 'Contradictory evidence', tone: 'error' },
};
export const outcomeLabel = (code: string) => lookup(outcomes, code);

const validities: Record<string, Omit<Label, 'known'>> = {
  valid: { label: 'Valid', tone: 'success' },
  unverified: {
    label: 'Unverified',
    tone: 'warning',
    description: 'Its validity cannot be established now. It is not valid.',
  },
  invalidated: { label: 'Invalidated', tone: 'error' },
};
export const validityLabel = (code: string) => lookup(validities, code);

const scopes: Record<string, Omit<Label, 'known'>> = {
  installation: { label: 'Installation', tone: 'default' },
  'this-owner': { label: 'Your series', tone: 'default' },
  'another-owner': { label: 'Another owner', tone: 'default' },
};
export const changeScopeLabel = (code: string) => lookup(scopes, code);

/** The documented meaning of every overview summary count. Categories overlap; none are added. */
export const summaryMeaning: Record<string, { label: string; meaning: string }> = {
  configured: {
    label: 'Configured series',
    meaning: 'Distinct configured series names (several tasks naming one count once).',
  },
  registered: {
    label: 'Registered identities',
    meaning: 'Configured names with exactly one native identity.',
  },
  missingIdentity: {
    label: 'Missing identities',
    meaning: 'Configured names without a native identity.',
  },
  ambiguousIdentity: {
    label: 'Ambiguous identities',
    meaning: 'Configured names claimed by more than one native identity.',
  },
  historicalOnly: {
    label: 'No longer configured',
    meaning: 'Native series no configured task names.',
  },
  importedReferences: {
    label: 'Imported histories',
    meaning:
      'Provenance: rows whose reference is a history imported from the Python source, whether it applies now or not.',
  },
  applicableImported: {
    label: 'Imported histories that apply',
    meaning: 'Imported histories whose source evidence applies now.',
  },
  inapplicableImported: {
    label: 'Imported histories that do not apply',
    meaning:
      'Imported histories whose source evidence is contradicted or cannot be established now. Also counted as references requiring review.',
  },
  verifiedImported: {
    label: 'Imported histories (earlier name)',
    meaning:
      'The same count as imported histories, kept for compatibility. Not a statement that they apply.',
  },
  applicableReferences: {
    label: 'Applicable historical references',
    meaning:
      'Imported histories and audited baselines that apply now. Reconciliations are counted apart. Applicability is not qualification.',
  },
  historyNotEstablished: {
    label: 'Unsupported or incomplete history',
    meaning: 'Unsupported imported histories plus registered series with no history established.',
  },
  applicableBaselines: {
    label: 'Applicable audited baselines',
    meaning: 'Rows whose reference is an audited baseline that applies now.',
  },
  unsupported: {
    label: 'Unsupported histories',
    meaning: 'Imported histories whose representation is unsupported and not reconciled.',
  },
  registeredWithoutReference: {
    label: 'Without historical reference',
    meaning: 'Registered identities with no history established yet.',
  },
  reconciled: {
    label: 'Reconciled histories',
    meaning: 'Reviewed reconciliations, applicable or not. They never qualify.',
  },
  inapplicableReferences: {
    label: 'References requiring review',
    meaning:
      'References that exist and do not apply now: invalidated or changed baselines, reconciliations no longer applicable, contradicted imports.',
  },
  evidenceUnavailable: {
    label: 'Evidence unavailable',
    meaning: 'Rows whose reference could not be read or verified now. Unavailable, not empty.',
  },
  outstandingActions: {
    label: 'Outstanding operator actions',
    meaning: 'Rows whose next supported action is not "none".',
  },
};

export const filterLabels: Record<string, string> = {
  configured: 'All configured series',
  all: 'All series, configured or not',
  'missing-identity': 'Missing native identity',
  'ambiguous-identity': 'Ambiguous identity',
  'registered-without-reference': 'Registered without historical reference',
  'applicable-baseline': 'Applicable audited baseline',
  'imported-reference': 'Imported history (any applicability)',
  'applicable-imported-reference': 'Imported history that applies',
  'inapplicable-imported-reference': 'Imported history that does not apply',
  'verified-import': 'Imported history (earlier name)',
  unsupported: 'Unsupported history',
  reconciled: 'Reconciled history',
  'inapplicable-reference': 'References requiring review',
  'evidence-unavailable': 'Evidence unavailable',
  'historical-only': 'Historical series no longer configured',
};

/** A value that is unknown is said so; it is never shown as empty or zero. */
export const known = (value: string | number | boolean | null | undefined, unit = '') =>
  value === null || value === undefined ? 'unknown' : `${value}${unit}`;
