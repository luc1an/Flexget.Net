import { alpha, createTheme } from '@mui/material/styles';
import { isBackdropUrl } from './artworkPresentation';
export type ThemeMode = 'light' | 'dark';
export const themeStorageKey = 'flexget.theme';
export const themeNames = ['midnight', 'obsidian', 'daylight'] as const;
export type ThemeName = (typeof themeNames)[number];
export type Appearance = { theme: ThemeName; opacity: number; brightness: number };
export const themeLabels: Record<ThemeName, string> = {
  midnight: 'Midnight Glass',
  obsidian: 'Obsidian Glass',
  daylight: 'Daylight Glass',
};
export const appearanceDefaults = (theme: ThemeName = 'midnight'): Appearance => ({
  theme,
  opacity: 90,
  brightness: 100,
});
const colors = {
  midnight: {
    background: '#080f20',
    surface: '#14233b',
    inset: '#0e192c',
    accent: '#87d9ff',
    secondary: '#81e4df',
    text: '#edf5ff',
    muted: '#b0c2db',
    border: '#354966',
  },
  obsidian: {
    background: '#101112',
    surface: '#222325',
    inset: '#191a1c',
    accent: '#ffb36b',
    secondary: '#efc77f',
    text: '#f5f2ef',
    muted: '#bfb8b1',
    border: '#48433f',
  },
  daylight: {
    background: '#eaf0f6',
    surface: '#ffffff',
    inset: '#f2f6fb',
    accent: '#175ea8',
    secondary: '#176774',
    text: '#192c42',
    muted: '#405268',
    border: '#c4d2e1',
  },
};

/** Semantic surfaces shared by the shell, media cards and operational controls. */
export function makeTheme(
  name: ThemeName | ThemeMode = 'midnight',
  adjustments?: Partial<Appearance>,
  backdropUrl?: string | null,
) {
  const resolved = name === 'dark' ? 'obsidian' : name === 'light' ? 'daylight' : name;
  const c = colors[resolved];
  const dark = resolved !== 'daylight';
  const mode = dark ? 'dark' : 'light';
  const opacity = Math.max(80, Math.min(98, adjustments?.opacity ?? 90)) / 100;
  const requestedBrightness = Math.max(85, Math.min(110, adjustments?.brightness ?? 100)) / 100;
  const brightness = dark ? requestedBrightness : 1 + (requestedBrightness - 1) * 0.25;
  const background =
    '#' +
    c.background
      .slice(1)
      .match(/../g)!
      .map((x) =>
        Math.min(255, Math.round(parseInt(x, 16) * brightness))
          .toString(16)
          .padStart(2, '0'),
      )
      .join('');
  const border = c.border;
  const insetSurface = c.inset;
  const focus = c.accent;
  const glass = {
    surface: alpha(c.surface, opacity),
    overlay: alpha(c.surface, 0.98),
    navigation: alpha(c.surface, Math.min(0.98, opacity + 0.04)),
    reflection: `linear-gradient(135deg, ${alpha(dark ? '#ffffff' : c.accent, dark ? 0.045 : 0.025)}, transparent 55%)`,
    background: `radial-gradient(ellipse at 75% 0%, ${alpha(c.accent, dark ? 0.09 : 0.06)}, transparent 60%), ${background}`,
    blur: 'blur(18px)',
    shadow: dark ? '0 12px 32px #00000024' : '0 8px 28px #19344f0c',
  };
  return createTheme({
    palette: {
      mode,
      primary: { main: c.accent, contrastText: dark ? '#142032' : '#FFFFFF' },
      secondary: { main: c.secondary },
      background: { default: background, paper: c.surface },
      text: { primary: c.text, secondary: c.muted },
      divider: border,
      action: {
        selected: alpha(c.accent, 0.14),
        hover: alpha(c.accent, 0.07),
        focus: alpha(c.accent, 0.2),
      },
      info: { main: dark ? '#90caff' : '#1f64a3' },
      success: { main: dark ? '#75CEA1' : '#237447' },
      warning: { main: dark ? '#EAC077' : '#805000' },
      error: { main: dark ? '#F18B8B' : '#BB3333' },
    },
    shape: { borderRadius: 16 },
    typography: {
      fontFamily:
        'Inter, ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif',
      fontSize: 14,
      body1: { lineHeight: 1.65 },
      body2: { lineHeight: 1.6 },
      subtitle2: { fontWeight: 650 },
      h4: { fontSize: 'clamp(1.5rem, 3vw, 1.9rem)', fontWeight: 700, letterSpacing: '-0.035em' },
      h5: { fontSize: '1.35rem', letterSpacing: '-0.025em' },
      h6: { fontSize: '1.05rem', fontWeight: 650 },
      button: { textTransform: 'none', fontWeight: 600 },
      overline: { fontSize: '0.65rem', fontWeight: 700, letterSpacing: '0.13em' },
    },
    components: {
      MuiCssBaseline: {
        styleOverrides: {
          html: { colorScheme: mode, scrollPaddingTop: 24 },
          body: {
            overflowWrap: 'break-word',
            background: glass.background,
            backgroundAttachment: 'fixed',
            isolation: 'isolate',
            position: 'relative',
            minHeight: '100vh',
            '&::before': {
              content: isBackdropUrl(backdropUrl) ? '""' : 'none',
              position: 'fixed',
              inset: 0,
              zIndex: -1,
              pointerEvents: 'none',
              backgroundImage: `url("${isBackdropUrl(backdropUrl) ? backdropUrl : ''}")`,
              backgroundSize: 'cover',
              backgroundPosition: 'center',
              filter: `brightness(${requestedBrightness})`,
            },
            '&::after': {
              content: isBackdropUrl(backdropUrl) ? '""' : 'none',
              position: 'fixed',
              inset: 0,
              zIndex: -1,
              pointerEvents: 'none',
              // Keep the readability veil independent of image brightness.
              backgroundColor: alpha(dark ? '#000000' : '#ffffff', dark ? 0.8 : 0.86),
            },
          },
          '::selection': { background: alpha(c.accent, 0.3) },
          '[data-glass="navigation"], [data-glass="header"]': {
            background: `${glass.reflection}, ${glass.navigation}`,
            backdropFilter: glass.blur,
          },
          '[data-media-card]': { boxShadow: glass.shadow, '&:hover': { borderColor: c.accent } },
          ':focus-visible': {
            outline: `2px solid ${focus}`,
            outlineOffset: 3,
          },
          '@media (prefers-reduced-motion: reduce)': {
            '*, *::before, *::after': {
              animation: 'none !important',
              transition: 'none !important',
              scrollBehavior: 'auto !important',
            },
          },
        },
      },
      MuiButtonBase: {
        styleOverrides: {
          root: { '&.Mui-focusVisible': { outline: `2px solid ${focus}`, outlineOffset: 3 } },
        },
      },
      MuiPaper: {
        styleOverrides: {
          root: {
            backgroundColor: glass.surface,
            backgroundImage: glass.reflection,
            backdropFilter: glass.blur,
            borderColor: border,
          },
        },
      },
      MuiPopover: { styleOverrides: { paper: { backgroundColor: glass.overlay } } },
      MuiDrawer: { styleOverrides: { paper: { backgroundColor: glass.overlay } } },
      MuiDialog: {
        styleOverrides: {
          paper: {
            backgroundColor: glass.overlay,
            border: '1px solid',
            borderColor: border,
            borderRadius: 16,
            margin: 16,
            maxHeight: 'calc(100% - 32px)',
          },
        },
      },
      MuiDialogTitle: { styleOverrides: { root: { padding: '24px 24px 16px', fontWeight: 700 } } },
      MuiDialogContent: {
        styleOverrides: { root: { padding: 24, '&:first-of-type': { paddingTop: 8 } } },
      },
      MuiDialogActions: {
        styleOverrides: {
          root: {
            padding: '16px 24px',
            borderTop: '1px solid',
            borderColor: border,
            flexWrap: 'wrap',
            gap: 8,
          },
        },
      },
      MuiAccordion: {
        styleOverrides: {
          root: {
            backgroundImage: glass.reflection,
            borderRadius: 12,
            '&:before': { display: 'none' },
            '&.Mui-expanded': { margin: 0 },
          },
        },
      },
      MuiAccordionSummary: {
        styleOverrides: { root: { minHeight: 60 }, content: { fontWeight: 600 } },
      },
      MuiAlert: {
        styleOverrides: {
          root: { borderRadius: 10, alignItems: 'flex-start' },
          message: { minWidth: 0 },
        },
      },
      MuiOutlinedInput: {
        styleOverrides: {
          root: { borderRadius: 8, backgroundColor: alpha(insetSurface, 0.9) },
        },
      },
      MuiTableContainer: {
        styleOverrides: {
          root: {
            border: '1px solid',
            borderColor: border,
            borderRadius: 8,
            marginTop: 16,
          },
        },
      },
      MuiTableRow: { styleOverrides: { root: { '&:last-child td': { borderBottom: 0 } } } },
      MuiTablePagination: {
        styleOverrides: {
          toolbar: {
            flexWrap: 'wrap',
            justifyContent: 'flex-end',
            paddingTop: 8,
            paddingBottom: 8,
          },
          spacer: { flex: '1 1 0%' },
        },
      },
      MuiTooltip: { defaultProps: { arrow: true } },

      MuiCard: {
        defaultProps: { variant: 'outlined' },
        styleOverrides: {
          root: {
            backgroundImage: glass.reflection,
            boxShadow: glass.shadow,
          },
        },
      },
      MuiCardContent: {
        styleOverrides: {
          root: {
            padding: 24,
            '&:last-child': { paddingBottom: 24 },
            '@media (max-width: 599px)': { padding: 16, '&:last-child': { paddingBottom: 16 } },
          },
        },
      },
      MuiButton: {
        defaultProps: { disableElevation: true },
        styleOverrides: {
          root: {
            borderRadius: 10,
            minHeight: 36,
            '&.active': {
              border: `1px solid ${alpha(c.accent, 0.4)}`,
              backgroundImage: `linear-gradient(110deg, ${alpha(c.accent, 0.2)}, ${alpha(c.accent, 0.05)})`,
              boxShadow: `inset 0 1px 0 ${alpha(c.accent, 0.12)}`,
            },
          },
        },
      },
      MuiTextField: { defaultProps: { size: 'small' } },
      MuiTableCell: {
        styleOverrides: {
          head: {
            backgroundColor: insetSurface,
            fontWeight: 700,
            color: c.muted,
            fontSize: 11,
            textTransform: 'uppercase',
            letterSpacing: '0.06em',
          },
          body: { fontSize: 13 },
          root: { padding: '14px 16px' },
        },
      },
      MuiChip: { styleOverrides: { root: { borderRadius: 6, fontSize: 11, fontWeight: 600 } } },
      MuiListItemButton: {
        styleOverrides: {
          root: { '&.Mui-selected': { borderLeft: '3px solid', borderLeftColor: 'primary.main' } },
        },
      },
    },
  });
}
