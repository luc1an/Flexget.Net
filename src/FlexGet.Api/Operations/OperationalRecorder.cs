using System.Diagnostics;
using FlexGet.Api.Execution;
using FlexGet.Api.Observability;
using FlexGet.Api.Simulation;

namespace FlexGet.Api.Operations;

// Computed for logs and metrics only; execution receipts remain the durable source.
internal sealed record ExecutionSummary(string ExecutionId, string Owner, string Task, string Origin, string? ScheduleOccurrenceId,
    DateTimeOffset Started, DateTimeOffset? Finished, long? DurationMs, string Outcome, string? SourceGeneration,
    int Entries, int Accepted, int Rejected, int Undecided, int Withheld, int Selected, int AcquisitionAttempts, int AcquisitionFailures,
    int ContentRejections, int FallbackRounds, int DuplicatesPrevented, int Confirmed, int AlreadyPresent, int NotSubmitted, int Uncertain,
    int NotificationsExpected, int NotificationsDelivered, int NotificationsFailed, int NotificationsUnknown, int ParserTimeouts,
    string Filesystem, bool ContentInspection, string[] Unavailable)
{
    /// <summary>Planned notifications the configuration asked not to send (nothing to notify).</summary>
    public int NotificationsSkipped { get; init; }
}

/// <summary>
/// What an execution observed besides its receipt: things the receipt does not keep.
/// </summary>
internal sealed record ExecutionFacts(string Origin, string? ScheduleOccurrenceId, int ContentRejections, int FallbackRounds, int ParserTimeouts,
    string Filesystem, bool ContentInspection);

/// <summary>
/// Turns what executions, schedules and feeds did into operational events, metrics and
/// transient summaries. It observes: it is called after a decision is made and diagnostics
/// cannot change a decision, release protection or block a
/// submission (docs/operational-logging.md).
/// </summary>
public sealed class OperationalRecorder(ILogger<OperationalRecorder> logger)
{
    internal string InstanceId { get; } = "api-" + Guid.NewGuid().ToString("N")[..12];

    // Diagnostics observe completed decisions and must never fail acquisition.
    private void Safely(string kind, string? owner, Action action)
    {
        try { action(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogWarning("Operational diagnostics for {Component} could not be emitted: {ErrorType}.", kind, e.GetType().Name);
        }
    }

    internal static int Timeouts(SimulationResult report) => report.Entries.Count(e => e.Reason == "series-timeout");

    /// <summary>The filesystem evidence of a capture, as its run observed it.</summary>
    internal static string Filesystem(ExecutionCapture capture) => capture.Filesystem;

    /// <summary>A configured feed captured for an execution, or the reason it was not.</summary>
    internal void Feed(string owner, string task, string origin, Stopwatch watch, ExecutionCapture? capture, Exception? failure)
    {
        Safely("feed", owner, () =>
        {
            var seconds = watch.Elapsed.TotalSeconds;
            OperationalTelemetry.FeedDuration.Record(seconds, OperationalTelemetry.Tag("flexget.outcome", failure is null ? "succeeded" : "failed"));
            if (capture is not null)
            {
                var timeouts = Timeouts(capture.Report);
                OperationalTelemetry.Feeds.Add(1, OperationalTelemetry.Tag("flexget.outcome", "succeeded"), OperationalTelemetry.Tag("flexget.reason", "other"));
                OperationalTelemetry.FeedEntries.Add(capture.RawEntries.Count);
                OperationalTelemetry.Filesystem.Add(1, OperationalTelemetry.Tag("flexget.provenance", capture.Filesystem));
                if (timeouts > 0)
                {
                    OperationalTelemetry.ParserTimeouts.Add(timeouts);
                    logger.Write(OperationalEvents.ParserTimeout, ("Task", task), ("Count", timeouts));
                }
                logger.Write(OperationalEvents.FeedCaptured, ("Task", task), ("Origin", origin), ("Entries", capture.RawEntries.Count),
                    ("DurationMs", (long)watch.Elapsed.TotalMilliseconds));
                var entries = capture.Report.Entries;
                logger.Write(OperationalEvents.CandidateSummary, ("Task", task), ("Accepted", entries.Count(e => e.Decision == "accepted")),
                    ("Rejected", entries.Count(e => e.Decision == "rejected")),
                    ("Undecided", entries.Count(e => e.Decision is not ("accepted" or "rejected"))), ("Withheld", 0));
                if (logger.IsEnabled(LogLevel.Debug))
                    foreach (var entry in entries.Take(500))
                        logger.Write(OperationalEvents.CandidateDecision, ("Task", task), ("EntryId", entry.Id), ("Title", entry.Title),
                            ("Outcome", entry.Decision), ("ReasonCode", entry.Reason));
                if (capture.Filesystem is not ("not-applicable" or "unknown"))
                    logger.Write(FilesystemProvenance.Verified(capture.Filesystem) ? OperationalEvents.FilesystemObserved : OperationalEvents.FilesystemUnavailable,
                        ("Task", task), ("Provenance", capture.Filesystem));
            }
            else
            {
                var code = failure is ExecutionProblem or SimulationProblem ? failure.Message : failure?.GetType().Name ?? "unknown";
                OperationalTelemetry.Feeds.Add(1, OperationalTelemetry.Tag("flexget.outcome", "failed"),
                    OperationalTelemetry.Tag("flexget.reason", OperationalTelemetry.Category(code)));
                logger.Write(OperationalEvents.FeedFetchFailed, ("Task", task), ("Origin", origin), ("ReasonCode", code));
            }
        });
    }

    internal void Started(ExecutionRecord record, string origin, string? occurrence) => Safely("log", null, () =>
        logger.Write(OperationalEvents.TaskStarted, ("Task", record.Task), ("ExecutionId", record.Id), ("Origin", origin),
            ("ScheduleOccurrenceId", occurrence)));

    /// <summary>
    /// An execution that was refused or failed before it finished, logged with its reason.
    /// </summary>
    internal void Refused(string owner, string task, string origin, string code, string? executionId = null, string? occurrence = null)
    {
        Safely("execution", owner, () =>
        {
            OperationalTelemetry.Executions.Add(1, OperationalTelemetry.Tag("flexget.origin", origin), OperationalTelemetry.Tag("flexget.outcome", "withheld"));
            logger.Write(OperationalEvents.TaskWithheld, ("Task", task), ("ExecutionId", executionId), ("ScheduleOccurrenceId", occurrence),
                ("Origin", origin), ("Outcome", "withheld"), ("ReasonCode", code));
        });
    }

    /// <summary>The summary of a finished execution, from its final receipt.</summary>
    internal static ExecutionSummary Summarize(string owner, ExecutionRecord record, ExecutionFacts facts)
    {
        var entries = record.Entries;
        var notifications = record.Notifications ?? [];
        var unavailable = new List<string>();
        if (record.FinishedAt is null) unavailable.Add("finish-time");
        if (facts.Filesystem == FilesystemProvenance.Unknown) unavailable.Add("filesystem");
        // Whether the add reached Transmission cannot be told for an uncertain one.
        var outcome = record.Status switch
        {
            "completed" => "completed",
            "partial" => "partial",
            "reconciliation-required" => "uncertain",
            "failed" => "failed",
            _ => record.Status
        };
        return new(record.Id, owner, record.Task, facts.Origin, facts.ScheduleOccurrenceId, record.StartedAt, record.FinishedAt,
            record.FinishedAt is { } finished ? (long)(finished - record.StartedAt).TotalMilliseconds : null, outcome, record.SourceGeneration,
            entries.Length, entries.Count(e => e.Decision == "accepted"), entries.Count(e => e.Decision == "rejected"),
            entries.Count(e => e.Decision is not ("accepted" or "rejected")), entries.Count(e => e.Status == "blocked"),
            entries.Count(e => e.Attempts > 0), entries.Sum(e => e.Attempts),
            entries.Count(e => e.Attempts > 0 && e.Status == "failed" && e.InfoHash is null),
            facts.ContentRejections, facts.FallbackRounds, entries.Count(e => e.Status == "native-receipt-present"),
            entries.Count(e => e.Status == "submitted"), entries.Count(e => e.Status == "already-present"),
            entries.Count(e => e.Status == "failed" && e.Attempts > 0), entries.Count(e => e.Status == "reconciliation-required"),
            notifications.Length, notifications.Count(n => n.Status == "delivered"),
            notifications.Count(n => n.Status is "failed" or "timed-out"), notifications.Count(n => n.Status is "interrupted" or "pending" or "unknown"),
            facts.ParserTimeouts, facts.Filesystem, facts.ContentInspection, [.. unavailable])
        { NotificationsSkipped = notifications.Count(n => n.Status == "skipped") };
    }

    internal void Finished(string owner, ExecutionRecord record, ExecutionFacts facts)
    {
        Safely("execution", owner, () => FinishedCore(owner, record, facts));
    }

    private void FinishedCore(string owner, ExecutionRecord record, ExecutionFacts facts)
    {
        var summary = Summarize(owner, record, facts);
        var tags = new[] { OperationalTelemetry.Tag("flexget.origin", facts.Origin), OperationalTelemetry.Tag("flexget.outcome", summary.Outcome) };
        OperationalTelemetry.Executions.Add(1, tags);
        if (summary.DurationMs is { } ms) OperationalTelemetry.ExecutionDuration.Record(ms / 1000.0, tags);
        foreach (var (decision, count) in new[] { ("accepted", summary.Accepted), ("rejected", summary.Rejected), ("undecided", summary.Undecided),
                     ("withheld", summary.Withheld) })
            if (count > 0) OperationalTelemetry.Decisions.Add(count, OperationalTelemetry.Tag("flexget.decision", decision));
        if (summary.ContentRejections > 0) OperationalTelemetry.ContentRejections.Add(summary.ContentRejections);
        if (summary.FallbackRounds > 0) OperationalTelemetry.FallbackRounds.Add(summary.FallbackRounds);
        foreach (var notification in record.Notifications ?? [])
            OperationalTelemetry.Notifications.Add(1, OperationalTelemetry.Tag("flexget.outcome", notification.Status));
        var properties = new (string, object?)[]
        {
            ("Task", record.Task), ("ExecutionId", record.Id), ("Origin", facts.Origin), ("ScheduleOccurrenceId", facts.ScheduleOccurrenceId),
            ("Outcome", summary.Outcome), ("DurationMs", summary.DurationMs), ("Entries", summary.Entries), ("Submitted", summary.Confirmed),
            ("AlreadyPresent", summary.AlreadyPresent), ("Failed", summary.NotSubmitted), ("Blocked", summary.Withheld),
            ("Uncertain", summary.Uncertain), ("DuplicatesPrevented", summary.DuplicatesPrevented)
        };
        logger.Write(summary.Outcome switch
        {
            "completed" => OperationalEvents.TaskCompleted,
            "uncertain" => OperationalEvents.TaskUncertain,
            "partial" => OperationalEvents.TaskPartial,
            _ => OperationalEvents.TaskFailed
        }, properties);
        foreach (var notification in record.Notifications ?? [])
            logger.Write(notification.Status == "delivered" ? OperationalEvents.NotificationCompleted : OperationalEvents.NotificationFailed,
                ("Task", record.Task), ("ExecutionId", record.Id), ("Outcome", notification.Status), ("Mechanism", notification.Mechanism));
    }

    internal void Occurrence(string? occurrence, string state, string? reason) => Safely("log", null, () =>
    {
        OperationalTelemetry.Occurrences.Add(1, OperationalTelemetry.Tag("flexget.outcome", state.ToLowerInvariant() switch
        {
            "finished" => "completed", "skipped" => "skipped", "blocked" => "blocked", "reconciliationrequired" => "uncertain",
            "interrupted" => "cancelled", _ => "other"
        }));
        logger.Write(state == "ReconciliationRequired" ? OperationalEvents.SchedulerOccurrenceRecoveryRequired : OperationalEvents.SchedulerOccurrenceCompleted,
            ("ScheduleOccurrenceId", occurrence), ("Outcome", state), ("ReasonCode", reason ?? "none"));
    });

    /// <summary>One submission outcome at the remote boundary.</summary>
    internal static void Submission(ILogger? logger, ExecutionRecord record, ExecutionEntry entry, long? milliseconds)
    {
        try
        {
            var (e, outcome) = entry.Status switch
            {
                "submitted" => (OperationalEvents.SubmissionConfirmed, "confirmed"),
                "already-present" => (OperationalEvents.SubmissionAlreadyPresent, "already-present"),
                "reconciliation-required" => (OperationalEvents.SubmissionUncertain, "uncertain"),
                "native-receipt-present" => (OperationalEvents.SubmissionDuplicatePrevented, "duplicate-prevented"),
                "blocked" => (OperationalEvents.SubmissionWithheld, "withheld"),
                _ => (OperationalEvents.SubmissionNotSubmitted, "not-submitted")
            };
            OperationalTelemetry.Submissions.Add(1, OperationalTelemetry.Tag("flexget.outcome", outcome),
                OperationalTelemetry.Tag("flexget.reason", OperationalTelemetry.Category(entry.Reason)));
            if (milliseconds is { } ms && outcome is "confirmed" or "already-present" or "uncertain")
                OperationalTelemetry.TransmissionDuration.Record(ms / 1000.0, OperationalTelemetry.Tag("flexget.outcome", outcome));
            logger.Write(e, ("Task", record.Task), ("ExecutionId", record.Id), ("EntryId", entry.Id), ("Title", entry.Title),
                ("Outcome", outcome), ("ReasonCode", entry.Reason), ("DurationMs", milliseconds));
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    internal void Instance(string phase) => Safely("instance", null, () =>
        logger.Write(phase == "started" ? OperationalEvents.ApplicationStarted : OperationalEvents.ApplicationStopping,
            ("ApplicationVersion", BuildInformation.Current.ApplicationVersion), ("InstanceId", InstanceId)));
}
