import { MediaThumbnail } from './MediaThumbnail';
import {
  Alert,
  Box,
  Chip,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  Typography,
} from '@mui/material';
import { type Submission, type SubmissionEntry } from './executionApi';
import { kindLabel } from './torrentTypes';
import { orderingModeLabel } from './ordering';

import { label, reasonLabel } from './submissionPresentation';
import { filterReleases, releaseFilterLabel, type ReleaseFilter } from './releaseFilter';
import {
  notificationDetail,
  notificationStatusColor,
  notificationStatusLabel,
} from './notificationPresentation';
import { identifierText } from './releaseIdentifiers';

function fallbackNote(value: Submission, entry: SubmissionEntry) {
  if (!entry.fallback) return null;
  const selected =
    value.entries.find((e) => e.id === entry.fallbackFor)?.title ?? entry.fallbackFor;
  if (entry.fallback === 'attempted')
    return `Fallback: tried because ${selected} or an earlier choice was rejected for its content.`;
  return value.mode === 'dry-run'
    ? `Fallback candidate for ${selected}: submitted only if the selected release is rejected for its content.`
    : `Fallback candidate for ${selected}: not used.`;
}

export function SubmissionRows({ value, filter }: { value: Submission; filter?: ReleaseFilter }) {
  // A filter only hides rows: notes such as a fallback's selected release still read the whole plan.
  const shown = filter === undefined ? value.entries : filterReleases(value.entries, filter);
  return (
    <Stack spacing={2}>
      <Typography>
        {value.task} · {label(value.status)}
      </Typography>
      <Typography variant="caption" color="text.secondary">
        Ordering: {orderingModeLabel(value.orderingMode)}
      </Typography>
      <Alert severity="info">
        Submission success means Transmission accepted the torrent, not that the media download
        finished. Imported FlexGet history stays read-only; Python-compatible learning is not
        implemented.
      </Alert>
      {value.mode === 'dry-run' && (
        <Alert severity="info">
          Dry run: no torrent metainfo was downloaded and nothing was sent to Transmission. Required
          torrent content checks run after acquisition and before submission.
        </Alert>
      )}
      {filter !== undefined && (
        <Typography variant="caption" color="text.secondary">
          Showing {shown.length} of {value.entries.length} releases · {releaseFilterLabel(filter)}
        </Typography>
      )}
      <TableContainer>
        <Table size="small" aria-label="Submission outcomes">
          <TableHead>
            <TableRow>
              {['Release', 'Status', 'Reason', 'Attempts'].map((h) => (
                <TableCell key={h}>{h}</TableCell>
              ))}
            </TableRow>
          </TableHead>
          <TableBody>
            {shown.length === 0 && (
              <TableRow>
                <TableCell colSpan={4}>
                  <Typography variant="body2" color="text.secondary">
                    {value.entries.length === 0
                      ? 'This execution has no releases.'
                      : `No release matches “${releaseFilterLabel(filter ?? 'all')}”. Choose another release status to see the other ${value.entries.length === 1 ? 'release' : `${value.entries.length} releases`}.`}
                  </Typography>
                </TableCell>
              </TableRow>
            )}
            {shown.map((e) => (
              <TableRow key={e.id}>
                <TableCell>
                  <Stack direction="row" spacing={1.5} alignItems="flex-start">
                    <MediaThumbnail url={e.metadata?.posterUrl} name={e.title} />
                    <Box sx={{ minWidth: 0, overflowWrap: 'anywhere' }}>
                      {e.title}
                      {e.fallback && (
                        <Typography variant="caption" display="block" color="text.secondary">
                          {fallbackNote(value, e)}
                        </Typography>
                      )}
                      {e.manual && (
                        <Typography variant="caption" display="block">
                          {kindLabel[e.manual.selectedKind]} | {e.manual.destinationCategory}
                          {e.manual.year !== null ? ` | ${e.manual.year}` : ''}
                          {e.manual.season !== null ? ` | Season ${e.manual.season}` : ''}
                          {e.manual.episode !== null ? ` | Episode ${e.manual.episode}` : ''}
                          {e.manual.sequenceNumber
                            ? ` | ${identifierText(e.manual.sequenceNumber)}`
                            : ''}
                          {e.manual.userSelected ? ' | User selected' : ''}
                        </Typography>
                      )}
                      {e.infoHash && (
                        <Typography
                          variant="caption"
                          display="block"
                          sx={{ overflowWrap: 'anywhere' }}
                        >
                          {e.infoHash}
                        </Typography>
                      )}
                    </Box>
                  </Stack>
                </TableCell>
                <TableCell>
                  <Chip
                    size="small"
                    label={label(e.status)}
                    color={
                      e.status === 'submitted' || e.status === 'already-present'
                        ? 'success'
                        : e.status === 'failed'
                          ? 'error'
                          : e.status === 'blocked' || e.status === 'reconciliation-required'
                            ? 'warning'
                            : 'default'
                    }
                  />
                </TableCell>
                <TableCell>
                  {reasonLabel(e.reason)}
                  {e.provenance && (
                    <details>
                      <summary>Decision details</summary>
                      {e.provenance.map((trace, i) => (
                        <Typography variant="caption" display="block" key={i}>
                          {label(trace)}
                        </Typography>
                      ))}
                    </details>
                  )}
                </TableCell>
                <TableCell>{e.attempts}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>
      {value.notifications && value.notifications.length > 0 && (
        <Stack spacing={1}>
          <Typography variant="subtitle2">Notification outcomes</Typography>
          <Typography variant="caption" color="text.secondary">
            A notification is a secondary effect of the execution. Its status is independent of the
            Transmission submission status above, and it never changes the outcome of the execution.
          </Typography>
          <TableContainer>
            <Table size="small" aria-label="Notification outcomes">
              <TableHead>
                <TableRow>
                  {['Notifier', 'Status', 'Entry', 'Detail'].map((h) => (
                    <TableCell key={h}>{h}</TableCell>
                  ))}
                </TableRow>
              </TableHead>
              <TableBody>
                {value.notifications.map((n) => (
                  <TableRow key={`${n.identity}.${n.entryId ?? ''}`}>
                    <TableCell>
                      {n.mechanism}
                      <Typography variant="caption" display="block">
                        {n.identity}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Chip
                        size="small"
                        label={notificationStatusLabel(n.status)}
                        color={notificationStatusColor(n.status)}
                      />
                    </TableCell>
                    <TableCell>{n.entryId ?? '—'}</TableCell>
                    <TableCell>{notificationDetail(n)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
        </Stack>
      )}
    </Stack>
  );
}
