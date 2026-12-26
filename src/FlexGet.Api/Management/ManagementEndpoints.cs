using FlexGet.Api.Auth;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Security.Claims;

namespace FlexGet.Api.Management
{
    // These contracts describe native execution data, never legacy download history.
    public sealed record ExecutionSummary(string Id, string Task, string Mode, DateTimeOffset StartedAt,
        DateTimeOffset? FinishedAt, string Result, int Accepted, int Rejected, int Undecided, int Failed,
        string Origin = "task", string? Title = null, int Entries = 0, string? DestinationCategory = null, ExecutionRecoveryProjection? ScheduledRecovery = null);
    public sealed record ExecutionEntry(string Id, string Decision, string[] Reasons, string[] Trace);
    public sealed record ExecutionDetail(ExecutionSummary Execution, ExecutionEntry[] Entries);
    public sealed record ManagedTask(string Name, string[] Plugins, string Status = "execution-disabled",
        DateTimeOffset? LastExecution = null, string? LastResult = null, DateTimeOffset? NextExecution = null,
        int? Accepted = null, int? Rejected = null, int? Failed = null);

    public static class ManagementEndpoints
    {
        private static (string Status, ManagedTask[] Tasks) Tasks(ConfiguredTaskReader reader)
        {
            try { return ("available", reader.Read().Select(t => new ManagedTask(t.Name, t.Plugins)).ToArray()); }
            catch (FileNotFoundException) { return ("missing", []); }
            catch (InvalidDataException) { return ("invalid", []); }
            catch (InvalidOperationException) { return ("not-configured", []); }
            catch (IOException) { return ("unavailable", []); }
            catch (UnauthorizedAccessException) { return ("unavailable", []); }
        }
        public static void MapManagement(this RouteGroupBuilder api)
        {
            var group = api.MapGroup("/management");
            group.AddEndpointFilter(async (context, next) =>
            { context.HttpContext.Response.Headers.CacheControl = "no-store"; return await next(context); });
            group.MapGet("/sources", (ImportedSources sources) => Results.Ok(new
            {
                uploadEnabled = sources.Enabled,
                activeSource = sources.ActiveSource,
                maxConfigurationBytes = TaskYamlMetadata.MaximumBytes,
                maxDatabaseBytes = ImportedSources.MaxDatabaseBytes
            }));
            group.MapPost("/sources", async (HttpContext context, ImportedSources sources) =>
            {
                if (!sources.Enabled) return Results.NotFound();
                using var receiving = sources.TryReceive();
                if (receiving is null) return Results.Conflict(new { error = "Another source upload is in progress." });
                try
                {
                    if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "Use a multipart upload containing both offline copies." });
                    var form = await context.Request.ReadFormAsync(context.RequestAborted);
                    if (form.Count != 1 || form["sanitized"] != "true" || form.Files.Count != 2 ||
                        form.Files.Count(f => f.Name == "configuration") != 1 || form.Files.Count(f => f.Name == "database") != 1)
                        return Results.BadRequest(new { error = "Both copied files and sanitized-configuration confirmation are required." });
                    var yaml = form.Files.GetFile("configuration")!; var database = form.Files.GetFile("database")!;
                    if (yaml.Length > TaskYamlMetadata.MaximumBytes || database.Length > ImportedSources.MaxDatabaseBytes)
                        return Results.Problem("Upload exceeds file size limits.", statusCode: 413);
                    var count = await sources.Import(yaml, database, context.RequestAborted);
                    return count is null ? Results.Conflict(new { error = "Another source upload is in progress." }) : Results.Ok(new { activeSource = "uploaded", taskCount = count });
                }
                catch (BadHttpRequestException e) { return e.StatusCode == 413 ? Results.Problem("Upload exceeds size limits.", statusCode: 413) : Results.BadRequest(new { error = "Invalid multipart upload." }); }
                catch (InvalidDataException) { return Results.UnprocessableEntity(new { error = "Invalid configuration or SQLite snapshot. Use sanitized YAML and a standalone, checkpointed SQLite copy with the supported series schema." }); }
                catch (LegacySeriesSchemaException) { return Results.UnprocessableEntity(new { error = "Unsupported SQLite series schema." }); }
                catch (SqliteException) { return Results.UnprocessableEntity(new { error = "Invalid standalone SQLite snapshot." }); }
                catch (InvalidOperationException) { return Results.UnprocessableEntity(new { error = "Uploaded sources could not be validated." }); }
                catch (InvalidCastException) { return Results.UnprocessableEntity(new { error = "Uploaded sources could not be validated." }); }
                catch (IOException) { return Results.Problem("Private upload storage is unavailable.", statusCode: 503); }
                catch (UnauthorizedAccessException) { return Results.Problem("Private upload storage is unavailable.", statusCode: 503); }
            }).WithName("UploadCopiedSources");
            group.MapGet("/status", (ConfiguredTaskReader reader, SeriesReader series, AuthDbContext auth, IConfiguration settings,
                HttpContext context, IExecutionHistoryStore history, NativeStateStore state) =>
            {
                var configuration = Tasks(reader);
                var owner = Owner(context);
                var authority = (history as ExecutionHistoryStore)?.InstallationAuthority();
                var recorded = authority?.Authority ?? ExecutionHistoryStore.LegacyAuthority;
                var native = "not-active";
                var legacy = recorded == ExecutionHistoryStore.LegacyAuthority ? "available-read-only" : "not-required";
                try
                {
                    if (recorded == ExecutionHistoryStore.LegacyAuthority) series.ProbeLegacyStorage();
                    else if (recorded == ExecutionHistoryStore.NativeAuthority)
                    {
                        if (authority!.Owner != owner) native = "owner-restricted";
                        else { native = "unavailable"; _ = state.SharedHistory(owner); native = "available"; }
                    }
                    else native = "suspended";
                }
                catch (FileNotFoundException) { legacy = "missing"; }
                catch (LegacySeriesSchemaException) { legacy = "incompatible"; }
                catch (SqliteException) { legacy = "unavailable"; }
                catch (InvalidOperationException) { legacy = "not-configured"; }
                catch (IOException) { legacy = "unavailable"; }
                catch (UnauthorizedAccessException) { legacy = "unavailable"; }
                if (recorded != ExecutionHistoryStore.LegacyAuthority) legacy = "not-required";
                bool authAvailable = auth.CanReadUserStore();
                return Results.Ok(new
                {
                    runtimeMode = TransmissionSettings.Enabled(settings) ? "controlled-execution" : "read-only",
                    executionEnabled = TransmissionSettings.Enabled(settings),
                    schedulerEnabled = true,
                    requiresStandingAuthorization = true,
                    scheduleManagementApi = "/api/schedules",
                    scheduleRecoveryApi = "/api/schedules/recovery",
                    serverSimulationAvailable = true,
                    offlineSimulationToolingOnly = false,
                    historyAvailable = native == "available" || legacy == "available-read-only",
                    installationAuthority = recorded,
                    nativeHistoryStatus = native,
                    configurationStatus = configuration.Status,
                    configurationDirectory = "Private path withheld",
                    applicationDatabaseStatus = authAvailable ? "available" : "unavailable",
                    legacyDatabaseStatus = legacy,
                    tasks = configuration.Tasks,
                    unsupportedCapabilities = new[] { "General task runtime", "Download completion tracking", "Python-compatible learning", "General notification plugins", "Recursive filesystem integration" }
                });
            });
            group.MapGet("/readiness", (TaskReadinessEvaluator evaluator, HttpContext context) =>
                Results.Ok(evaluator.Evaluate(context.RequestAborted, assess: true, owner: Owner(context))));
            group.MapGet("/schedule", (ConfiguredTaskReader reader, HttpContext context, FlexGet.Scheduling.IScheduleRepository schedules,
                FlexGet.Scheduling.IScheduleGrantRepository grants, ImportedSources sources, IExecutionHistoryStore history,
                FlexGet.Scheduling.IScheduleEvaluator evaluator, TimeProvider clock, IConfiguration settings) =>
            {
                var configuration = Tasks(reader);
                return ScheduleReadProjections.LegacySchedules(context, configuration.Status, configuration.Tasks, schedules, grants, sources, history, evaluator, clock, settings);
            });
            group.MapGet("/history", (HttpContext context, IExecutionHistoryStore history, IScheduleRecoveryRepository recovery, string? task, string? from, string? to, string? decision, string? status, string? origin, int? page, int? perPage) =>
            {
                if (!Page(page, perPage) || task?.Length > 256 || task?.Any(char.IsControl) == true ||
                    decision is not (null or "" or "accepted" or "rejected" or "undecided" or "failed") ||
                    status is not (null or "" or "completed" or "partial" or "failed" or "reconciliation-required" or "running") ||
                    origin is not (null or "" or "task" or "manual") ||
                    !Date(from, out var start) || !Date(to, out var end) || start > end)
                    return Results.BadRequest(new { error = "Invalid history filters or pagination." });
                var filter = new ExecutionHistoryFilter(
                    string.IsNullOrEmpty(task) ? null : task,
                    start,
                    end,
                    string.IsNullOrEmpty(decision) ? null : decision,
                    string.IsNullOrEmpty(status) ? null : status,
                    string.IsNullOrEmpty(origin) ? null : origin);
                var result = history.Query(Owner(context), filter, page ?? 1, Math.Min(perPage ?? 20, 100));
                return Results.Ok(new
                {
                    available = true,
                    dataset = "native-executions",
                    items = result.Items.Select(record => Summary(record) with { ScheduledRecovery = ScheduleReadProjections.Recovery(recovery, Owner(context), record.Id, context.RequestAborted) }).ToArray(),
                    total = result.Total,
                    page = result.Page,
                    perPage = result.PerPage,
                    truncated = result.Truncated,
                    diagnostic = "Native execution ledger. Legacy FlexGet downloads are a separate dataset."
                });
            });
            group.MapGet("/history/{id}", (HttpContext context, IExecutionHistoryStore history, IScheduleRecoveryRepository recovery, string id) =>
            {
                var record = Valid(id) ? history.Get(Owner(context), id) : null;
                if (record is null) return Results.NotFound(new { error = "No native execution record exists." });
                return Results.Ok(new
                {
                    execution = Summary(record) with { ScheduledRecovery = ScheduleReadProjections.Recovery(recovery, Owner(context), record.Id, context.RequestAborted) },
                    entries = record.Entries.Select(entry => new
                    {
                        id = entry.Id,
                        decision = entry.Decision,
                        reasons = new[] { entry.Reason },
                        trace = entry.Provenance ?? []
                    }).ToArray()
                });
            });
            group.MapGet("/logs", (HttpContext context, ManagementLogs logs, string? severity, string? component, string? search, int? page, int? perPage) =>
            {
                if (!Page(page, perPage) || severity is not (null or "" or "Verbose" or "Debug" or "Information" or "Warning" or "Error" or "Fatal") ||
                    !(string.IsNullOrEmpty(component) || ManagementLogs.Components.Contains(component)) || search?.Length > 128 || search?.Any(char.IsControl) == true)
                    return Results.BadRequest(new { error = "Invalid log filters or pagination." });
                var snapshot = logs.Snapshot();
                var caller = Owner(context);
                // An event of another owner's flow is not shown; events of the installation are.
                var visible = snapshot.Items.Where(e => e.Owner is null || e.Owner == caller).ToArray();
                bool Matches(string? value) => value?.Contains(search!, StringComparison.OrdinalIgnoreCase) == true;
                var filtered = visible.Where(e => (string.IsNullOrEmpty(severity) || e.Severity == severity) &&
                    // Routine HTTP entries only when the HTTP component is asked for (M5).
                    (string.IsNullOrEmpty(component) ? !e.Routine : e.Component == component) &&
                    (string.IsNullOrEmpty(search) || Matches(e.Message) || Matches(e.EventCode) || Matches(e.Task) || Matches(e.ExecutionId))).ToArray();
                int size = Math.Min(perPage ?? 20, 100), current = page ?? 1;
                long offset = (long)(current - 1) * size;
                return Results.Ok(new
                {
                    items = offset >= filtered.Length ? [] : filtered.Skip((int)offset).Take(size).ToArray(),
                    total = filtered.Length,
                    page = current,
                    perPage = size,
                    capacity = ManagementLogs.Capacity,
                    retained = visible.Length,
                    dropped = snapshot.Dropped,
                    // Version 2: catalogue events with component, event code, task and execution.
                    contract = 2,
                    dataset = "safe-operational-events",
                    components = ManagementLogs.Components,
                    persistent = false
                });
            });
        }
        private static string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
        private static bool Valid(string id) => id is { Length: 37 } && id.StartsWith("exec-", StringComparison.Ordinal) && id.AsSpan(5).IndexOfAnyExcept("0123456789abcdef") < 0;
        /// <summary>Projects one native ledger record. Counts are disjoint entry groups.</summary>
        private static ExecutionSummary Summary(ExecutionRecord record)
        {
            int accepted = record.Entries.Count(entry => entry.Decision == "accepted" && entry.Status != "blocked");
            int rejected = record.Entries.Count(entry => entry.Decision == "rejected" || entry.Status == "filtered-out");
            int undecided = record.Entries.Count(entry => entry.Status == "blocked" || entry.Decision is "undecided" or "skipped" or "provisional");
            int failed = record.Entries.Count(entry => entry.Status == "failed");
            var manual = record.Entries.Select(entry => entry.Manual).FirstOrDefault(metadata => metadata is not null);
            return new(record.Id, record.Task, record.Mode, record.StartedAt, record.FinishedAt, record.Status,
                accepted, rejected, undecided, failed,
                record.Origin, record.Entries.FirstOrDefault()?.Title, record.Entries.Length, manual?.DestinationCategory);
        }
        private static bool Page(int? page, int? size) => (page ?? 1) >= 1 && (size ?? 20) >= 1;
        private static bool Date(string? value, out DateOnly? date)
        {
            date = null; if (string.IsNullOrEmpty(value)) return true;
            if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
            date = parsed; return true;
        }
    }
}
