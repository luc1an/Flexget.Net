using Serilog.Context;

namespace FlexGet.Api.Observability;

/// <summary>
/// One operational event of the catalogue (docs/operational-logging.md). Its code and the
/// meaning of its properties are stable within a version; a change of meaning is a new version.
/// </summary>
/// <param name="Required">Properties every occurrence carries besides the common ones.</param>
internal sealed record OperationalEvent(int Id, string Code, int Version, string Component, LogLevel Level, string Template,
    string[] Required);

/// <summary>
/// The catalogue of operational events. The text and structured outputs render the same event;
/// neither is the history of what was submitted or decided, which stays in the ledger.
/// </summary>
internal static class OperationalEvents
{
    /// <summary>The version of the catalogue as a whole, written with every event.</summary>
    internal const int CatalogueVersion = 1;

    private static readonly List<OperationalEvent> all = [];
    private static OperationalEvent E(string code, string component, LogLevel level, string template, params string[] required)
    {
        var e = new OperationalEvent(1000 + all.Count, code, 1, component, level, template, required);
        all.Add(e);
        return e;
    }

    internal static readonly OperationalEvent ApplicationStarted = E("Application.Started", "manager", LogLevel.Information,
        "FlexGet.NET {ApplicationVersion} started as instance {InstanceId}", "ApplicationVersion", "InstanceId");
    internal static readonly OperationalEvent ApplicationStopping = E("Application.Stopping", "manager", LogLevel.Information,
        "FlexGet.NET stopping", "InstanceId");

    internal static readonly OperationalEvent PairingVerified = E("Database.PairingVerified", "pairing", LogLevel.Information,
        "Execution ledger and state store verified as one pair", "Outcome");
    internal static readonly OperationalEvent PairingRefused = E("Database.PairingRefused", "pairing", LogLevel.Warning,
        "Execution ledger and state store are not a verified pair: {Outcome}; nothing is submitted", "Outcome");

    internal static readonly OperationalEvent SchedulerOccurrenceCompleted = E("Scheduler.OccurrenceCompleted", "scheduler", LogLevel.Information,
        "Scheduled occurrence {ScheduleOccurrenceId} finished: {Outcome} {ReasonCode}", "ScheduleOccurrenceId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent SchedulerOccurrenceRecoveryRequired = E("Scheduler.OccurrenceRecoveryRequired", "scheduler",
        LogLevel.Warning, "Scheduled occurrence {ScheduleOccurrenceId} needs reconciliation: {ReasonCode}", "ScheduleOccurrenceId", "ReasonCode");
    internal static readonly OperationalEvent SchedulerAdmission = E("Scheduler.OccurrenceDeferred", "scheduler", LogLevel.Warning,
        "Scheduled occurrence {ScheduleOccurrenceId} was not admitted within {DurationMs} ms", "ScheduleOccurrenceId", "DurationMs");

    internal static readonly OperationalEvent TaskStarted = E("Task.Started", "task", LogLevel.Information,
        "Starting {Origin} execution {ExecutionId}", "ExecutionId", "Origin");
    internal static readonly OperationalEvent TaskCompleted = E("Task.Completed", "task", LogLevel.Information,
        "Execution {ExecutionId} completed in {DurationMs} ms: {Submitted} submitted of {Entries} entries", "ExecutionId", "Outcome", "DurationMs");
    internal static readonly OperationalEvent TaskPartial = E("Task.Partial", "task", LogLevel.Warning,
        "Execution {ExecutionId} partial in {DurationMs} ms: {Failed} failed, {Blocked} withheld", "ExecutionId", "Outcome", "DurationMs");
    internal static readonly OperationalEvent TaskUncertain = E("Task.Uncertain", "task", LogLevel.Warning,
        "Execution {ExecutionId} needs reconciliation: {Uncertain} submissions uncertain", "ExecutionId", "Outcome");
    internal static readonly OperationalEvent TaskWithheld = E("Task.Withheld", "task", LogLevel.Warning,
        "Execution of {Task} was not started: {ReasonCode}", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent TaskFailed = E("Task.Failed", "task", LogLevel.Error,
        "Execution {ExecutionId} failed: {ReasonCode}", "Outcome", "ReasonCode");

    internal static readonly OperationalEvent FeedCaptured = E("Feed.Captured", "rss", LogLevel.Information,
        "Captured {Entries} entries in {DurationMs} ms", "Entries", "DurationMs", "Origin");
    internal static readonly OperationalEvent FeedFetchFailed = E("Feed.FetchFailed", "rss", LogLevel.Warning,
        "Feed could not be captured: {ReasonCode}", "ReasonCode", "Origin");

    internal static readonly OperationalEvent CandidateSummary = E("Candidate.Summary", "filter", LogLevel.Information,
        "Accepted {Accepted}, rejected {Rejected}, undecided {Undecided}, withheld {Withheld}", "Accepted", "Rejected", "Undecided", "Withheld");
    internal static readonly OperationalEvent CandidateDecision = E("Candidate.Decided", "filter", LogLevel.Debug,
        "{EntryId} {Title}: {Outcome} {ReasonCode}", "EntryId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent ParserTimeout = E("Candidate.ParserTimeout", "parser", LogLevel.Warning,
        "{Count} candidates could not be parsed within the time limit", "Count");

    internal static readonly OperationalEvent FilesystemObserved = E("Filesystem.InventoryCompleted", "filesystem", LogLevel.Information,
        "Filesystem evidence: {Provenance}", "Provenance");
    internal static readonly OperationalEvent FilesystemUnavailable = E("Filesystem.InventoryUnavailable", "filesystem", LogLevel.Warning,
        "Filesystem evidence unavailable: {Provenance}", "Provenance");

    internal static readonly OperationalEvent ContentRejected = E("Content.ValidationRejected", "content", LogLevel.Information,
        "{EntryId} rejected by its content", "EntryId");
    internal static readonly OperationalEvent FallbackStarted = E("Content.FallbackStarted", "content", LogLevel.Information,
        "Content fallback round {Round}", "Round");

    internal static readonly OperationalEvent SubmissionConfirmed = E("Submission.Confirmed", "transmission", LogLevel.Information,
        "{EntryId} {Title} submitted in {DurationMs} ms", "EntryId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent SubmissionAlreadyPresent = E("Submission.AlreadyPresent", "transmission", LogLevel.Information,
        "{EntryId} {Title} already present in Transmission", "EntryId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent SubmissionNotSubmitted = E("Submission.DefinitelyNotSubmitted", "transmission", LogLevel.Warning,
        "{EntryId} not submitted: {ReasonCode}", "EntryId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent SubmissionUncertain = E("Submission.Uncertain", "transmission", LogLevel.Warning,
        "{EntryId} may have been submitted: {ReasonCode}; it stays reserved until reconciled", "EntryId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent SubmissionDuplicatePrevented = E("Submission.DuplicatePrevented", "intent", LogLevel.Information,
        "{EntryId} not submitted again: {ReasonCode}", "EntryId", "Outcome", "ReasonCode");
    internal static readonly OperationalEvent SubmissionWithheld = E("Submission.Withheld", "intent", LogLevel.Warning,
        "{EntryId} withheld: {ReasonCode}", "EntryId", "Outcome", "ReasonCode");

    internal static readonly OperationalEvent NotificationCompleted = E("Notification.DispatchCompleted", "notify", LogLevel.Information,
        "Notification {Outcome} ({Mechanism})", "Outcome", "Mechanism");
    internal static readonly OperationalEvent NotificationFailed = E("Notification.DispatchFailed", "notify", LogLevel.Warning,
        "Notification {Outcome} ({Mechanism})", "Outcome", "Mechanism");

    internal static readonly OperationalEvent ImportCompleted = E("Import.Completed", "import", LogLevel.Information,
        "Series import finished: {Outcome}", "Outcome");
    internal static readonly OperationalEvent ProjectionFailed = E("Projection.Failed", "projection", LogLevel.Warning,
        "Native release projection stopped: {ReasonCode}", "ReasonCode");
    internal static readonly OperationalEvent RecoveryRecorded = E("Recovery.DispositionRecorded", "recovery", LogLevel.Information,
        "Recovery decision recorded: {ReasonCode} {Outcome}", "ReasonCode", "Outcome");

    // Historical event identifiers remain readable; S2B removes all runtime producers.
    internal static readonly OperationalEvent ShadowCompleted = E("Shadow.ComparisonCompleted", "shadow", LogLevel.Information,
        "Comparison completed: {Matched} matched, {Mismatched} mismatched, {Refused} refused", "Matched", "Mismatched", "Refused");
    internal static readonly OperationalEvent ShadowMismatch = E("Shadow.ComparisonMismatch", "shadow", LogLevel.Warning,
        "Comparison found {Mismatched} mismatches", "Mismatched");
    internal static readonly OperationalEvent ShadowDropped = E("Shadow.ComparisonDropped", "shadow", LogLevel.Warning,
        "Comparison not queued: {ReasonCode}", "ReasonCode");


    // Historical qualification identifiers are retained for existing logs; S2C removes their producers.
    internal static readonly OperationalEvent ValidationSession = E("Validation.SessionChanged", "validation", LogLevel.Information,
        "Validation session {SessionId}: {Outcome}", "SessionId", "Outcome");
    internal static readonly OperationalEvent ValidationAssessed = E("Validation.AssessmentCompleted", "validation", LogLevel.Information,
        "Validation session {SessionId} assessed: {Outcome}", "SessionId", "Outcome");
    internal static readonly OperationalEvent ValidationExported = E("Validation.ReportExported", "validation", LogLevel.Information,
        "Validation report of session {SessionId} exported", "SessionId");

    // OV1.1 additions. Earlier events keep their identifiers: new ones are appended.
    internal static readonly OperationalEvent EvidenceRecordingFailed = E("Evidence.RecordingFailed", "validation", LogLevel.Warning,
        "Operational evidence of {Component} could not be recorded: {ErrorType}", "Component", "ErrorType");
    internal static readonly OperationalEvent ConfigurationObserved = E("Configuration.Observed", "validation", LogLevel.Information,
        "Configuration {Digest} observed at {Cause}", "Cause", "Digest");
    internal static readonly OperationalEvent FilesystemDependency = E("Filesystem.DependencyChecked", "filesystem", LogLevel.Information,
        "Filesystem dependency of {Task}: {Status} ({ReasonCode})", "Task", "Status", "ReasonCode");
    internal static readonly OperationalEvent FilesystemDependencyUnavailable = E("Filesystem.DependencyUnavailable", "filesystem",
        LogLevel.Warning, "Filesystem dependency of {Task} unavailable: {ReasonCode}; its candidates stay withheld", "Task", "Status", "ReasonCode");
    internal static readonly OperationalEvent LedgerOwnershipAcquired = E("Scheduler.OwnershipAcquired", "scheduler", LogLevel.Information,
        "Execution ledger ownership acquired in {DurationMs} ms; previous owner {PreviousOwner}", "DurationMs", "PreviousOwner");
    internal static readonly OperationalEvent LedgerOwnershipUnavailable = E("Scheduler.OwnershipUnavailable", "scheduler", LogLevel.Warning,
        "Execution ledger ownership unavailable after {DurationMs} ms: {ReasonCode}", "DurationMs", "ReasonCode");
    internal static readonly OperationalEvent LedgerOwnershipReleased = E("Scheduler.OwnershipReleased", "scheduler", LogLevel.Information,
        "Execution ledger ownership released: {Outcome} after waiting {DurationMs} ms for {Users} users", "Outcome", "DurationMs", "Users");
    internal static readonly OperationalEvent SchedulerOccurrenceClaimed = E("Scheduler.OccurrenceClaimed", "scheduler", LogLevel.Information,
        "Scheduled occurrence {ScheduleOccurrenceId} claimed {AgeMs} ms after it was due", "ScheduleOccurrenceId", "AgeMs");
    internal static readonly OperationalEvent SchedulerClaimObserved = E("Scheduler.ClaimObserved", "scheduler", LogLevel.Information,
        "Scheduled occurrence {ScheduleOccurrenceId} already claimed: {Outcome}", "ScheduleOccurrenceId", "Outcome");

    // IMDb list reads: counts and codes only, never a list, a profile, an address or a title.
    internal static readonly OperationalEvent ImdbRead = E("Imdb.ListRead", "imdb", LogLevel.Information,
        "IMDb list read: {Items} titles over {Pages} pages in {DurationMs} ms (refresh {Refresh})", "Pages", "Items", "Refresh", "DurationMs");
    internal static readonly OperationalEvent ImdbUnavailable = E("Imdb.ListUnavailable", "imdb", LogLevel.Warning,
        "IMDb list not read: {ReasonCode} at page {Page}, HTTP {Status}, WAF action {WafAction}, content {ContentType}, Retry-After {RetryAfterSeconds} s; requests suppressed for {SuppressedSeconds} s (capped {SuppressionCapped}, refresh {Refresh})",
        "ReasonCode", "Refresh", "Page", "Status", "WafAction", "ContentType", "RetryAfterSeconds", "SuppressedSeconds", "SuppressionCapped");
    internal static readonly OperationalEvent ImdbHeldBack = E("Imdb.ListHeldBack", "imdb", LogLevel.Warning,
        "IMDb list not requested: requests suppressed after {ReasonCode} for {RetryAfterSeconds} more s (refresh {Refresh})", "ReasonCode", "Refresh", "RetryAfterSeconds");

    internal static IReadOnlyList<OperationalEvent> All => all;

    /// <summary>The catalogue by event code.</summary>
    internal static OperationalEvent? Find(string code) => all.FirstOrDefault(e => e.Code == code);

    /// <summary>The components of the catalogue, as the management log page filters them.</summary>
    internal static IReadOnlyList<string> Components => [.. all.Select(e => e.Component).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>Properties the event writer adds to every event.</summary>
    internal static readonly string[] Common = ["EventCode", "EventVersion", "CatalogueVersion", "Component"];
}

internal static class OperationalLog
{
    /// <summary>
    /// Writes one catalogue event. String values are escaped and credentials removed before
    /// they become properties (<see cref="LogSafety"/>); the sinks do the same again.
    /// </summary>
    internal static void Write(this ILogger? logger, OperationalEvent e, params (string Name, object? Value)[] properties)
    {
        if (logger is null || !logger.IsEnabled(e.Level)) return;
        var state = new List<KeyValuePair<string, object?>>(properties.Length + 5)
        {
            new("EventCode", e.Code), new("EventVersion", e.Version), new("CatalogueVersion", OperationalEvents.CatalogueVersion),
            new("Component", e.Component)
        };
        foreach (var (name, value) in properties)
            state.Add(new(name, value is string text ? name == "Title" ? LogSafety.Title(text) : LogSafety.Value(text) : value));
        // Text values render as they are, without quotes, in every destination.
        state.Add(new("{OriginalFormat}", Literal(e.Template, properties)));
        logger.Log(e.Level, new EventId(e.Id, e.Code), state, null, static (s, _) => Render(s));
    }

    // Only text takes the literal format; a number given it would not render at all.
    private static string Literal(string template, (string Name, object? Value)[] properties)
    {
        foreach (var (name, value) in properties)
            if (value is string) template = template.Replace("{" + name + "}", "{" + name + ":l}", StringComparison.Ordinal);
        return template;
    }
    private static string Render(List<KeyValuePair<string, object?>> state)
    {
        var template = ((string)state[^1].Value!).Replace(":l}", "}", StringComparison.Ordinal);
        foreach (var (key, value) in state)
            template = template.Replace("{" + key + "}", Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return template;
    }

    /// <summary>
    /// Correlation for everything logged until disposed, isolated to this asynchronous flow.
    /// Only domain identities already in use are pushed: no identity is invented here.
    /// </summary>
    private static readonly AsyncLocal<string?> execution = new();
    private static readonly AsyncLocal<string?> owner = new();

    /// <summary>The execution of the current flow, for work it hands to a background worker.</summary>
    internal static string? CurrentExecution => execution.Value;

    /// <summary>
    /// The owner of the current flow, for the management log buffer to keep owners apart. It is
    /// never pushed into the log context, so no log destination ever receives it.
    /// </summary>
    internal static string? CurrentOwner => owner.Value;

    internal static IDisposable Scope(params (string Name, object? Value)[] properties)
    {
        var pushed = new List<IDisposable>(properties.Length + 1);
        if (properties.FirstOrDefault(p => p.Name == "Owner").Value is string who)
        {
            var previousOwner = owner.Value;
            owner.Value = who;
            pushed.Add(new Restore(() => owner.Value = previousOwner));
        }
        if (properties.FirstOrDefault(p => p.Name == "ExecutionId").Value is string id)
        {
            var previous = execution.Value;
            execution.Value = id;
            pushed.Add(new Restore(() => execution.Value = previous));
        }
        foreach (var (name, value) in properties)
            if (value is not null && name != "Owner") pushed.Add(LogContext.PushProperty(name, value is string text ? LogSafety.Value(text) : value));
        return new Pop(pushed);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private sealed class Pop(List<IDisposable> pushed) : IDisposable
    {
        public void Dispose()
        {
            for (var i = pushed.Count - 1; i >= 0; i--) pushed[i].Dispose();
        }
    }
}
