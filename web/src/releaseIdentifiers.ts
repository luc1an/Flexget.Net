/**
 * The canonical identifiers of releases, as the server writes them: S01E07 for an episode, and
 * the number alone for a release of a series that is numbered. The two are never converted.
 */
const sequencePattern = /^(0|[1-9][0-9]{0,9})$/;

/** What `NativeIdentification.Sequence` is called in a response. */
export const isSequence = (identification: string | null | undefined) =>
  identification === 'sequence';

/** At least two digits each, no leading excess. */
function canonicalEpisode(value: string): boolean {
  const m = /^S(\d{2,4})E(\d{2,4})$/.exec(value);
  if (!m) return false;
  const pad = (n: number) => String(n).padStart(2, '0');
  return value === `S${pad(Number(m[1]))}E${pad(Number(m[2]))}`;
}

/** Whether the server accepts the identifier for a series of this numbering. */
export const canonicalIdentifier = (value: string, identification: string | null | undefined) =>
  isSequence(identification) ? sequencePattern.test(value) : canonicalEpisode(value);

/** A number says that it is one; any other identifier is shown as it is. */
export const identifierText = (value: string) =>
  sequencePattern.test(value) ? `Number ${value}` : value;
export const isSequenceIdentifier = (value: unknown): value is string =>
  typeof value === 'string' && sequencePattern.test(value);
