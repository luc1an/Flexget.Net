import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it } from 'vitest';
import { getContrastRatio } from '@mui/material/styles';
import { EmptyState, LoadingState } from '../src/Presentation';
import { MediaThumbnail } from '../src/MediaThumbnail';
import { makeTheme } from '../src/theme';

afterEach(cleanup);

it('announces loading without presenting placeholder content as data', () => {
  render(<LoadingState label="Loading series" posters />);
  const status = screen.getByRole('status', { name: 'Loading series' });
  expect(status.querySelector('[aria-hidden="true"]')).not.toBeNull();
  expect(screen.queryByRole('img')).toBeNull();
});

it('gives an empty collection an explanation and next step', () => {
  render(
    <EmptyState title="No matching series." description="Try another name or change the filter." />,
  );
  expect(screen.getByText('No matching series.')).toBeTruthy();
  expect(screen.getByText('Try another name or change the filter.')).toBeTruthy();
});

it('uses verified artwork and falls back after failure, then accepts a new poster', () => {
  const url = 'https://image.tmdb.org/t/p/w185/abc.jpg';
  const { rerender } = render(<MediaThumbnail name="Series" url={url} size="poster" />);
  fireEvent.error(screen.getByRole('img', { name: 'Series poster' }));
  expect(screen.getByRole('img', { name: 'Artwork unavailable for Series' })).toBeTruthy();
  rerender(
    <MediaThumbnail name="Series" url="https://image.tmdb.org/t/p/w185/def.jpg" size="poster" />,
  );
  expect(screen.getByRole('img', { name: 'Series poster' }).getAttribute('src')).toContain(
    'def.jpg',
  );
  rerender(<MediaThumbnail name="Series" url="https://untrusted.example/poster.jpg" />);
  expect(screen.queryByRole('img', { name: 'Series poster' })).toBeNull();
});

it.each(['light', 'dark'] as const)(
  'keeps essential text and button contrast accessible in %s mode',
  (mode) => {
    const { palette } = makeTheme(mode);
    for (const background of [palette.background.default, palette.background.paper]) {
      expect(getContrastRatio(palette.text.primary, background)).toBeGreaterThanOrEqual(4.5);
      expect(getContrastRatio(palette.text.secondary, background)).toBeGreaterThanOrEqual(4.5);
    }
    expect(
      getContrastRatio(palette.primary.main, palette.primary.contrastText),
    ).toBeGreaterThanOrEqual(4.5);
  },
);
