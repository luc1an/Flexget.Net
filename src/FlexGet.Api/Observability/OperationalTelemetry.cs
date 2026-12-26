using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FlexGet.Api.Observability;

/// <summary>
/// Operational metrics and activities (docs/operational-logging.md). They are recorded whether
/// or not anything exports them; export is optional and disabled by default. Every tag is one of
/// a fixed, small set of values: no identity, title, address, name or message is ever a tag.
/// </summary>
internal static class OperationalTelemetry
{
    internal const string Name = "FlexGet.Operations";
    private static readonly string Version = BuildInformation.Current.ApplicationVersion;
    internal static readonly ActivitySource Source = new(Name, Version);
    internal static readonly Meter Meter = new(Name, Version);

    /// <summary>The values each tag may take. Anything else is recorded as "other".</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> Tags = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["flexget.origin"] = ["confirmed", "scheduled", "manual", "plan", "simulation", "generated", "feed", "other"],
        ["flexget.outcome"] = ["completed", "partial", "failed", "withheld", "uncertain", "cancelled", "succeeded", "refused", "confirmed",
            "already-present", "not-submitted", "duplicate-prevented", "delivered", "unsupported", "timed-out", "skipped", "match",
            "mismatch", "dropped", "claimed", "blocked", "other"],
        ["flexget.decision"] = ["accepted", "rejected", "undecided", "withheld", "other"],
        ["flexget.provenance"] = ["verified-inventory", "verified-empty", "synthetic-empty", "unavailable", "unreadable", "missing-mount",
            "resource-limit", "not-applicable", "unknown", "other"],
        ["flexget.component"] = ["task", "rss", "filter", "parser", "filesystem", "content", "transmission", "intent", "notify", "projection",
            "shadow", "recovery", "authority", "pairing", "scheduler", "import", "validation", "execution", "feed", "instance", "configuration",
            "log", "other"],
        ["flexget.reason"] = ["external", "configuration", "evidence", "safety", "authority", "pairing", "timeout", "limit", "cancelled",
            "duplicate", "other"],
        // OV1.9: parser, cache, discovery boundary, filesystem and ledger ownership.
        ["flexget.parse.phase"] = ["history", "decision", "inventory", "other"],
        ["flexget.parse.status"] = ["success", "no-match", "operation-limit", "input-limit", "complexity-limit", "invalid", "unsupported",
            "cancelled", "other"],
        ["flexget.cache"] = ["hit", "miss", "reset", "other"],
        ["flexget.boundary"] = ["reach-unknown", "provisional", "parser-timeout", "unidentified", "unsupported-rule", "unsupported-path", "other"],
        ["flexget.filesystem.reason"] = [.. Simulation.FilesystemReasons.All, "other"],
        ["flexget.lock"] = ["acquired", "unavailable", "released", "previous-clean", "previous-abandoned", "previous-unknown", "first-owner", "other"],
        ["flexget.imdb.outcome"] = ["read", "imdb-watchlist-access-challenge", "imdb-watchlist-captcha", "imdb-watchlist-forbidden",
            "imdb-watchlist-not-found", "imdb-watchlist-rate-limited", "imdb-watchlist-unexpected-page", "imdb-watchlist-unavailable",
            "imdb-watchlist-invalid-response", "imdb-watchlist-incomplete", "imdb-watchlist-size-limit", "imdb-watchlist-timeout",
            "imdb-watchlist-changed-during-read", "imdb-watchlist-redirect-denied", "other"],
    };

    internal static KeyValuePair<string, object?> Tag(string key, string? value) =>
        new(key, value is not null && Tags.TryGetValue(key, out var allowed) && allowed.Contains(value) ? value : "other");

    internal static bool IsBounded(string key, object? value) =>
        Tags.TryGetValue(key, out var allowed) && value is string text && allowed.Contains(text);

    /// <summary>A reason code reduced to its category, for a metric.</summary>
    internal static string Category(string? code) => code switch
    {
        null => "other",
        _ when code.StartsWith("database-pairing", StringComparison.Ordinal) => "pairing",
        _ when code.StartsWith("authority", StringComparison.Ordinal) || code.Contains("series-authority", StringComparison.Ordinal)
            || code == "manual-add-restricted-by-authority" => "authority",
        _ when code.Contains("timeout", StringComparison.Ordinal) => "timeout",
        _ when code.Contains("limit", StringComparison.Ordinal) => "limit",
        _ when code.Contains("cancel", StringComparison.Ordinal) => "cancelled",
        _ when code.Contains("reservation", StringComparison.Ordinal) || code.Contains("duplicate", StringComparison.Ordinal) => "duplicate",
        _ when code.StartsWith("transmission", StringComparison.Ordinal) || code.Contains("unavailable", StringComparison.Ordinal)
            || code.StartsWith("configured-rss", StringComparison.Ordinal) => "external",
        _ when code.Contains("configuration", StringComparison.Ordinal) || code.Contains("task-", StringComparison.Ordinal) => "configuration",
        _ when code.Contains("evidence", StringComparison.Ordinal) || code.Contains("sources-changed", StringComparison.Ordinal) => "evidence",
        _ => "other"
    };

    internal static readonly Counter<long> Executions = Meter.CreateCounter<long>("flexget.task.executions", "{execution}",
        "Task executions by origin and outcome.");
    internal static readonly Histogram<double> ExecutionDuration = Meter.CreateHistogram<double>("flexget.task.duration", "s",
        "Duration of a task execution from its start to its final receipt.");
    internal static readonly Counter<long> Occurrences = Meter.CreateCounter<long>("flexget.scheduler.occurrences", "{occurrence}",
        "Schedule occurrences by outcome.");
    internal static readonly Histogram<double> Admission = Meter.CreateHistogram<double>("flexget.scheduler.admission.duration", "s",
        "Time a scheduled occurrence waited for the execution gate.");
    internal static readonly Counter<long> GateBusy = Meter.CreateCounter<long>("flexget.execution.gate.busy", "{refusal}",
        "Requests refused because another execution held the gate.");
    internal static readonly Histogram<double> FeedDuration = Meter.CreateHistogram<double>("flexget.feed.duration", "s",
        "Duration of a configured feed capture.");
    internal static readonly Counter<long> Feeds = Meter.CreateCounter<long>("flexget.feed.captures", "{capture}",
        "Configured feed captures by outcome and failure category.");
    internal static readonly Counter<long> FeedEntries = Meter.CreateCounter<long>("flexget.feed.entries", "{entry}",
        "Entries of captured configured feeds.");
    internal static readonly Counter<long> Decisions = Meter.CreateCounter<long>("flexget.candidate.decisions", "{entry}",
        "Candidate decisions of executions.");
    internal static readonly Counter<long> ParserTimeouts = Meter.CreateCounter<long>("flexget.parser.timeouts", "{entry}",
        "Candidates whose series parse reached its time limit.");
    internal static readonly Counter<long> Filesystem = Meter.CreateCounter<long>("flexget.filesystem.observations", "{observation}",
        "Filesystem evidence of captures by provenance.");
    internal static readonly Histogram<double> AcquisitionDuration = Meter.CreateHistogram<double>("flexget.content.acquisition.duration", "s",
        "Duration of a torrent acquisition.");
    internal static readonly Counter<long> ContentRejections = Meter.CreateCounter<long>("flexget.content.rejections", "{entry}",
        "Accepted candidates rejected by their content.");
    internal static readonly Counter<long> FallbackRounds = Meter.CreateCounter<long>("flexget.content.fallback.rounds", "{round}",
        "Further rounds after content rejections.");
    internal static readonly Counter<long> Submissions = Meter.CreateCounter<long>("flexget.submissions", "{submission}",
        "Submission outcomes.");
    internal static readonly Histogram<double> TransmissionDuration = Meter.CreateHistogram<double>("flexget.transmission.add.duration", "s",
        "Duration of a Transmission add.");
    internal static readonly Histogram<double> PairingDuration = Meter.CreateHistogram<double>("flexget.pairing.verification.duration", "s",
        "Duration of a store pairing verification.");
    internal static readonly Histogram<double> CheckpointDuration = Meter.CreateHistogram<double>("flexget.pairing.checkpoint.duration", "s",
        "Duration of a shared checkpoint advance.");
    internal static readonly Counter<long> Notifications = Meter.CreateCounter<long>("flexget.notifications", "{notification}",
        "Notification outcomes.");

    internal static readonly Counter<long> ProjectionFailures = Meter.CreateCounter<long>("flexget.projection.failures", "{failure}",
        "Native release projections that stopped.");

    // ---- OV1.9 ----
    internal static readonly Histogram<double> ParseDuration = Meter.CreateHistogram<double>("flexget.parser.duration", "s",
        "Duration of one series parse that was not answered from the cache, by phase and status.");
    internal static readonly Counter<long> ParseResults = Meter.CreateCounter<long>("flexget.parser.results", "{parse}",
        "Series parses by phase and status; operation-limit is the time or operation limit, input and complexity limits are refusals.");
    internal static readonly Counter<long> ParseCache = Meter.CreateCounter<long>("flexget.parser.cache", "{lookup}",
        "Parse cache lookups: hits, misses and resets of the bounded cache.");
    internal static readonly Counter<long> DiscoveryBoundary = Meter.CreateCounter<long>("flexget.discovery.boundary.unverified", "{entry}",
        "Discoveries recorded as discovery-boundary-unverified, by the first cause that made them so.");
    internal static readonly Histogram<double> InventoryDuration = Meter.CreateHistogram<double>("flexget.filesystem.inventory.duration", "s",
        "Duration of one bounded filesystem inventory or dependency check, by result.");
    internal static readonly Counter<long> Inventories = Meter.CreateCounter<long>("flexget.filesystem.inventories", "{inventory}",
        "Filesystem inventories and dependency checks by result category.");
    internal static readonly Histogram<double> OwnershipDuration = Meter.CreateHistogram<double>("flexget.ledger.ownership.duration", "s",
        "Time to acquire, or to release after waiting for its users, the execution ledger ownership.");
    internal static readonly Counter<long> Ownership = Meter.CreateCounter<long>("flexget.ledger.ownership", "{event}",
        "Execution ledger ownership acquisitions, refusals, releases and what the previous owner left.");
    internal static readonly Histogram<double> ClaimAge = Meter.CreateHistogram<double>("flexget.scheduler.claim.age", "s",
        "Time between the instant an occurrence was due and its claim.");
    internal static readonly Counter<long> ImdbReads = Meter.CreateCounter<long>("flexget.imdb.reads", "{read}",
        "IMDb list reads that reached the network, by outcome; held-back reads are counted with the code they repeat.");

    /// <summary>Gauges read from state on collection only; nothing is read when nothing collects.</summary>
    internal static void Gauges(Func<OperationalGauges?> read)
    {
        lock (GaugeGate)
        {
            gaugeSource = read;
            if (gaugesCreated) return;
            gaugesCreated = true;
        }
        Meter.CreateObservableGauge("flexget.intents.open", () => gaugeSource?.Invoke()?.OpenIntents ?? 0, "{intent}", "Reserved or uncertain submission intents.");
    }

    private static readonly object GaugeGate = new();
    private static bool gaugesCreated;
    private static Func<OperationalGauges?>? gaugeSource;

    internal static Activity? Start(string name, string component, ActivityKind kind = ActivityKind.Internal, ActivityContext parent = default)
    {
        var activity = Source.StartActivity(name, kind, parent);
        activity?.SetTag("flexget.component", component);
        return activity;
    }

    internal static void End(this Activity? activity, string outcome)
    {
        if (activity is null) return;
        activity.SetTag("flexget.outcome", Tag("flexget.outcome", outcome).Value);
        activity.Dispose();
    }
}

internal sealed record OperationalGauges(long OpenIntents);
