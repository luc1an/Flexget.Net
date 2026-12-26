import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react';
import {
  Box,
  Button,
  Card,
  CardContent,
  CssBaseline,
  MenuItem,
  Slider,
  Stack,
  TextField,
  ThemeProvider,
  Typography,
} from '@mui/material';
import {
  appearanceDefaults,
  makeTheme,
  themeLabels,
  themeNames,
  themeStorageKey,
  type Appearance,
  type ThemeName,
} from './theme';

export const appearanceStorageKey = 'flexget.appearance';
export function readAppearance(): Appearance {
  try {
    const raw = localStorage.getItem(appearanceStorageKey);
    if (raw) {
      const value = JSON.parse(raw) as Appearance;
      if (
        themeNames.includes(value.theme) &&
        Number.isFinite(value.opacity) &&
        Number.isFinite(value.brightness)
      )
        return {
          theme: value.theme,
          opacity: Math.max(80, Math.min(98, value.opacity)),
          brightness: Math.max(85, Math.min(110, value.brightness)),
        };
    }
    const legacy = localStorage.getItem(themeStorageKey);
    return appearanceDefaults(
      legacy === 'light' ? 'daylight' : legacy === 'dark' ? 'obsidian' : 'midnight',
    );
  } catch {
    return appearanceDefaults();
  }
}
const AppearanceContext = createContext({
  value: appearanceDefaults(),
  update: (_: Appearance) => {},
  backdrop: null as string | null,
  setBackdrop: (_: string | null) => {},
  artworkRevision: 0,
  artworkChanged: () => {},
});
export const useAppearance = () => useContext(AppearanceContext);

export function AppearanceProvider({ children }: { children: ReactNode }) {
  const [value, setValue] = useState(readAppearance);
  const [backdrop, setBackdrop] = useState<string | null>(null);
  const [artworkRevision, setArtworkRevision] = useState(0);
  const artworkChanged = useCallback(() => {
    setBackdrop(null);
    setArtworkRevision((v) => v + 1);
  }, []);
  const theme = useMemo(() => makeTheme(value.theme, value, backdrop), [value, backdrop]);
  function update(next: Appearance) {
    setValue(next);
    try {
      localStorage.setItem(appearanceStorageKey, JSON.stringify(next));
    } catch {
      /* Still usable when browser storage is disabled. */
    }
  }
  return (
    <AppearanceContext.Provider
      value={{ value, update, backdrop, setBackdrop, artworkRevision, artworkChanged }}
    >
      <ThemeProvider theme={theme}>
        <CssBaseline />
        {children}
      </ThemeProvider>
    </AppearanceContext.Provider>
  );
}

export function AppearanceSettings() {
  const { value, update } = useAppearance();
  return (
    <Card>
      <CardContent>
        <Stack spacing={3}>
          <Box>
            <Typography variant="h6">Appearance</Typography>
            <Typography variant="body2" color="text.secondary">
              Choose the atmosphere for your workspace. Changes apply immediately and are saved in
              this browser.
            </Typography>
          </Box>
          <TextField
            select
            label="Application theme"
            value={value.theme}
            onChange={(event) => update(appearanceDefaults(event.target.value as ThemeName))}
          >
            {themeNames.map((name) => (
              <MenuItem key={name} value={name}>
                {themeLabels[name]}
              </MenuItem>
            ))}
          </TextField>
          <Box>
            <Typography id="glass-opacity-label">Glass transparency</Typography>
            <Slider
              aria-labelledby="glass-opacity-label"
              min={2}
              max={20}
              value={100 - value.opacity}
              valueLabelDisplay="auto"
              valueLabelFormat={(v) => `${v}%`}
              onChange={(_, v) => update({ ...value, opacity: 100 - (v as number) })}
            />
            <Typography variant="caption" color="text.secondary">
              Surfaces stay opaque enough to keep text readable.
            </Typography>
          </Box>
          <Box>
            <Typography id="brightness-label">Background brightness</Typography>
            <Slider
              aria-labelledby="brightness-label"
              min={85}
              max={110}
              value={value.brightness}
              valueLabelDisplay="auto"
              valueLabelFormat={(v) => `${v}%`}
              onChange={(_, v) => update({ ...value, brightness: v as number })}
            />
            <Typography variant="caption" color="text.secondary">
              Uses backdrop artwork from a randomly selected matched series. If none is available,
              the theme background is used.
            </Typography>
          </Box>
          <Button
            variant="outlined"
            sx={{ alignSelf: 'flex-start' }}
            onClick={() => update(appearanceDefaults(value.theme))}
          >
            Reset to theme defaults
          </Button>
        </Stack>
      </CardContent>
    </Card>
  );
}
