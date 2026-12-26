using System.Security.Claims;
using FlexGet.Api.Configuration;
using FlexGet.Api.Management;
using FlexGet.Scheduling;

namespace FlexGet.Api.Execution;

public sealed record ExecutionRecoveryProjection(string OccurrenceId, string State, bool Active, bool Acknowledged, long Version, DateTimeOffset? AcknowledgedAt);
internal static class ScheduleReadProjections
{
    internal static ExecutionRecoveryProjection? Recovery(IScheduleRecoveryRepository recovery, string owner, string executionId, CancellationToken cancellation)
    {
        var item = recovery.GetExecutionRecovery(owner, executionId, cancellation);
        return item is null ? null : new(item.Occurrence.Id, item.Occurrence.State.ToString(), item.Active, item.Acknowledgement is not null, item.Version, item.Acknowledgement?.At);
    }

    internal static IResult LegacySchedules(HttpContext context, string configurationStatus, ManagedTask[] configured,
        IScheduleRepository schedules, IScheduleGrantRepository grants, ImportedSources sources,
        IExecutionHistoryStore history, IScheduleEvaluator evaluator, TimeProvider clock, IConfiguration configuration)
    {
        try
        {
            var owner = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new ExecutionProblem("schedule-owner-unavailable", 401);
            var page = ScheduleManagementEndpoints.Page(context);
            var current = schedules.ListSchedules(owner, page.AfterId, page.Limit, context.RequestAborted);
            var byTask = current.ToDictionary(s => s.Definition.Task, StringComparer.Ordinal);
            var tasks = configured.Take(50).Select(t => t.Name).Concat(current.Select(s => s.Definition.Task)).Distinct(StringComparer.Ordinal);
            var items = tasks.Select(task =>
            {
                byTask.TryGetValue(task, out var schedule);
                var authority = schedule is null ? null : ScheduleManagementEndpoints.Authorization(context, sources, schedule, grants);
                DateTimeOffset? next = null;
                if (schedule?.Definition.Enabled == true)
                {
                    var calculation = evaluator.GetNextOccurrence(schedule.Definition, clock.GetUtcNow(), context.RequestAborted);
                    if (calculation.IsSuccess && calculation.Occurrences.Count != 0) next = calculation.Occurrences[0];
                }
                var past = schedule is null ? null : history.Query(owner, new ExecutionHistoryFilter(Task: task), 1, 1);
                return new
                {
                    task,
                    expression = schedule?.Definition.Trigger switch { CronTrigger cron => cron.Expression, IntervalTrigger interval => $"every {interval.IntervalSeconds} seconds", _ => (string?)null },
                    enabled = schedule?.Definition.Enabled ?? false,
                    lastExecution = past?.Items.FirstOrDefault()?.StartedAt,
                    nextExecution = authority?.Effective == true && TransmissionSettings.Enabled(configuration) ? next : null,
                    simulationAvailable = configured.Any(t => t.Name == task),
                    schedule = schedule is null ? null : ScheduleManagementEndpoints.View(schedule),
                    grantStatus = authority?.State ?? "Absent", authorizationEffective = authority?.Effective ?? false,
                    authorizationVersion = authority?.Version ?? 0, nextOccurrence = next,
                    lastExecutionHistoryTruncated = past?.Truncated ?? false
                };
            }).ToArray();
            return ScheduleManagementEndpoints.Json(new
            {
                available = true, schedulerEnabled = true, requiresStandingAuthorization = true, configurationStatus, items,
                nextAfterId = current.Count == page.Limit ? current[^1].Definition.Id : null,
                projection = "native-owned-schedules", managementApi = "/api/schedules",
                diagnostic = "Current owned schedule definitions. Enabled schedules still require effective standing consent and execution readiness."
            });
        }
        catch (ExecutionProblem error) { return Results.Json(new { error = error.Message }, statusCode: error.Status); }
        catch (OperationCanceledException) { return Results.Json(new { error = "schedule-request-cancelled" }, statusCode: 408); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        { return Results.Json(new { error = "schedule-service-unavailable" }, statusCode: 503); }
    }
}
