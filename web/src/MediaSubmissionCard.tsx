import {
  Box,
  Button,
  Card,
  CardActions,
  CardContent,
  Chip,
  Stack,
  Typography,
} from '@mui/material';
import { Link } from 'react-router-dom';
import { MediaThumbnail } from './MediaThumbnail';
import type { Submission } from './executionApi';
import type { MetadataReference } from './metadataApi';
import { label, reasonLabel } from './submissionPresentation';
import { identifierText } from './releaseIdentifiers';

export function SubmissionSourceIndicator({ submission }: { submission: Submission }) {
  return (
    <Stack spacing={0.5}>
      <Chip
        size="small"
        variant="outlined"
        label={submission.origin === 'manual' ? 'Manual' : 'Automated Task'}
        sx={{ alignSelf: 'flex-start' }}
      />
      {submission.origin !== 'manual' && (
        <Typography variant="caption" color="text.secondary">
          {submission.task}
        </Typography>
      )}
    </Stack>
  );
}

export function SubmissionStatus({ submission }: { submission: Submission }) {
  return (
    <Stack spacing={0.5}>
      <Chip
        size="small"
        variant="outlined"
        label={`Execution: ${label(submission.status)}`}
        color={
          ['partial', 'reconciliation-required'].includes(submission.status) ? 'warning' : 'default'
        }
        sx={{ alignSelf: 'flex-start' }}
      />
      {submission.mode === 'dry-run' && (
        <Typography variant="caption">Dry run · no submission</Typography>
      )}
      {submission.entries.slice(0, 3).map((entry) => (
        <Typography
          key={entry.id}
          variant="caption"
          color={entry.status === 'failed' ? 'error.main' : 'text.secondary'}
        >
          {submission.entries.length > 1 ? `${entry.id}: ` : ''}
          {label(entry.status)} · {reasonLabel(entry.reason)}
          {entry.torrentId !== null ? ` · Transmission ID ${entry.torrentId}` : ''}
        </Typography>
      ))}
      {submission.entries.length > 3 && (
        <Typography variant="caption">
          {submission.entries.length - 3} more entry outcomes in details
        </Typography>
      )}
    </Stack>
  );
}

export function MediaSubmissionCard({
  submission,
  metadata,
  onView,
  onRemove,
  onArtwork,
  busy,
  compact = false,
}: {
  submission: Submission;
  metadata?: MetadataReference | null;
  onView: () => void;
  onRemove: () => void;
  onArtwork?: () => void;
  busy: boolean;
  compact?: boolean;
}) {
  const first = submission.entries[0];
  const title = first?.title ?? submission.task;
  const manual = first?.manual;
  metadata = metadata ?? first?.metadata;
  // An association must carry a verified identity. Never infer it from a release title.
  const poster =
    metadata?.tmdbId && ['manual', 'automatic'].includes(metadata.selection)
      ? metadata.posterUrl
      : null;
  return (
    <Card
      component="article"
      aria-label={title}
      sx={{ display: 'flex', flexDirection: 'column', minWidth: 0, boxShadow: 'none' }}
    >
      <CardContent sx={{ flex: 1, ...(compact && { p: 2, '&:last-child': { pb: 2 } }) }}>
        <Stack direction="row" spacing={2}>
          <Box sx={{ width: compact ? 64 : { xs: 64, sm: 88 }, flexShrink: 0 }}>
            <MediaThumbnail url={poster} name={title} size="poster" />
          </Box>
          <Stack spacing={1} sx={{ minWidth: 0, flex: 1 }}>
            <Typography variant="subtitle2" sx={{ overflowWrap: 'anywhere' }}>
              {title}
            </Typography>
            {manual && (
              <Typography variant="caption" color="text.secondary">
                {[
                  manual.year !== null ? String(manual.year) : null,
                  manual.season !== null ? `Season ${manual.season}` : null,
                  manual.episode !== null ? `Episode ${manual.episode}` : null,
                  manual.sequenceNumber ? identifierText(manual.sequenceNumber) : null,
                ]
                  .filter(Boolean)
                  .join(' · ')}
              </Typography>
            )}
            {submission.entries.length > 1 && (
              <Typography variant="caption">
                {submission.entries.length} entries · all outcomes shown below
              </Typography>
            )}
            <SubmissionSourceIndicator submission={submission} />
            <Typography
              component="time"
              dateTime={submission.startedAt}
              variant="caption"
              color="text.secondary"
            >
              {new Date(submission.startedAt).toLocaleString()}
            </Typography>
          </Stack>
        </Stack>
        <Box sx={{ mt: 2 }}>
          <SubmissionStatus submission={submission} />
        </Box>
      </CardContent>
      <CardActions sx={{ px: 2, pb: 2, flexWrap: 'wrap', gap: 0.5 }}>
        <Button onClick={onView} aria-label={`View submission ${submission.task}`}>
          View details
        </Button>
        {!compact && (
          <Button component={Link} to={`/history/${submission.id}`}>
            Execution record
          </Button>
        )}
        {onArtwork && (
          <Button disabled={busy} onClick={onArtwork} aria-label={`Change artwork for ${title}`}>
            Change artwork
          </Button>
        )}
        {!compact && (
          <Button
            color="error"
            disabled={busy || submission.canRemove !== true}
            onClick={onRemove}
            aria-label={`Remove submission ${title}`}
          >
            Remove
          </Button>
        )}
        {!compact && submission.canRemove !== true && (
          <Typography variant="caption" color="text.secondary" sx={{ width: '100%', px: 1 }}>
            {submission.removalProtection ?? 'Protected execution evidence'}
          </Typography>
        )}
      </CardActions>
    </Card>
  );
}
