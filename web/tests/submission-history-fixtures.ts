// A synthetic history shaped like the confirmed production answer: 18 manual submissions that
// record a prefixed source identifier and 5 scheduled task executions that record the SHA-256
// digest of the configuration bytes they were authorized for. No value comes from a real system.

const hex = (seed: number, length: number) => {
  let out = '';
  let x = seed * 2654435761 + 97;
  while (out.length < length) {
    x = (x * 1103515245 + 12345) % 2147483648;
    out += x.toString(16).padStart(8, '0');
  }
  return out.slice(0, length);
};

/** A receipt as the server serializes it. */
export type Receipt = { id: string; sourceGeneration: string; [field: string]: unknown };

/** The digest shared by every scheduled receipt (one configuration, unchanged between runs). */
export const scheduledGeneration = hex(7, 64);

export function manualReceipt(index: number): Receipt {
  const movie = index % 2 === 0;
  return {
    id: 'exec-' + hex(100 + index, 32),
    task: 'Manual add',
    sourceGeneration: 'src-' + hex(200 + index, 16),
    mode: 'execute',
    status: 'completed',
    startedAt: new Date(Date.UTC(2026, 10, 1 + index, 12)).toISOString(),
    finishedAt: new Date(Date.UTC(2026, 10, 1 + index, 12, 1)).toISOString(),
    learning: 'not-implemented-legacy-read-only',
    origin: 'manual',
    orderingMode: 'python-compatible',
    canRemove: true,
    entries: [
      {
        id: 'E1',
        title: movie ? `Synthetic Film ${index} 2021 1080p` : `Synthetic Show S01E${index + 1}`,
        decision: 'accepted',
        status: 'submitted',
        reason: 'transmission-confirmed',
        infoHash: hex(300 + index, 40),
        torrentId: 10 + index,
        attempts: 1,
        provenance: ['manual:inspected'],
        manual: {
          title: movie ? `Synthetic Film ${index}` : 'Synthetic Show',
          series: movie ? null : 'Synthetic Show',
          season: movie ? null : 1,
          episode: movie ? null : index + 1,
          year: movie ? 2021 : null,
          quality: '1080p webdl',
          confidence: 'high',
          explanation: movie ? 'movie-title-and-year-pattern' : 'native-series-parser-match',
          source: 'torrent-metadata',
          detectedKind: movie ? 'Movie' : 'SeriesEpisode',
          selectedKind: movie ? 'Movie' : 'SeriesEpisode',
          destinationCategory: movie ? 'Movies' : 'Series',
          userSelected: false,
        },
        ...(movie
          ? {
              metadataKind: 'movie',
              metadata: {
                key: hex(400 + index, 64),
                tmdbId: 1000 + index,
                selection: 'automatic',
                title: `Synthetic Film ${index}`,
                year: 2021,
                posterUrl: null,
              },
            }
          : {}),
      },
    ],
  };
}

export function scheduledReceipt(index: number): Receipt {
  const entries = Array.from({ length: 100 }, (_, i) => {
    const accepted = i < 2;
    return {
      id: 'E' + (i + 1),
      title: `Synthetic Feed Release ${index}.${i}`,
      decision: accepted ? 'accepted' : 'rejected',
      status: accepted ? 'submitted' : 'filtered-out',
      reason: accepted ? 'transmission-confirmed' : 'series-not-configured',
      infoHash: accepted ? hex(500 + index * 100 + i, 40) : null,
      torrentId: accepted ? 100 + index * 10 + i : null,
      attempts: accepted ? 1 : 0,
      provenance: accepted ? ['series:accepted', 'quality:1080p'] : ['series:rejected'],
    };
  });
  return {
    id: 'exec-' + hex(600 + index, 32),
    task: 'synthetic_series_task',
    sourceGeneration: scheduledGeneration,
    mode: 'execute',
    status: 'completed',
    startedAt: new Date(Date.UTC(2026, 10, 20 + index, 6)).toISOString(),
    finishedAt: new Date(Date.UTC(2026, 10, 20 + index, 6, 2)).toISOString(),
    learning: 'not-implemented-legacy-read-only',
    origin: 'task',
    orderingMode: 'python-compatible',
    canRemove: false,
    removalProtection: 'This record contains protected execution evidence.',
    entries,
    notifications: [
      ...entries
        .filter((e) => e.decision === 'accepted')
        .map((e, i) => ({
          identity: 'entries.' + i,
          mechanism: 'email',
          status: 'delivered',
          code: null,
          detail: null,
          entryId: e.id,
        })),
      {
        identity: 'task.0',
        mechanism: 'email',
        status: 'failed',
        code: 'notification-delivery-failed',
        detail: null,
        entryId: null,
      },
    ],
  };
}

/** The 23 receipts, newest first as the server returns them. */
export function productionShapedHistory(): Receipt[] {
  return [
    ...Array.from({ length: 5 }, (_, i) => scheduledReceipt(4 - i)),
    ...Array.from({ length: 18 }, (_, i) => manualReceipt(17 - i)),
  ];
}
