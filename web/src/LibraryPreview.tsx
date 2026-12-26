import { useEffect, useState } from 'react';
import { Box, Button, Card, CardActionArea, CardContent, Stack, Typography } from '@mui/material';
import { Link } from 'react-router-dom';
import { api, type SeriesSummary } from './api';
import { MediaThumbnail } from './MediaThumbnail';

/** A small reading of the same authority-aware library, never a separate collection. */
export function LibraryPreview() {
  const [items, setItems] = useState<SeriesSummary[]>([]);
  useEffect(() => {
    const controller = new AbortController();
    void api
      .series({ page: 1, perPage: 4, query: '', inConfig: 'all', order: 'asc' }, controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) setItems(value.items);
      })
      .catch(() => {
        /* The full workspace owns actionable library diagnostics. */
      });
    return () => controller.abort();
  }, []);
  if (!items.length) return null;
  return (
    <Card>
      <CardContent>
        <Stack direction="row" justifyContent="space-between" alignItems="center" sx={{ mb: 2 }}>
          <Typography variant="h6">Series collection</Typography>
          <Button component={Link} to="/series">
            View library →
          </Button>
        </Stack>
        <Box
          sx={{
            display: 'grid',
            gridTemplateColumns: {
              xs: 'repeat(2, minmax(0, 1fr))',
              sm: 'repeat(4, minmax(0, 1fr))',
            },
            gap: 2,
          }}
        >
          {items.map((item) => (
            <Card key={item.id} data-media-card>
              <CardActionArea
                component={Link}
                to={`/series/${encodeURIComponent(item.id)}`}
                sx={{
                  p: 1,
                  height: '100%',
                  display: 'flex',
                  flexDirection: 'column',
                  justifyContent: 'flex-start',
                  gap: 1,
                }}
              >
                <MediaThumbnail url={item.artwork_url} name={item.name} size="poster" />
                <Typography variant="subtitle2" sx={{ alignSelf: 'flex-start' }}>
                  {item.name}
                </Typography>
              </CardActionArea>
            </Card>
          ))}
        </Box>
      </CardContent>
    </Card>
  );
}
