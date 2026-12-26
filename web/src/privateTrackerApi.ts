import { get } from './api';
import { executionPost } from './executionApi';

export type PrivateTracker = {
  id: string;
  hostname: string;
  parameterName: string;
  enabled: boolean;
  hasPasskey: boolean;
};
export type TrackerInput = {
  id: string | null;
  hostname: string;
  parameterName: string;
  enabled: boolean;
  passkey?: string;
  removePasskey?: boolean;
};
function tracker(value: PrivateTracker): PrivateTracker {
  if (
    !value ||
    !/^[a-f0-9]{32}$/.test(value.id) ||
    typeof value.hostname !== 'string' ||
    value.hostname.length > 253 ||
    typeof value.parameterName !== 'string' ||
    value.parameterName.length > 128 ||
    typeof value.enabled !== 'boolean' ||
    typeof value.hasPasskey !== 'boolean'
  )
    throw new Error('Invalid tracker settings response.');
  // Explicit allowlist: never retain an unexpected secret-bearing server field.
  return {
    id: value.id,
    hostname: value.hostname,
    parameterName: value.parameterName,
    enabled: value.enabled,
    hasPasskey: value.hasPasskey,
  };
}
export const privateTrackerApi = {
  list: async (signal?: AbortSignal) => {
    const rows = await get<PrivateTracker[]>('/api/execution/trackers', signal);
    if (!Array.isArray(rows) || rows.length > 32)
      throw new Error('Invalid tracker settings response.');
    return rows.map(tracker);
  },
  save: async (input: TrackerInput) =>
    tracker((await executionPost('/api/execution/trackers/save', input)) as PrivateTracker),
  remove: async (id: string) => {
    await executionPost('/api/execution/trackers/' + encodeURIComponent(id) + '/delete');
  },
};
