import { useEffect, useState } from 'react';
import { Card, CardContent, Stack, Typography } from '@mui/material';
import { manualTorrentApi, type ManualDestination } from './manualTorrentApi';

export function ManualDestinationSettings() {
  const [routes, setRoutes] = useState<ManualDestination[] | null>(null),
    [error, setError] = useState(false);
  useEffect(() => {
    const c = new AbortController();
    manualTorrentApi
      .destinations(c.signal)
      .then((v) => {
        if (!c.signal.aborted) setRoutes(v);
      })
      .catch(() => {
        if (!c.signal.aborted) setError(true);
      });
    return () => c.abort();
  }, []);
  return (
    <Card>
      <CardContent>
        <Stack spacing={1}>
          <Typography variant="h6">Manual torrent destinations</Typography>
          <Typography variant="body2">
            Read-only deployment settings. These paths belong to the Transmission server and do not
            require writable media mounts in this application.
          </Typography>
          {error ? (
            <Typography color="error">
              Destination configuration is unavailable or invalid.
            </Typography>
          ) : routes ? (
            routes.map((d) => (
              <Typography key={d.category} sx={{ overflowWrap: 'anywhere' }}>
                {d.category}: {d.path ?? 'Not configured'}
              </Typography>
            ))
          ) : (
            <Typography>Loading destinations…</Typography>
          )}
        </Stack>
      </CardContent>
    </Card>
  );
}
