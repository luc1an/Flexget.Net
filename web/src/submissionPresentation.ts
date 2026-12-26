import { imdbDiagnostic } from './imdbDiagnostics';
import type { Submission } from './executionApi';

/**
 * Entry outcomes that are submission activity: an actual submission, a duplicate Transmission
 * reported as already present, a failed acquisition or submission attempt, and an attempt whose
 * outcome is not yet known. Blocked, skipped, filtered, rejected, previewed and not attempted
 * candidates are not submissions (production maintenance M1).
 */
export const submissionActivityStatuses = [
  'acquiring',
  'submitting',
  'submitted',
  'already-present',
  'failed',
  'reconciliation-required',
];

/**
 * The submission activity of one receipt, for Submission History: the receipt with only its
 * submission entries, so its title and artwork come from them, or null when it has none. A
 * receipt that requires reconciliation is always kept. The complete receipt is never changed
 * and stays in the execution history.
 */
export function submissionActivity(receipt: Submission): Submission | null {
  const entries = receipt.entries.filter((e) => submissionActivityStatuses.includes(e.status));
  if (entries.length === receipt.entries.length) return receipt;
  if (entries.length === 0) return receipt.status === 'reconciliation-required' ? receipt : null;
  return { ...receipt, entries };
}

/** Decision reasons in words (production maintenance M2, M4, M5); other codes are spelled out. */
const reasons: Record<string, string> = {
  'transmission-rpc-failed':
    'Transmission rejected the request. Check the configured destination, permissions and daemon settings.',
  'no-accepting-rule': 'No rule of the task accepted it.',
  'crossmatch-configuration-unsupported':
    'Not decided: the crossmatch configuration is not supported, so the watchlist could not be checked.',
  'crossmatch-imdb-id-missing':
    'Not decided: the release has no IMDb identifier to check against the watchlist.',
  'sequence-begin-only-requires-native-history':
    'Not submitted: nothing of this numbered series was downloaded before, and only native history verifies where it begins.',
  'sequence-identity-unverified':
    'Not submitted: the names do not agree on one number of one verified series.',
  'series-import-busy': 'Not submitted: the history of the series was being imported.',
  'episode-manually-submitted':
    'Not submitted: this episode was already submitted manually, and what that release was is not verified.',
};
export const reasonLabel = (v: string) =>
  Object.hasOwn(reasons, v) ? reasons[v] : (imdbDiagnostic(v) ?? label(v));
export const label = (v: string) => v.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/[-_:]+/g, ' ');
