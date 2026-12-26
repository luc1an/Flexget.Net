import LocalMoviesOutlinedIcon from '@mui/icons-material/LocalMoviesOutlined';
import { Box } from '@mui/material';
import { useState } from 'react';

import { isArtworkUrl } from './artworkPresentation';
export { isArtworkUrl } from './artworkPresentation';

export function MediaThumbnail({
  url,
  name,
  size = 'small',
}: {
  url?: string | null;
  name: string;
  size?: 'small' | 'poster';
}) {
  const [failed, setFailed] = useState<string | null>(null);
  const width = size === 'poster' ? 140 : 40;
  const height = size === 'poster' ? 210 : 60;
  return (
    <Box
      sx={{
        width,
        height,
        flexShrink: 0,
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'action.hover',
        border: 1,
        borderColor: 'divider',
        ...(size === 'poster' && {
          width: '100%',
          maxWidth: 185,
          height: 'auto',
          aspectRatio: '2 / 3',
        }),
        borderRadius: size === 'poster' ? 1 : 0.5,
        overflow: 'hidden',
      }}
    >
      {isArtworkUrl(url) && failed !== url ? (
        <img
          src={url}
          width={width}
          height={height}
          alt={`${name} poster`}
          loading="lazy"
          decoding="async"
          referrerPolicy="no-referrer"
          onError={() => setFailed(url)}
          style={{ objectFit: 'cover', display: 'block', width: '100%', height: '100%' }}
        />
      ) : (
        <Box
          role="img"
          aria-label={`Artwork unavailable for ${name}`}
          sx={{
            color: 'text.secondary',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
          }}
        >
          <LocalMoviesOutlinedIcon sx={{ fontSize: size === 'poster' ? 36 : 20 }} />
        </Box>
      )}
    </Box>
  );
}
