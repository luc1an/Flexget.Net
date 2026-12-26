import { LoadingState } from './Presentation';
import { SeriesBackdrop } from './SeriesBackdrop';
import { lazy, Suspense, useState } from 'react';
import {
  Box,
  Button,
  Divider,
  Drawer,
  IconButton,
  Stack,
  Tooltip,
  Typography,
} from '@mui/material';
import DashboardOutlinedIcon from '@mui/icons-material/DashboardOutlined';
import ChecklistOutlinedIcon from '@mui/icons-material/ChecklistOutlined';
import TvOutlinedIcon from '@mui/icons-material/TvOutlined';
import HistoryOutlinedIcon from '@mui/icons-material/HistoryOutlined';
import CalendarMonthOutlinedIcon from '@mui/icons-material/CalendarMonthOutlined';
import ArticleOutlinedIcon from '@mui/icons-material/ArticleOutlined';
import SettingsOutlinedIcon from '@mui/icons-material/SettingsOutlined';
import LightModeOutlinedIcon from '@mui/icons-material/LightModeOutlined';
import DarkModeOutlinedIcon from '@mui/icons-material/DarkModeOutlined';
import MenuIcon from '@mui/icons-material/Menu';
import Series from './Series';
import Tasks from './Tasks';
import VersionInfo from './VersionInfo';
import { ManualTorrentButton, ManualTorrentDialog } from './ManualTorrentDialog';
import { useNavigate } from 'react-router-dom';
import type { ThemeMode } from './theme';
import flexgetBrand from './assets/flexget-brand.svg';
import flexgetBrandDark from './assets/flexget-brand-dark.svg';
import { NavLink, Navigate, Route, Routes, useLocation } from 'react-router-dom';
import { SchedulingPage, ScheduleDetails, RecoveryQueue, RecoveryDetails } from './Scheduling';
import { Dashboard, History, ExecutionDetails, Logs, Settings } from './Management';
const ConfigurationEditor = lazy(() => import('./ConfigurationEditor'));
import { RecoveryPanel } from './Recovery';
import { AccountControl } from './AuthGate';
// Loaded when first opened, so the workspace adds nothing to every other page's first load.
const HistoryDiagnostics = lazy(() => import('./HistoryDiagnostics'));
const SeriesHistory = lazy(() => import('./SeriesHistory'));
import { useParams } from 'react-router-dom';
import { themeLabels } from './theme';
import { useAppearance } from './Appearance';

const navigation = [
  { label: 'Dashboard', path: '/', icon: <DashboardOutlinedIcon />, group: 'Workspace' },
  { label: 'Series', path: '/series', icon: <TvOutlinedIcon />, group: 'Workspace' },
  { label: 'Tasks', path: '/tasks', icon: <ChecklistOutlinedIcon />, group: 'Automation' },
  {
    label: 'Schedule',
    path: '/schedule',
    icon: <CalendarMonthOutlinedIcon />,
    group: 'Automation',
  },
  { label: 'Activity', path: '/history', icon: <HistoryOutlinedIcon />, group: 'Automation' },
  { label: 'Logs', path: '/logs', icon: <ArticleOutlinedIcon />, group: 'System' },
  { label: 'Settings', path: '/settings', icon: <SettingsOutlinedIcon />, group: 'System' },
];

function SeriesRoute() {
  const { id } = useParams();
  const navigate = useNavigate();
  return (
    <Series
      initialId={id}
      onSelect={(value) => navigate(`/series/${encodeURIComponent(value)}`)}
      onClose={() => navigate('/series')}
    />
  );
}
function LegacySeriesRoute() {
  const { id } = useParams();
  const { search } = useLocation();
  return (
    <Navigate to={id ? `/series/${encodeURIComponent(id)}/history${search}` : '/series'} replace />
  );
}

export default function App({
  mode,
  onToggleTheme,
}: {
  mode: ThemeMode;
  onToggleTheme: () => void;
}) {
  const location = useLocation();
  const { value: appearance } = useAppearance();
  const navigate = useNavigate();
  const [submissionRevision, setSubmissionRevision] = useState(0);
  const [menuOpen, setMenuOpen] = useState(false);
  const current =
    navigation.find((item) => item.path === location.pathname)?.label ??
    (location.pathname.startsWith('/schedule/recovery')
      ? 'Operator recovery'
      : location.pathname.startsWith('/schedule/')
        ? 'Schedule details'
        : location.pathname.startsWith('/series/')
          ? 'Series details'
          : location.pathname.startsWith('/settings/')
            ? 'Advanced management'
            : location.pathname.startsWith('/history/')
              ? 'Submission details'
              : location.pathname === '/add'
                ? 'Add torrent'
                : 'Dashboard');
  const sidebar = (
    <Stack sx={{ height: '100%', p: 2.5, overflowY: 'auto' }}>
      <Box
        component="img"
        src={mode === 'dark' ? flexgetBrandDark : flexgetBrand}
        alt="FlexGet.NET"
        sx={{ width: 172, height: 42, objectFit: 'contain', objectPosition: 'left', mb: 4 }}
      />
      <Box component="nav" aria-label="Main navigation">
        {navigation.map((item, index) => (
          <Box key={item.path}>
            {(index === 0 || navigation[index - 1].group !== item.group) && (
              <Typography
                variant="overline"
                color="text.secondary"
                sx={{
                  display: 'block',
                  px: 1.5,
                  mt: index ? 3 : 0,
                  mb: 1,
                  fontSize: 10,
                  letterSpacing: '0.14em',
                }}
              >
                {item.group}
              </Typography>
            )}
            <Button
              component={NavLink}
              to={item.path}
              end={item.path === '/'}
              onClick={() => setMenuOpen(false)}
              startIcon={item.icon}
              aria-current={location.pathname === item.path ? 'page' : undefined}
              sx={{
                width: '100%',
                justifyContent: 'flex-start',
                px: 1.5,
                py: 1.1,
                mb: 0.5,
                color: 'text.secondary',
                '&.active': { bgcolor: 'action.selected', color: 'primary.main' },
              }}
            >
              {item.label}
            </Button>
          </Box>
        ))}
      </Box>
      <Box sx={{ flex: 1, minHeight: 32 }} />
      <Divider sx={{ mb: 2 }} />
      <Box sx={{ mb: 1.5 }}>
        <AccountControl />
      </Box>
      <Stack direction="row" alignItems="center" justifyContent="space-between">
        <Button
          size="small"
          component={NavLink}
          to="/settings?section=appearance"
          onClick={() => setMenuOpen(false)}
        >
          Appearance
        </Button>
        <Tooltip title={`${themeLabels[appearance.theme]} ? cycle themes`}>
          <IconButton onClick={onToggleTheme} aria-label="Toggle color theme">
            {mode === 'light' ? <DarkModeOutlinedIcon /> : <LightModeOutlinedIcon />}
          </IconButton>
        </Tooltip>
      </Stack>
      <VersionInfo />
    </Stack>
  );
  return (
    <Box sx={{ minHeight: '100vh', display: 'flex' }}>
      <SeriesBackdrop />
      <Box
        component="a"
        href="#main-content"
        sx={{
          position: 'fixed',
          top: 8,
          left: 8,
          zIndex: 1500,
          p: 1.5,
          bgcolor: 'background.paper',
          color: 'primary.main',
          borderRadius: 1,
          transform: 'translateY(-160%)',
          '&:focus': { transform: 'translateY(0)' },
        }}
      >
        Skip to content
      </Box>
      <Box
        component="aside"
        data-glass="navigation"
        sx={{
          display: { xs: 'none', md: 'block' },
          width: 232,
          position: 'fixed',
          inset: '0 auto 0 0',
          borderRight: 1,
          borderColor: 'divider',
        }}
      >
        {sidebar}
      </Box>
      <Drawer
        open={menuOpen}
        onClose={() => setMenuOpen(false)}
        sx={{ '& .MuiDrawer-paper': { width: 250 } }}
      >
        {sidebar}
      </Drawer>
      <Box sx={{ ml: { md: '232px' }, flex: 1, minWidth: 0 }}>
        <Stack
          component="header"
          data-glass="header"
          direction="row"
          alignItems="center"
          spacing={2}
          sx={{
            px: { xs: 2, lg: 5 },
            minHeight: { xs: 68, md: 80 },
            gap: 1,
            borderBottom: 1,
            borderColor: 'divider',
          }}
        >
          <IconButton
            aria-label="Open navigation"
            onClick={() => setMenuOpen(true)}
            sx={{ display: { md: 'none' } }}
          >
            <MenuIcon />
          </IconButton>
          <Typography component="h1" variant="h5" sx={{ flex: 1, fontWeight: 700 }}>
            {current}
          </Typography>
          {location.pathname !== '/' && (
            <ManualTorrentButton onSubmitted={() => setSubmissionRevision((value) => value + 1)} />
          )}
        </Stack>
        <Box
          component="main"
          id="main-content"
          tabIndex={-1}
          sx={{ p: { xs: 2, sm: 3, lg: 5 }, maxWidth: 1600, mx: 'auto' }}
        >
          <Routes>
            <Route path="/" element={<Dashboard refreshKey={submissionRevision} />} />
            <Route
              path="/add"
              element={
                <ManualTorrentDialog
                  open
                  onClose={() => navigate('/')}
                  onSubmitted={() => setSubmissionRevision((value) => value + 1)}
                />
              }
            />
            <Route path="/tasks" element={<Tasks />} />
            <Route path="/series/:id?" element={<SeriesRoute />} />
            <Route path="/history" element={<History refreshKey={submissionRevision} />} />
            <Route path="/history/:id" element={<ExecutionDetails />} />
            <Route path="/schedule" element={<SchedulingPage />} />
            <Route path="/schedule/recovery" element={<RecoveryQueue />} />
            <Route path="/schedule/recovery/:occurrenceId" element={<RecoveryDetails />} />
            <Route path="/schedule/:id" element={<ScheduleDetails />} />
            <Route path="/logs" element={<Logs />} />
            <Route path="/native-history" element={<Navigate to="/settings/recovery" replace />} />
            <Route path="/native-series" element={<LegacySeriesRoute />} />
            <Route path="/native-series/:id" element={<LegacySeriesRoute />} />
            <Route path="/settings/recovery" element={<RecoveryPanel />} />
            <Route
              path="/settings/history"
              element={
                <Suspense fallback={<LoadingState label="Loading history diagnostics" />}>
                  <HistoryDiagnostics />
                </Suspense>
              }
            />
            <Route
              path="/series/:id/history"
              element={
                <Suspense fallback={<LoadingState label="Loading series history" />}>
                  <SeriesHistory />
                </Suspense>
              }
            />
            <Route path="/settings" element={<Settings />} />
            <Route
              path="/configuration"
              element={
                <Suspense fallback={<LoadingState label="Loading configuration editor" />}>
                  <ConfigurationEditor />
                </Suspense>
              }
            />
            <Route path="*" element={<Navigate to="/" replace />} />
          </Routes>
        </Box>
      </Box>
    </Box>
  );
}
