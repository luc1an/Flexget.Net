import { type SubmissionEntry } from './executionApi';
import { label } from './submissionPresentation';

/**
 * The release status filter of the execution dialog. It only chooses which entries are shown:
 * the execution plan, its order, its counts and what a confirmation authorizes never depend on it.
 */
export type ReleaseFilter = string;

export const defaultReleaseFilter: ReleaseFilter = 'eligible';

type Option = { value: ReleaseFilter; label: string; matches: (e: SubmissionEntry) => boolean };

// The categories of a preview, always offered, even when no entry falls in them.
const fixed: Option[] = [
  { value: 'all', label: 'All releases', matches: () => true },
  { value: 'eligible', label: 'Eligible releases', matches: (e) => e.status === 'eligible' },
  { value: 'fallback', label: 'Fallback candidates', matches: (e) => !!e.fallback },
  {
    value: 'filtered-out',
    label: 'Filtered out releases',
    matches: (e) => e.status === 'filtered-out',
  },
  { value: 'skipped', label: 'Skipped releases', matches: (e) => e.status === 'skipped' },
  // Undecided is a decision, not a status: such an entry is blocked from submission.
  { value: 'undecided', label: 'Undecided releases', matches: (e) => e.decision === 'undecided' },
  { value: 'blocked', label: 'Blocked releases', matches: (e) => e.status === 'blocked' },
  {
    value: 'native-receipt-present',
    label: 'Already received releases',
    matches: (e) => e.status === 'native-receipt-present',
  },
];

const statusPrefix = 'status:';

function statusOption(status: string): Option {
  const text = label(status);
  return {
    value: statusPrefix + status,
    label: `${text.charAt(0).toUpperCase()}${text.slice(1)} releases`,
    matches: (e) => e.status === status,
  };
}

const covered = new Set([
  'eligible',
  'filtered-out',
  'skipped',
  'blocked',
  'native-receipt-present',
]);

/** The options for these entries, each with its count; other statuses present are appended. */
export function releaseFilterOptions(entries: SubmissionEntry[]) {
  const others = [...new Set(entries.map((e) => e.status))].filter((s) => !covered.has(s));
  return [...fixed, ...others.map(statusOption)].map((o) => ({
    value: o.value,
    label: o.label,
    count: entries.filter(o.matches).length,
  }));
}

function option(filter: ReleaseFilter): Option {
  return (
    fixed.find((o) => o.value === filter) ??
    (filter.startsWith(statusPrefix) ? statusOption(filter.slice(statusPrefix.length)) : fixed[0])
  );
}

/** The entries shown for a filter, in the order of the plan. */
export function filterReleases(entries: SubmissionEntry[], filter: ReleaseFilter) {
  return entries.filter(option(filter).matches);
}

export function releaseFilterLabel(filter: ReleaseFilter) {
  return option(filter).label;
}
