// The ordering modes of the release candidates. The identifiers are the same as the
// ones the API uses, in the captured RSS simulation and in the execution preview.
export const orderingModes = ['python-compatible', 'quality-first'] as const;
export type OrderingMode = (typeof orderingModes)[number];
// The default keeps the behaviour of the previous releases: the source order of the feed.
export const defaultOrderingMode: OrderingMode = 'python-compatible';
export const isOrderingMode = (value: unknown): value is OrderingMode =>
  typeof value === 'string' && (orderingModes as readonly string[]).includes(value);
export const orderingModeLabel = (mode: OrderingMode): string =>
  mode === 'quality-first' ? 'Quality first' : 'Python compatible (source order)';
export const orderingModeDescription = (mode: OrderingMode): string =>
  mode === 'quality-first'
    ? 'Candidates are listed by descending parsed quality, then by proper count, then by their position in the captured feed. Candidates without a known quality keep their feed order and stay listed. The listing is a presentation order only: a confirmed execution always submits the candidates in the order of the captured feed.'
    : 'Candidates keep the order of the captured feed. This is the order of the Python FlexGet 3.22.6 compatible pipeline.';
