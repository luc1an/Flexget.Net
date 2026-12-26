import { Box, Skeleton, Stack, Typography } from '@mui/material';
import InboxOutlinedIcon from '@mui/icons-material/InboxOutlined';

/** Static placeholders respect reduced motion and never imply operational progress. */
export function LoadingState({ label, posters = false }: { label: string; posters?: boolean }) {
  return (
    <Box role="status" aria-label={label} sx={{ py: 2 }}>
      <Box
        aria-hidden="true"
        sx={{
          display: 'grid',
          gap: 2,
          gridTemplateColumns: posters ? 'repeat(auto-fit, minmax(130px, 1fr))' : '1fr',
        }}
      >
        {Array.from({ length: posters ? 6 : 3 }, (_, index) => (
          <Skeleton key={index} animation={false} variant="rounded" height={posters ? 240 : 48} />
        ))}
      </Box>
    </Box>
  );
}

export function EmptyState({ title, description }: { title: string; description?: string }) {
  return (
    <Stack alignItems="center" spacing={1} sx={{ px: 2, py: 4, textAlign: 'center' }}>
      <InboxOutlinedIcon
        aria-hidden="true"
        sx={{ color: 'text.secondary', fontSize: 32, mb: 0.5 }}
      />
      <Typography variant="subtitle2">{title}</Typography>
      {description && (
        <Typography variant="body2" color="text.secondary" sx={{ maxWidth: 440 }}>
          {description}
        </Typography>
      )}
    </Stack>
  );
}
