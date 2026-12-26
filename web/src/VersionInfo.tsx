import { useEffect, useState } from 'react';
import {
  Alert,
  Box,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Stack,
  Typography,
} from '@mui/material';
import { api } from './api';
import { buildsDiffer, frontendBuild, type BuildInformation } from './version';

function BuildDetails({ label, build }: { label: string; build: BuildInformation }) {
  return (
    <Box>
      <Typography fontWeight={600}>{label}</Typography>
      <Typography variant="body2">Application version: {build.applicationVersion}</Typography>
      <Typography variant="body2">Commit: {build.shortCommit}</Typography>
      <Typography variant="body2" sx={{ overflowWrap: 'anywhere' }}>
        Branch: {build.branch}
      </Typography>
      <Typography variant="body2">Built (UTC): {build.buildDate ?? 'Unknown'}</Typography>
      <Typography variant="body2">
        Upstream reference: FlexGet {build.upstreamReferenceVersion}
      </Typography>
    </Box>
  );
}

export default function VersionInfo() {
  const [open, setOpen] = useState(false);
  const [backend, setBackend] = useState<BuildInformation | null>(null);
  const [status, setStatus] = useState<'loading' | 'ready' | 'error'>('loading');
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setStatus('loading');
    api
      .version(controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) {
          setBackend(value);
          setStatus('ready');
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setBackend(null);
          setStatus('error');
        }
      });
    return () => controller.abort();
  }, [attempt]);
  const mismatch = backend !== null && buildsDiffer(frontendBuild, backend);
  return (
    <>
      <Button
        size="small"
        onClick={() => setOpen(true)}
        aria-label="About FlexGet.NET"
        color={mismatch ? 'warning' : 'inherit'}
        sx={{ textTransform: 'none', justifyContent: 'flex-start', px: 0 }}
      >
        {frontendBuild.applicationVersion} · {frontendBuild.shortCommit}
        {mismatch ? ' · mismatch' : ''}
      </Button>
      {mismatch && (
        <Typography variant="caption" color="warning.main" display="block" role="status">
          Frontend/backend version mismatch
        </Typography>
      )}
      <Dialog
        open={open}
        onClose={() => setOpen(false)}
        fullWidth
        maxWidth="sm"
        aria-labelledby="about-title"
      >
        <DialogTitle id="about-title">About FlexGet.NET</DialogTitle>
        <DialogContent>
          <Stack spacing={2}>
            <BuildDetails label="Frontend" build={frontendBuild} />
            {status === 'loading' ? (
              <Typography role="status">Loading backend build information…</Typography>
            ) : status === 'error' ? (
              <Alert
                severity="warning"
                action={
                  <Button color="inherit" onClick={() => setAttempt((a) => a + 1)}>
                    Retry
                  </Button>
                }
              >
                Backend build information unavailable.
              </Alert>
            ) : (
              backend && <BuildDetails label="Backend" build={backend} />
            )}
            {mismatch && (
              <Alert severity="warning">
                Frontend and backend builds differ. Refresh the page; if this persists, deploy
                matching images.
              </Alert>
            )}
            {backend && (frontendBuild.commit === 'unknown' || backend.commit === 'unknown') && (
              <Alert severity="info">
                Commit metadata is unavailable for one or both builds. Build identity could not be
                fully verified.
              </Alert>
            )}
            <Typography variant="body2" color="text.secondary">
              Compatibility target: FlexGet {frontendBuild.upstreamReferenceVersion} is the upstream
              reference version. This does not imply complete compatibility.
            </Typography>
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setOpen(false)}>Close</Button>
        </DialogActions>
      </Dialog>
    </>
  );
}
