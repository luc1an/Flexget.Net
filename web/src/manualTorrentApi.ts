import { get } from './api';
import { executionPost, submissionRecord, type Submission } from './executionApi';
import {
  categories,
  classification,
  kinds,
  validManual,
  type Classification,
  type DestinationCategory,
  type MediaKind,
} from './torrentTypes';

export type ManualDestination = { category: DestinationCategory; path: string | null };
export type ManualPlan = {
  id: string;
  expiresAt: string;
  classification: Classification;
  selectedKind: MediaKind | null;
  destinationCategory: DestinationCategory | null;
  destination: string | null;
  destinations: ManualDestination[];
  requiresCategoryChoice: boolean;
  enabled: boolean;
  payloadKind: 'magnet' | 'metainfo';
  /** Why this preview cannot be submitted now. */
  restriction?: string | null;
};
function destinations(v: ManualDestination[]) {
  validManual(Array.isArray(v) && v.length === 3 && new Set(v.map((d) => d.category)).size === 3);
  return v.map((d) => {
    validManual(
      categories.includes(d.category) &&
        (d.path === null ||
          (typeof d.path === 'string' &&
            d.path.startsWith('/') &&
            d.path.length <= 4096 &&
            !/[\u0000-\u001f]/.test(d.path))),
    );
    return { category: d.category, path: d.path };
  });
}
function plan(v: ManualPlan): ManualPlan {
  validManual(
    v &&
      /^exec-[a-f0-9]{32}$/.test(v.id) &&
      Number.isFinite(Date.parse(v.expiresAt)) &&
      (v.selectedKind === null || kinds.includes(v.selectedKind)) &&
      (v.destinationCategory === null || categories.includes(v.destinationCategory)) &&
      typeof v.enabled === 'boolean' &&
      typeof v.requiresCategoryChoice === 'boolean' &&
      ['magnet', 'metainfo'].includes(v.payloadKind) &&
      (v.restriction === undefined ||
        v.restriction === null ||
        /^[a-z-]{1,80}$/.test(v.restriction)),
  );
  const routes = destinations(v.destinations);
  const category =
    v.selectedKind === null
      ? null
      : v.selectedKind === 'Movie'
        ? 'Movies'
        : v.selectedKind === 'Unknown'
          ? 'Other'
          : 'Series';
  const detected = classification(v.classification);
  const root = routes.find((d) => d.category === category)?.path ?? null;
  const seriesDestination =
    category === 'Series' &&
    !!detected.series?.trim() &&
    (detected.season !== null || detected.sequenceNumber !== undefined);
  const prefix = root === null ? null : `${root.replace(/\/+$/, '')}/`;
  const suffix =
    prefix && typeof v.destination === 'string' && v.destination.startsWith(prefix)
      ? v.destination.slice(prefix.length).split('/')
      : [];
  const validDestination =
    seriesDestination && root !== null
      ? suffix.length === 2 &&
        !!suffix[0] &&
        !['.', '..'].includes(suffix[0]) &&
        // A number is filed under the year it is added in, which is no part of what it is.
        (detected.season !== null
          ? suffix[1] === `S${detected.season}`
          : /^S[1-9][0-9]{3}$/.test(suffix[1]))
      : v.destination === root;
  validManual(
    v.destinationCategory === category &&
      validDestination &&
      v.requiresCategoryChoice === (v.selectedKind === null),
  );
  return {
    id: v.id,
    expiresAt: v.expiresAt,
    classification: detected,
    selectedKind: v.selectedKind,
    destinationCategory: v.destinationCategory,
    destination: v.destination,
    destinations: routes,
    requiresCategoryChoice: v.requiresCategoryChoice,
    enabled: v.enabled,
    payloadKind: v.payloadKind,
    restriction: v.restriction ?? null,
  };
}
export const manualTorrentApi = {
  inspectSimulation: async (simulationId: string, entryId: string) =>
    plan(
      (await executionPost('/api/execution/manual/inspect-simulation', {
        simulationId,
        entryId,
      })) as ManualPlan,
    ),
  inspectFile: async (file: File) => {
    if (file.size === 0)
      throw new Error('The torrent file is empty. Choose a valid .torrent file.');
    if (file.size > 1048576) throw new Error('The torrent file must be at most 1 MiB.');
    return plan((await executionPost('/api/execution/manual/inspect-file', file)) as ManualPlan);
  },
  inspect: async (url: string) =>
    plan((await executionPost('/api/execution/manual/inspect', { url })) as ManualPlan),
  select: async (planId: string, kind: MediaKind) =>
    plan((await executionPost('/api/execution/manual/selection', { planId, kind })) as ManualPlan),
  confirm: async (planId: string) =>
    submissionRecord(
      (await executionPost('/api/execution/manual/confirm', {
        planId,
        confirm: true,
      })) as Submission,
    ),
  destinations: async (signal?: AbortSignal) =>
    destinations(await get<ManualDestination[]>('/api/execution/manual/destinations', signal)),
};
