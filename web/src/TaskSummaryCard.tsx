import { Box, Button, Card, CardContent, Chip, Stack, Typography } from '@mui/material';
import type { ReadinessAssessment, SchedulePage, TaskReadiness } from './managementApi';

export const readinessColor = (state?: string) =>
  state === 'ready'
    ? 'success'
    : state === 'blocked'
      ? 'error'
      : state === 'unavailable'
        ? 'warning'
        : 'default';

const sentence = (code: string) => code.replaceAll('-', ' ');

/** A state of "ready" only says nothing static is in the way. */
export function ReadinessAssessmentSummary({ value }: { value: ReadinessAssessment }) {
  return (
    <Box>
      <Chip
        size="small"
        label={
          value.overall === 'blocked'
            ? 'Blocked'
            : value.overall === 'limited'
              ? 'Limited'
              : 'Runtime validation required'
        }
        color={
          value.overall === 'blocked'
            ? 'error'
            : value.overall === 'limited'
              ? 'warning'
              : 'default'
        }
      />
      <Typography variant="caption" display="block" color="text.secondary">
        Configuration {value.configuration}; dependencies {value.dependencies}, not contacted;
        execution {value.execution}; history {sentence(value.history)}.
        {value.series
          ? ` ${value.series.configured} series: ${value.series.usable} usable, ${value.series.new} new, ${value.series.withheld} withheld.`
          : ''}
      </Typography>
      {value.limitations.length > 0 && (
        <Typography variant="caption" display="block" color="text.secondary">
          Known limitations: {value.limitations.map(sentence).join('; ')}.
        </Typography>
      )}
    </Box>
  );
}

export function TaskSummaryCard({
  name,
  readiness,
  plugins,
  schedule,
  onDetails,
  onSimulate,
  onExecute,
}: {
  name: string;
  readiness?: TaskReadiness;
  plugins?: string[];
  schedule?: SchedulePage['items'][number];
  onDetails: () => void;
  onSimulate: () => void;
  onExecute: () => void;
}) {
  const diagnostic = readiness?.execution.diagnostics[0] ?? readiness?.simulation.diagnostics[0];
  return (
    <Card component="article" aria-label={`Task ${name}`} sx={{ height: '100%' }}>
      <CardContent>
        <Stack spacing={2}>
          <Typography variant="h6" sx={{ overflowWrap: 'anywhere' }}>
            {name}
          </Typography>
          <Stack direction="row" gap={1} flexWrap="wrap">
            <Chip
              size="small"
              variant="outlined"
              label={`Simulation: ${readiness?.simulation.state ?? 'unknown'}`}
              color={readinessColor(readiness?.simulation.state)}
            />
            <Chip
              size="small"
              variant="outlined"
              label={`Execution: ${
                readiness?.assessment && readiness.execution.state === 'ready'
                  ? 'configured'
                  : (readiness?.execution.state ?? 'unknown')
              }`}
              color={readiness?.assessment ? 'default' : readinessColor(readiness?.execution.state)}
            />
          </Stack>
          {readiness?.assessment && <ReadinessAssessmentSummary value={readiness.assessment} />}
          <Typography variant="body2" color="text.secondary">
            {plugins
              ? plugins.length
                ? plugins.join(' · ')
                : 'No declared plugins'
              : 'Plugins unavailable; inspect task details.'}
          </Typography>
          <Box sx={{ p: 1.5, bgcolor: 'action.hover', borderRadius: 1 }}>
            <Typography variant="body2">
              Schedule: {schedule ? (schedule.enabled ? 'Enabled' : 'Disabled') : 'Not available'}
            </Typography>
            {schedule?.grantStatus && (
              <Typography variant="caption" display="block">
                Standing authorization: {schedule.grantStatus}
                {schedule.authorizationEffective === false ? ' · not effective' : ''}
              </Typography>
            )}
            <Typography variant="caption" display="block">
              Last execution:{' '}
              {schedule?.lastExecution
                ? new Date(schedule.lastExecution).toLocaleString()
                : 'Not recorded'}
            </Typography>
            <Typography variant="caption" display="block">
              Next calculated time:{' '}
              {schedule?.nextExecution
                ? new Date(schedule.nextExecution).toLocaleString()
                : 'Not available'}
            </Typography>
          </Box>
          {diagnostic && (
            <Typography
              variant="body2"
              color={diagnostic.severity === 'error' ? 'error.main' : 'text.secondary'}
            >
              {diagnostic.explanation}
            </Typography>
          )}
          <Typography variant="caption" color="text.secondary">
            Readiness does not authorize execution. Preview and confirmation are required;
            calculated times do not guarantee eligibility.
          </Typography>
          <Stack direction="row" useFlexGap flexWrap="wrap" gap={0.5}>
            <Button onClick={onDetails} aria-label={`View ${name} details`}>
              Details & readiness
            </Button>
            <Button onClick={onSimulate} aria-label={`Simulate ${name}`}>
              Simulate RSS
            </Button>
            <Button onClick={onExecute}>Preview execution</Button>
            <Button href={`/history?task=${encodeURIComponent(name)}`}>Execution history</Button>
            <Button href="/schedule">Schedule</Button>
            <Button href="/configuration">Configuration</Button>
          </Stack>
        </Stack>
      </CardContent>
    </Card>
  );
}
