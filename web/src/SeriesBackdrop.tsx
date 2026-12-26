import { useEffect } from 'react';
import { api, type SeriesSummary } from './api';
import { metadataApi } from './metadataApi';
import { useAppearance } from './Appearance';

/** One session-stable backdrop from a verified series, not from invented media or a poster crop. */
export function SeriesBackdrop() {
  const { setBackdrop, artworkRevision } = useAppearance();
  useEffect(() => {
    const controller = new AbortController();
    let image: HTMLImageElement | undefined;
    async function load() {
      try {
        const parameters = {
          page: 1,
          perPage: 20,
          query: '',
          inConfig: 'all' as const,
          order: 'asc' as const,
        };
        const first = await api.series(parameters, controller.signal);
        if (!first.total || controller.signal.aborted) return;
        // Sample a page throughout the library without loading every series or scanning on navigation.
        const page = 1 + Math.floor(Math.random() * Math.ceil(first.total / first.perPage));
        const reading =
          page === 1 ? first : await api.series({ ...parameters, page }, controller.signal);
        const eligible = (items: SeriesSummary[]) =>
          items.filter(
            (item) =>
              item.metadata?.kind === 'tv' &&
              item.metadata.tmdbId &&
              ['manual', 'automatic'].includes(item.metadata.selection),
          );
        const candidates = eligible(reading.items).length
          ? eligible(reading.items)
          : eligible(first.items);
        const selected = candidates[Math.floor(Math.random() * candidates.length)];
        if (!selected?.metadata || controller.signal.aborted) return;
        const url = await metadataApi.backdrop(selected.metadata.key, controller.signal);
        if (!url || controller.signal.aborted) return;
        image = new Image();
        image.onload = () => {
          if (!controller.signal.aborted) setBackdrop(url);
        };
        image.onerror = () => {
          if (!controller.signal.aborted) setBackdrop(null);
        };
        image.referrerPolicy = 'no-referrer';
        image.src = url;
      } catch {
        /* Optional artwork never prevents using the application. */
      }
    }
    void load();
    return () => {
      controller.abort();
      if (image) {
        image.onload = null;
        image.onerror = null;
      }
      setBackdrop(null);
    };
  }, [setBackdrop, artworkRevision]);
  return null;
}
