import { cleanup, render, screen, fireEvent } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { getContrastRatio } from '@mui/material/styles';
import { afterEach, expect, it } from 'vitest';
import { AppearanceProvider, AppearanceSettings, appearanceStorageKey, readAppearance } from '../src/Appearance';
import { makeTheme, themeNames, themeStorageKey } from '../src/theme';

afterEach(() => { cleanup(); localStorage.clear(); });
it('defaults to Midnight and migrates an explicitly saved legacy preference', () => {
  expect(readAppearance().theme).toBe('midnight');
  localStorage.setItem(themeStorageKey, 'light'); expect(readAppearance().theme).toBe('daylight');
  localStorage.setItem(themeStorageKey, 'dark'); expect(readAppearance().theme).toBe('obsidian');
  localStorage.setItem(appearanceStorageKey, '{broken'); expect(readAppearance().theme).toBe('midnight');
});
it('applies, persists and resets all appearance controls without reloading', async () => {
  const view = render(<AppearanceProvider><AppearanceSettings /></AppearanceProvider>);
  await userEvent.click(screen.getByRole('combobox', { name: 'Application theme' }));
  await userEvent.click(screen.getByRole('option', { name: 'Daylight Glass' }));
  expect(readAppearance().theme).toBe('daylight');
  fireEvent.change(screen.getByRole('slider', { name: 'Glass transparency' }), { target: { value: '18' } });
  fireEvent.change(screen.getByRole('slider', { name: 'Background brightness' }), { target: { value: '88' } });
  expect(readAppearance()).toEqual({ theme: 'daylight', opacity: 82, brightness: 88 });
  view.unmount(); render(<AppearanceProvider><AppearanceSettings /></AppearanceProvider>);
  expect(screen.getByRole('slider', { name: 'Background brightness' }).getAttribute('value')).toBe('88');
  await userEvent.click(screen.getByRole('button', { name: 'Reset to theme defaults' }));
  expect(readAppearance()).toEqual({ theme: 'daylight', opacity: 90, brightness: 100 });
});
it.each(themeNames)('keeps text, accents and statuses readable at the limits in %s', name => {
  for (const opacity of [80, 98]) for (const brightness of [85, 110]) {
    const { palette } = makeTheme(name, { opacity, brightness });
    for (const background of [palette.background.default, palette.background.paper]) {
      for (const text of [palette.text.primary, palette.text.secondary, palette.primary.main, palette.success.main, palette.warning.main, palette.error.main])
        expect(getContrastRatio(text, background), `${text} on ${background}`).toBeGreaterThanOrEqual(4.5);
    }
    expect(getContrastRatio(palette.primary.main, palette.primary.contrastText)).toBeGreaterThanOrEqual(4.5);
  }
});
