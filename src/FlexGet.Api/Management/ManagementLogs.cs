using Serilog.Core;
using Serilog.Events;

namespace FlexGet.Api.Management
{
    /// <param name="EventCode">The operational event code (docs/operational-logging.md), or null for an event
    /// that predates the catalogue: HTTP requests, hosting, the scheduler worker and RSS simulations.</param>
    public sealed record ManagementLog(long Id, DateTimeOffset Timestamp, string Severity, string Component,
        string Message, string? Task = null, string? ExecutionId = null, string? EventCode = null)
    {
        /// <summary>The owner of the flow that emitted it, kept to keep owners apart; never returned.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Owner { get; init; }
        /// <summary>
        /// A routine HTTP component entry: a successful request that is neither a sign in nor a
        /// sign out (production maintenance M5). Left out of the default view, shown when the HTTP
        /// component is chosen. Errors, refusals and security events are never routine.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Routine { get; init; }
    }

    /// <summary>Bounded safe projection, never a rendered-message/exception/property log buffer.</summary>
    public sealed partial class ManagementLogs : ILogEventSink
    {
        public const int Capacity = 500;
        private readonly object gate = new();
        private readonly Queue<ManagementLog> records = new();
        private long sequence;
        public static bool IsRoutineRequest(LogEvent e) =>
            e.Exception is null && e.Level < LogEventLevel.Warning &&
            e.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: "Serilog.AspNetCore.RequestLoggingMiddleware" } &&
            e.Properties.TryGetValue("RequestMethod", out var method) && method is ScalarValue { Value: "GET" or "HEAD" or "OPTIONS" } &&
            e.Properties.TryGetValue("StatusCode", out var status) && status is ScalarValue { Value: int code } && code is >= 100 and < 400;
        public void Emit(LogEvent e)
        {
            if (IsRoutineRequest(e)) return;
            string? Scalar(string key) => e.Properties.TryGetValue(key, out var v) && v is ScalarValue { Value: string s } ? s : null;
            var source = Scalar("SourceContext");
            string? message = null, component = null;
            bool routine = false;
            // OV1 catalogue events: projected from their own template and properties, redacted
            // again, never from a rendered message or an exception. Debug and verbose events are
            // left to the log files, so the bounded buffer keeps what operators read.
            if (Scalar("EventCode") is { } eventCode && Observability.OperationalEvents.Find(eventCode) is { } known)
            {
                if (e.Level < LogEventLevel.Information) return;
                var task = Scalar("Task") is { Length: > 0 and <= 256 } t ? Observability.LogSafety.Value(t, 256) : null;
                var execution = Scalar("ExecutionId") is { } x && ExecutionId().IsMatch(x) ? x : null;
                var owner = Observability.OperationalLog.CurrentOwner;
                Add(new(0, e.Timestamp.ToUniversalTime(), e.Level.ToString(), known.Component, Render(known.Template, e, hideExecution: owner is null), task,
                    // Without a known owner the execution is not shown: it could be another owner's.
                    owner is null ? null : execution, known.Code) { Owner = owner });
                return;
            }
            if (source == "Serilog.AspNetCore.RequestLoggingMiddleware" &&
                e.Properties.TryGetValue("StatusCode", out var status) && status is ScalarValue { Value: int code } && code is >= 100 and <= 599)
            {
                var method = Scalar("RequestMethod") is "GET" or "POST" or "HEAD" or "OPTIONS" ? Scalar("RequestMethod")! : "HTTP";
                var path = Scalar("RequestPath") ?? "";
                var route = path switch
                {
                    "/api/health" => "health",
                    "/api/version" => "build information",
                    "/api/tasks" => "tasks",
                    "/api/series" => "legacy series",
                    "/api/auth/login" => "sign in",
                    "/api/auth/logout" => "sign out",
                    "/api/auth/me" => "session",
                    "/api/auth/csrf" => "session security",
                    "/api/management/status" => "management status",
                    "/api/management/history" => "execution history",
                    "/api/management/schedule" => "schedule",
                    "/api/management/logs" => "logs",
                    "/api/management/sources" => "source copies",
                    "/api/simulation/run" => "RSS simulation",
                    _ when path.StartsWith("/api/tasks/", StringComparison.Ordinal) => "task details",
                    _ when path.StartsWith("/api/series/", StringComparison.Ordinal) => "legacy series details",
                    _ when path.StartsWith("/api/management/history/", StringComparison.Ordinal) => "execution details",
                    _ => "other route"
                };
                component = "HTTP"; message = $"{method} {route} returned {code}.";
                routine = e.Level < LogEventLevel.Warning && code < 400 && route is not ("sign in" or "sign out");
            }
            else if (source == "FlexGet.Api.Simulation.RssSimulations")
            {
                component = "Simulation";
                message = e.MessageTemplate.Text switch
                {
                    "RSS simulation started (effects disabled)" => "RSS simulation started; effects disabled.",
                    "RSS source snapshot acquired (effects disabled)" => "RSS source snapshot acquired; effects disabled.",
                    "RSS simulation completed (effects disabled)" => "RSS simulation completed; effects disabled.",
                    "RSS simulation rejected (effects disabled)" => "RSS simulation rejected; effects disabled.",
                    "RSS simulation cancelled (effects disabled)" => "RSS simulation cancelled; effects disabled.",
                    _ => null
                };
            }
            else if (source == "FlexGet.Api.Execution.HostedScheduler")
            {
                component = "Worker";
                message = e.MessageTemplate.Text switch
                {
                    "Hosted scheduler started with {PollSeconds}s polling; scheduled execution requires verified standing authorization." => "Scheduler started; standing authorization is required for execution.",
                    "Hosted scheduler stopping; awaiting admitted dispatch or host shutdown deadline." => "Scheduler stopping; awaiting admitted work or stop deadline.",
                    "Hosted scheduler observed shutdown cancellation." => "Scheduler observed shutdown cancellation.",
                    "Hosted scheduler stopped." => "Scheduler stopped.",
                    _ => null
                };
            }
            else if (source == "Microsoft.Hosting.Lifetime")
            {
                component = "Hosting";
                message = e.MessageTemplate.Text switch
                {
                    "Application started. Press Ctrl+C to shut down." => "API started.",
                    "Application is shutting down..." => "API stopping.",
                    _ => null
                };
            }
            if (message is null || component is null) return;
            Add(new(0, e.Timestamp.ToUniversalTime(), e.Level.ToString(), component, message) { Routine = component == "HTTP" && routine });
        }

        private void Add(ManagementLog record)
        {
            lock (gate)
            {
                records.Enqueue(record with { Id = ++sequence });
                while (records.Count > Capacity) records.Dequeue();
            }
        }

        [System.Text.RegularExpressions.GeneratedRegex("^exec-[0-9a-f]{32}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
        private static partial System.Text.RegularExpressions.Regex ExecutionId();

        /// <summary>The catalogue template with its properties; every text value is redacted and escaped.</summary>
        private static string Render(string template, LogEvent e, bool hideExecution)
        {
            var text = System.Text.RegularExpressions.Regex.Replace(template, @"\{(?<name>[A-Za-z]+)\}", m =>
                hideExecution && m.Groups["name"].Value == "ExecutionId" ? "(execution not shown)" :
                e.Properties.TryGetValue(m.Groups["name"].Value, out var value) && value is ScalarValue { Value: var scalar } && scalar is not null
                    ? scalar is string s ? Observability.LogSafety.Value(s, 200)
                        : Convert.ToString(scalar, System.Globalization.CultureInfo.InvariantCulture) ?? ""
                    : "-", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100));
            return Observability.LogSafety.Value(text, 512);
        }

        /// <summary>The component filters the endpoint accepts: the earlier ones and the catalogue's.</summary>
        public static IReadOnlyList<string> Components => ["HTTP", "Hosting", "Worker", "Simulation", .. Observability.OperationalEvents.Components];
        public (ManagementLog[] Items, long Dropped) Snapshot()
        { lock (gate) return (records.Reverse().ToArray(), Math.Max(0, sequence - records.Count)); }
    }
}
