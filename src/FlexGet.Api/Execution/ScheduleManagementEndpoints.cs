using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Api.Configuration;
using FlexGet.Scheduling;
using Microsoft.AspNetCore.Identity;

namespace FlexGet.Api.Execution;

public static class ScheduleManagementEndpoints
{
    internal sealed record TriggerInput(string Kind, long? IntervalSeconds = null, DateTimeOffset? AnchorUtc = null, string? Expression = null, string? TimeZoneId = null);
    internal sealed record CreateInput(string Task, bool Enabled, TriggerInput Trigger);
    internal sealed record UpdateInput(long ExpectedRevision, bool Enabled, TriggerInput Trigger);
    internal sealed record RevisionInput(long ExpectedRevision);
    internal sealed record GrantInput(long ExpectedRevision, long ExpectedAuthorizationVersion, string RequestId, bool Authorize);
    internal sealed record RevokeInput(long ExpectedAuthorizationVersion);
    internal sealed record AcknowledgeInput(long ExpectedVersion, string RequestId, string Reason, bool Acknowledge);
    internal sealed record AuthorizationView(long Version, ScheduleGrant? ActiveGrant, bool Effective, string State);
    private sealed class ValidationProblem(IReadOnlyList<ScheduleDiagnostic> diagnostics) : Exception { public IReadOnlyList<ScheduleDiagnostic> Diagnostics { get; } = diagnostics; }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    internal static IResult Json(object value) => Results.Json(value, JsonOptions);
    private static string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new ExecutionProblem("schedule-owner-unavailable", 401);
    private static StoredSchedule Require(IScheduleRepository repository, HttpContext context, string id) =>
        repository.GetSchedule(Owner(context), id, includeDeleted: true, cancellation: context.RequestAborted) ?? throw new ExecutionProblem(ScheduleLedgerCodes.NotFound, 404);
    internal static object View(StoredSchedule stored) => new
    {
        stored.Definition.Id, stored.Definition.Task, stored.Definition.Enabled, stored.Definition.Revision,
        trigger = stored.Definition.Trigger switch
        {
            IntervalTrigger interval => new TriggerInput("interval", interval.IntervalSeconds, interval.AnchorUtc),
            CronTrigger cron => new TriggerInput("cron", Expression: cron.Expression, TimeZoneId: cron.TimeZoneId),
            _ => null
        },
        stored.ConfigurationFingerprint, stored.CreatedAt, stored.ModifiedAt, stored.DeletedAt
    };
    private static ScheduleTrigger Trigger(TriggerInput? input) => input switch
    {
        { Kind: "interval", IntervalSeconds: { } seconds, AnchorUtc: { } anchor, Expression: null, TimeZoneId: null } => new IntervalTrigger(seconds, anchor),
        { Kind: "cron", Expression: { } expression, TimeZoneId: { } zone, IntervalSeconds: null, AnchorUtc: null } => new CronTrigger(expression, zone),
        _ => throw new ExecutionProblem("schedule-trigger-invalid", 400)
    };
    private static void Validate(ScheduleDefinition definition)
    {
        var validation = new ScheduleEvaluator().Validate(definition);
        if (!validation.IsValid) throw new ValidationProblem(validation.Diagnostics);
    }
    private static string Fingerprint(HttpContext context, ImportedSources sources, string task, bool requireReady)
    {
        if (task is not { Length: > 0 and <= 256 }) throw new ExecutionProblem("schedule-task-invalid", 400);
        using var held = sources.Acquire();
        var (availability, configuration, fingerprint) = ConfiguredTaskReader.ReadCurrentTaskSnapshot(held.ConfigurationPath, task, context.RequestAborted);
        if (availability == TaskConfigurationAvailability.TaskMissing) throw new ExecutionProblem("schedule-task-missing", 400);
        if (availability != TaskConfigurationAvailability.Available || configuration is null || fingerprint is null)
            throw new ExecutionProblem("schedule-configuration-unavailable", 503);
        var settings = context.RequestServices.GetRequiredService<IConfiguration>();
        var readiness = new TaskReadinessEvaluator(null, settings, context.RequestServices.GetService<Trackers.PrivateTrackerStore>()).Evaluate(context.RequestAborted, held.ConfigurationPath);
        var taskReadiness = readiness.Tasks.SingleOrDefault(t => t.Name == task);
        if (taskReadiness is null) throw new ExecutionProblem("schedule-task-limit", 400);
        if (requireReady)
        {
            if (readiness.Server.State != "ready" || taskReadiness.Execution.State != "ready") throw new ExecutionProblem("schedule-task-not-ready", 409);
            TransmissionSettings.ReadApproved(settings, configuration);
        }
        if (TaskExecutionCoordinator.ReadScheduleFingerprint(held.ConfigurationPath) != fingerprint) throw new ExecutionProblem("schedule-configuration-changed", 409);
        return fingerprint;
    }
    internal static (string? AfterId, long AfterNumber, int Limit) Page(HttpContext context, string afterName = "afterId")
    {
        var query = context.Request.Query;
        if (query.Keys.Any(k => k != afterName && k != "limit") || query.Any(q => q.Value.Count != 1)) throw new ExecutionProblem("schedule-query-invalid", 400);
        int limit = 100; long after = 0;
        if (query.TryGetValue("limit", out var count) && (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100)) throw new ExecutionProblem("schedule-query-invalid", 400);
        string? value = query[afterName].FirstOrDefault();
        if (value?.Length > 256 || afterName is "afterRevision" or "afterSequence" && value is not null && !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out after)) throw new ExecutionProblem("schedule-query-invalid", 400);
        return (value, after, limit);
    }
    internal static AuthorizationView Authorization(HttpContext context, ImportedSources sources, StoredSchedule schedule, IScheduleGrantRepository grants)
    {
        var authority = grants.GetScheduleAuthority(Owner(context), schedule.Definition.Id, context.RequestAborted);
        bool effective = false;
        if (authority.ActiveGrant is { } grant && schedule.DeletedAt is null && schedule.Definition.Enabled)
        {
            try
            {
                var users = context.RequestServices.GetRequiredService<UserManager<IdentityUser>>();
                var user = users.FindByIdAsync(Owner(context)).GetAwaiter().GetResult();
                effective = user is not null && !users.IsLockedOutAsync(user).GetAwaiter().GetResult() &&
                    grant.Revision == schedule.Definition.Revision && grant.Task == schedule.Definition.Task &&
                    grant.ConfigurationFingerprint == Fingerprint(context, sources, schedule.Definition.Task, false);
            }
            catch (ExecutionProblem) { }
        }
        return new(authority.Version, authority.ActiveGrant, effective, authority.ActiveGrant is not null && !effective ? "Stale" : authority.LastState?.ToString() ?? "Absent");
    }
    private static void Expected(StoredSchedule schedule, long revision)
    {
        if (schedule.Definition.Revision != revision) throw new ScheduleLedgerException(ScheduleLedgerCodes.RevisionConflict);
        if (schedule.DeletedAt is not null) throw new ScheduleLedgerException(ScheduleLedgerCodes.Deleted);
    }

    public static void MapScheduleManagement(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/schedules").RequireAuthorization();
        group.AddEndpointFilter(async (filter, next) =>
        {
            var context = filter.HttpContext; context.Response.Headers.CacheControl = "no-store";
            try
            {
                var users = context.RequestServices.GetRequiredService<UserManager<IdentityUser>>();
                var user = await users.FindByIdAsync(Owner(context));
                if (user is null || await users.IsLockedOutAsync(user)) return Results.Unauthorized();
                return await next(filter);
            }
            catch (ValidationProblem invalid) { return Results.BadRequest(new { error = ScheduleLedgerCodes.DefinitionInvalid, diagnostics = invalid.Diagnostics }); }
            catch (ScheduleLedgerException error)
            {
                int status = error.Code is ScheduleLedgerCodes.NotFound or ScheduleLedgerCodes.GrantNotFound ? 404
                    : error.Code == ScheduleLedgerCodes.OccurrenceNotFound ? 404
                    : error.Code is ScheduleLedgerCodes.DefinitionInvalid or ScheduleLedgerCodes.FingerprintInvalid or ScheduleLedgerCodes.PageLimitInvalid or ScheduleLedgerCodes.GrantRequestInvalid or ScheduleLedgerCodes.RecoveryRequestInvalid ? 400 : 409;
                return Results.Json(new { error = error.Code }, statusCode: status);
            }
            catch (ExecutionProblem error) { return Results.Json(new { error = error.Message }, statusCode: error.Status); }
            catch (OperationCanceledException) { return Results.Json(new { error = "schedule-request-cancelled" }, statusCode: 408); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException or JsonException)
            { return Results.Json(new { error = "schedule-service-unavailable" }, statusCode: 503); }
        });
        group.MapGet("/recovery", (HttpContext context, IScheduleRecoveryRepository recovery) =>
        { var page = Page(context); return Json(recovery.ListActiveRecovery(Owner(context), page.AfterId, page.Limit, context.RequestAborted)); });
        group.MapGet("/recovery/{occurrenceId}", (string occurrenceId, HttpContext context, IScheduleRecoveryRepository recovery) =>
            Json(recovery.GetRecovery(Owner(context), occurrenceId, context.RequestAborted) ?? throw new ScheduleLedgerException(ScheduleLedgerCodes.OccurrenceNotFound)));
        group.MapGet("/recovery/{occurrenceId}/audit", (string occurrenceId, HttpContext context, IScheduleRecoveryRepository recovery) =>
        {
            _ = recovery.GetRecovery(Owner(context), occurrenceId, context.RequestAborted) ?? throw new ScheduleLedgerException(ScheduleLedgerCodes.OccurrenceNotFound);
            var page = Page(context, "afterSequence"); return Json(recovery.ListRecoveryAudit(Owner(context), occurrenceId, page.AfterNumber, page.Limit, context.RequestAborted));
        });
        group.MapGet("/recovery/{occurrenceId}/reservations", (string occurrenceId, HttpContext context, IScheduleRecoveryRepository recovery) =>
        {
            _ = recovery.GetRecovery(Owner(context), occurrenceId, context.RequestAborted) ?? throw new ScheduleLedgerException(ScheduleLedgerCodes.OccurrenceNotFound);
            var page = Page(context, "afterEntryId"); return Json(recovery.ListRecoveryReservations(Owner(context), occurrenceId, page.AfterId, page.Limit, context.RequestAborted));
        });
        group.MapPost("/recovery/{occurrenceId}/acknowledge", async (string occurrenceId, HttpContext context, IScheduleRecoveryRepository recovery) =>
        {
            var input = await ExecutionEndpoints.Read<AcknowledgeInput>(context);
            if (!input.Acknowledge) throw new ExecutionProblem(ScheduleLedgerCodes.RecoveryExplicitActionRequired, 400);
            var reason = input.Reason switch
            {
                "operator-review" => RecoveryAcknowledgementReason.OperatorReview,
                "investigating-externally" => RecoveryAcknowledgementReason.InvestigatingExternally,
                "no-replay-requested" => RecoveryAcknowledgementReason.NoReplayRequested,
                _ => throw new ExecutionProblem(ScheduleLedgerCodes.RecoveryRequestInvalid, 400)
            };
            return Json(recovery.AcknowledgeRecovery(Owner(context), occurrenceId, input.ExpectedVersion, input.RequestId, reason, context.RequestAborted));
        });
        group.MapGet("", (HttpContext context, IScheduleRepository repository) =>
        { var page = Page(context); return Json(repository.ListSchedules(Owner(context), page.AfterId, page.Limit, context.RequestAborted).Select(View)); });
        group.MapGet("/{id}", (string id, HttpContext context, IScheduleRepository repository) => Json(View(Require(repository, context, id))));
        group.MapPost("", async (HttpContext context, IScheduleRepository repository, ImportedSources sources) =>
        {
            var input = await ExecutionEndpoints.Read<CreateInput>(context);
            var definition = new ScheduleDefinition("sch-" + Guid.NewGuid().ToString("N"), input.Task, Owner(context), input.Enabled, 1, Trigger(input.Trigger));
            Validate(definition);
            return Json(View(repository.CreateSchedule(definition, Fingerprint(context, sources, input.Task, false), context.RequestAborted)));
        });
        group.MapPut("/{id}", async (string id, HttpContext context, IScheduleRepository repository, ImportedSources sources) =>
        {
            var current = Require(repository, context, id); var input = await ExecutionEndpoints.Read<UpdateInput>(context); Expected(current, input.ExpectedRevision);
            var definition = current.Definition with { Enabled = input.Enabled, Trigger = Trigger(input.Trigger) }; Validate(definition);
            return Json(View(repository.UpdateSchedule(definition, Fingerprint(context, sources, definition.Task, false), context.RequestAborted)));
        });
        group.MapDelete("/{id}", async (string id, HttpContext context, IScheduleRepository repository) =>
        {
            _ = Require(repository, context, id); var input = await ExecutionEndpoints.Read<RevisionInput>(context);
            return Json(View(repository.DeleteSchedule(Owner(context), id, input.ExpectedRevision, context.RequestAborted)));
        });
        group.MapGet("/{id}/revisions", (string id, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants) =>
        { _ = Require(repository, context, id); var page = Page(context, "afterRevision"); return Json(grants.ListScheduleRevisions(Owner(context), id, page.AfterNumber, page.Limit, context.RequestAborted).Select(View)); });
        group.MapGet("/{id}/occurrences", (string id, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants) =>
        { _ = Require(repository, context, id); var page = Page(context); return Json(grants.ListScheduleOccurrences(Owner(context), id, page.AfterId, page.Limit, context.RequestAborted)); });
        group.MapGet("/{id}/occurrences/{occurrenceId}", (string id, string occurrenceId, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants, IScheduleRecoveryRepository recovery) =>
        {
            _ = Require(repository, context, id); var occurrence = repository.GetOccurrence(Owner(context), occurrenceId, context.RequestAborted);
            return occurrence?.ScheduleId != id ? Results.NotFound(new { error = ScheduleLedgerCodes.OccurrenceNotFound })
                : Json(new { occurrence, authorizationGrantId = grants.GetOccurrenceGrantId(Owner(context), id, occurrenceId, context.RequestAborted), recovery = recovery.GetRecovery(Owner(context), occurrenceId, context.RequestAborted), transitions = repository.GetOccurrenceTransitions(Owner(context), occurrenceId, context.RequestAborted) });
        });
        group.MapGet("/{id}/authorization", (string id, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants, ImportedSources sources) =>
        {
            return Json(Authorization(context, sources, Require(repository, context, id), grants));
        });
        group.MapGet("/{id}/grants", (string id, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants) =>
        { _ = Require(repository, context, id); var page = Page(context); return Json(grants.ListScheduleGrants(Owner(context), id, page.AfterId, page.Limit, context.RequestAborted)); });
        group.MapPost("/{id}/grants", async (string id, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants, ImportedSources sources) =>
        {
            var schedule = Require(repository, context, id); var input = await ExecutionEndpoints.Read<GrantInput>(context);
            if (!input.Authorize) throw new ExecutionProblem("schedule-standing-confirmation-required", 400);
            Expected(schedule, input.ExpectedRevision);
            var fingerprint = Fingerprint(context, sources, schedule.Definition.Task, true);
            return Json(grants.CreateScheduleGrant(Owner(context), id, input.ExpectedRevision, fingerprint, input.ExpectedAuthorizationVersion, input.RequestId, context.RequestAborted));
        });
        group.MapPost("/{id}/grants/{grantId}/revoke", async (string id, string grantId, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants) =>
        {
            _ = Require(repository, context, id); var input = await ExecutionEndpoints.Read<RevokeInput>(context);
            return Json(grants.RevokeScheduleGrant(Owner(context), id, grantId, input.ExpectedAuthorizationVersion, context.RequestAborted));
        });
        group.MapGet("/{id}/grant-transitions", (string id, HttpContext context, IScheduleRepository repository, IScheduleGrantRepository grants) =>
        { _ = Require(repository, context, id); var page = Page(context, "afterSequence"); return Json(grants.ListGrantTransitions(Owner(context), id, page.AfterNumber, page.Limit, context.RequestAborted)); });
    }
}
