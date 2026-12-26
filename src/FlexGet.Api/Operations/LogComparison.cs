using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Observability;

namespace FlexGet.Api.Operations;

/// <summary>One log record in the common representation. Its detail is already sanitized.</summary>
/// <param name="Kind">What happened, as far as it is recognized; <c>unrecognized</c> otherwise.</param>
internal sealed record NormalizedLogEvent(string Source, DateTimeOffset? Timestamp, string Level, string Component, string? Task, string Kind,
    string? Outcome, string Detail, int Line);

internal sealed record LogLimits(long MaximumBytes = 64L * 1024 * 1024, int MaximumLineCharacters = 16 * 1024, int MaximumRecords = 1_000_000,
    int MaximumContinuationLines = 200);

/// <summary>
/// Reads sanitized logs of Python FlexGet and of this application into one representation, and
/// compares what can be compared (docs/operational-logging.md). It is a diagnostic: it reads
/// files, executes nothing of them, keeps nothing unsanitized and influences no readiness and no
/// authority. A missing Python record is not evidence of success.
/// </summary>
internal static partial class LogComparison
{
    // "2024-11-28 19:49:03 INFO     rss           series_feed Message"
    [GeneratedRegex(@"^(?<time>\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}(:\d{2}(\.\d+)?)?)\s+(?<level>[A-Z]+)\s+(?<component>[a-z_.0-9]+)\s+(?<rest>.*)$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PythonLine();

    private static readonly (string Component, Regex Pattern, string Kind, string? Outcome)[] PythonKinds =
    [
        ("manager", Rx(@"(daemon started|starting|initializ)"), "lifecycle.started", null),
        ("manager", Rx(@"(shutting down|shutdown|stopping|exiting)"), "lifecycle.stopping", null),
        ("manager", Rx(@"(reload|config.*(changed|loaded))"), "configuration.reloaded", null),
        ("manager", Rx(@"(cleanup|clean up|database cleanup)"), "database.cleanup", null),
        ("web_server", Rx(@"."), "web.lifecycle", null),
        ("web_server_daemon", Rx(@"."), "web.lifecycle", null),
        ("scheduler", Rx(@"defaulting to run all tasks on a 1 hour interval|no schedules"), "scheduler.default-hourly", null),
        ("scheduler", Rx(@"(error|exception|failed|unable).*(restor|job|load)|traceback|modulenotfound|importerror"), "scheduler.restore-failed", "failed"),
        ("scheduler", Rx(@"start"), "scheduler.started", null),
        ("schema", Rx(@"upgrad|migrat"), "database.migration", null),
        ("db_analyze", Rx(@"."), "database.analyze", null),
        ("db_vacuum", Rx(@"."), "database.vacuum", null),
        ("parser_internal", Rx(@"."), "series.identification-failed", "failed"),
        ("series.db", Rx(@"identified_by|identification|identified by"), "series.identification-established", null),
        ("seen_movies", Rx(@"reject|imdb|movie id|no.*id"), "candidate.rejected", "movie-identity-missing"),
        ("rss", Rx(@"\b(4\d\d|5\d\d)\b|error|unable|failed|timed? ?out|refused"), "feed.fetch-failed", "failed"),
        ("task", Rx(@"abort"), "task.aborted", "failed"),
        ("download", Rx(@"download"), "content.acquisition", null),
        ("transmission", Rx(@"added|adding"), "submission.confirmed", "confirmed"),
        ("transmission", Rx(@"error|fail|unable"), "submission.failed", "failed"),
    ];

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Dictionary<string, (string Kind, string? Outcome)> DotNetKinds = new(StringComparer.Ordinal)
    {
        ["Application.Started"] = ("lifecycle.started", null),
        ["Application.Stopping"] = ("lifecycle.stopping", null),
        ["Task.Started"] = ("task.started", null),
        ["Task.Completed"] = ("task.finished", "completed"),
        ["Task.Partial"] = ("task.finished", "partial"),
        ["Task.Uncertain"] = ("task.finished", "uncertain"),
        ["Task.Failed"] = ("task.aborted", "failed"),
        ["Task.Withheld"] = ("task.withheld", "withheld"),
        ["Feed.Captured"] = ("feed.captured", "succeeded"),
        ["Feed.FetchFailed"] = ("feed.fetch-failed", "failed"),
        ["Candidate.Decided"] = ("candidate.decided", null),
        ["Submission.Confirmed"] = ("submission.confirmed", "confirmed"),
        ["Submission.AlreadyPresent"] = ("submission.already-present", "already-present"),
        ["Submission.DefinitelyNotSubmitted"] = ("submission.failed", "failed"),
        ["Submission.Uncertain"] = ("submission.uncertain", "uncertain"),
        ["Submission.DuplicatePrevented"] = ("submission.duplicate-prevented", "duplicate-prevented"),
        ["Scheduler.OccurrenceCompleted"] = ("scheduler.occurrence", null),
    };

    /// <summary>Kinds both programs record, which are compared by count for each task.</summary>
    internal static readonly string[] Comparable = ["submission.confirmed", "feed.fetch-failed", "task.aborted", "lifecycle.started"];

    private static IEnumerable<string> Lines(TextReader reader, LogLimits limits, Action<string> problem)
    {
        long characters = 0;
        while (reader.ReadLine() is { } line)
        {
            characters += line.Length + 1;
            if (characters > limits.MaximumBytes) { problem("file-size-limit"); yield break; }
            yield return line.Length > limits.MaximumLineCharacters ? line[..limits.MaximumLineCharacters] : line;
        }
    }

    /// <param name="offset">The offset of the clock Python wrote its log with; its log carries none.</param>
    internal static (IReadOnlyList<NormalizedLogEvent> Events, string[] Problems) ReadPython(TextReader reader, LogLimits? limits = null,
        TimeSpan? offset = null)
    {
        limits ??= new();
        var problems = new List<string>();
        var events = new List<NormalizedLogEvent>();
        (DateTimeOffset? Time, string Level, string Component, string? Task, List<string> Text, int Line)? current = null;
        var number = 0;
        void Flush()
        {
            if (current is not { } c) return;
            var message = string.Join("\n", c.Text);
            var (kind, outcome) = ("unrecognized", (string?)null);
            foreach (var (component, pattern, k, o) in PythonKinds)
                if (component == c.Component && pattern.IsMatch(message)) { (kind, outcome) = (k, o); break; }
            // Only a sanitized and escaped detail is kept.
            events.Add(new("python", c.Time, c.Level, c.Component, c.Task, kind, outcome, LogSafety.Value(message, 400), c.Line));
        }
        foreach (var line in Lines(reader, limits, problems.Add))
        {
            number++;
            if (events.Count >= limits.MaximumRecords) { problems.Add("record-limit"); break; }
            var match = PythonLine().Match(line);
            if (!match.Success)
            {
                // A continuation: a title spread over lines, or a traceback.
                if (current is { } open && open.Text.Count < limits.MaximumContinuationLines) open.Text.Add(line);
                else if (current is null) problems.Add("text-before-first-record");
                continue;
            }
            Flush();
            DateTimeOffset? time = DateTime.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), offset ?? TimeSpan.Zero) : null;
            var rest = match.Groups["rest"].Value;
            // The task column is present when the record belongs to a task; it is one word.
            string? task = null;
            var parts = rest.Split(' ', 2, StringSplitOptions.None);
            if (parts.Length == 2 && Regex.IsMatch(parts[0], @"^[A-Za-z0-9_\-]{2,64}$") && rest.Length > parts[0].Length && rest[parts[0].Length..].StartsWith(' ')
                && LooksLikeTask(parts[0]))
            {
                task = parts[0];
                rest = parts[1].TrimStart();
            }
            current = (time, match.Groups["level"].Value, match.Groups["component"].Value, task, [rest], number);
        }
        Flush();
        return (events, [.. problems.Distinct()]);
    }

    // A task name in Python logs is padded into its own column, and is never an ordinary word
    // of a message such as "Starting" or "Daemon".
    private static bool LooksLikeTask(string word) => word.Contains('_', StringComparison.Ordinal) || word.Contains('-', StringComparison.Ordinal)
        || word.Any(char.IsDigit) || word.All(char.IsLower);

    internal static (IReadOnlyList<NormalizedLogEvent> Events, string[] Problems) ReadDotNet(TextReader reader, LogLimits? limits = null)
    {
        limits ??= new();
        var problems = new List<string>();
        var events = new List<NormalizedLogEvent>();
        var number = 0;
        foreach (var line in Lines(reader, limits, problems.Add))
        {
            number++;
            if (events.Count >= limits.MaximumRecords) { problems.Add("record-limit"); break; }
            if (line.Length == 0) continue;
            try
            {
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 16 });
                var root = document.RootElement;
                string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                var code = Text("EventCode");
                var (kind, outcome) = code is not null && DotNetKinds.TryGetValue(code, out var known) ? known : ("unrecognized", (string?)null);
                outcome = Text("Outcome") ?? outcome;
                events.Add(new("dotnet", DateTimeOffset.TryParse(Text("@t"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null,
                    Text("@l") ?? "Information", Text("Component") ?? "app", Text("Task"), kind, outcome, LogSafety.Value(Text("@m") ?? code ?? "", 400), number));
            }
            catch (JsonException) { problems.Add("not-structured-json"); }
        }
        return (events, [.. problems.Distinct()]);
    }

    private static int Usage(TextWriter stderr)
    {
        stderr.WriteLine("Usage: --compare-logs <python.log> [<flexget.json>] [--normalized] [--python-offset +02:00]");
        return 2;
    }

    internal sealed record Comparison(string Task, string Kind, int Python, int DotNet, string Result);

    /// <summary>
    /// Counts of comparable kinds for each task over the time both logs cover. Equal counts are
    /// equivalent observations, nothing more: similar numbers of submissions do not show the same
    /// decisions, which needs the same feed, configuration and history.
    /// </summary>
    internal static object Compare(IReadOnlyList<NormalizedLogEvent> python, IReadOnlyList<NormalizedLogEvent> dotnet)
    {
        DateTimeOffset? Min(IReadOnlyList<NormalizedLogEvent> events) => events.Where(e => e.Timestamp is not null).Select(e => e.Timestamp).Min();
        DateTimeOffset? Max(IReadOnlyList<NormalizedLogEvent> events) => events.Where(e => e.Timestamp is not null).Select(e => e.Timestamp).Max();
        var from = new[] { Min(python), Min(dotnet) }.Max();
        var to = new[] { Max(python), Max(dotnet) }.Min();
        var overlap = from is not null && to is not null && from <= to;
        bool Within(NormalizedLogEvent e) => overlap && e.Timestamp is { } t && t >= from && t <= to;
        var comparisons = new List<Comparison>();
        var keys = python.Concat(dotnet).Where(e => Comparable.Contains(e.Kind)).Select(e => (Task: e.Task ?? "-", e.Kind)).Distinct()
            .OrderBy(k => k.Task, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal);
        foreach (var (task, kind) in keys)
        {
            var p = python.Count(e => Within(e) && e.Kind == kind && (e.Task ?? "-") == task);
            var d = dotnet.Count(e => Within(e) && e.Kind == kind && (e.Task ?? "-") == task);
            var result = !overlap ? "incomparable-context" : p == d ? p == 0 ? "not-observed-in-overlap" : "equivalent-observations"
                : p == 0 ? "missing-python-observation" : d == 0 ? "missing-dotnet-observation" : "different-observed-outcomes";
            comparisons.Add(new(task, kind, p, d, result));
        }
        return new
        {
            overlap = overlap ? new { from, to } : null,
            comparisons,
            pythonOnly = python.Where(e => e.Kind != "unrecognized" && !Comparable.Contains(e.Kind)).GroupBy(e => e.Kind)
                .Select(g => new { kind = g.Key, count = g.Count(), result = "incomparable-no-equivalent" }),
            dotnetOnly = dotnet.Where(e => e.Kind != "unrecognized" && !Comparable.Contains(e.Kind)).GroupBy(e => e.Kind)
                .Select(g => new { kind = g.Key, count = g.Count(), result = "incomparable-no-equivalent" }),
            unrecognized = new { python = python.Count(e => e.Kind == "unrecognized"), dotnet = dotnet.Count(e => e.Kind == "unrecognized") },
            statement = "Diagnostic only. Missing Python records are not evidence of success; equal counts do not establish acceptance parity."
        };
    }

    /// <summary><c>--compare-logs &lt;python.log&gt; [&lt;flexget.json&gt;] [--normalized] [--python-offset +02:00]</c></summary>
    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        TimeSpan? offset = null;
        var position = Array.IndexOf(args, "--python-offset");
        if (position >= 0)
        {
            if (position + 1 >= args.Length || !TimeSpan.TryParse(args[position + 1].TrimStart('+'), CultureInfo.InvariantCulture, out var parsed))
                return Usage(stderr);
            offset = args[position + 1].StartsWith('-') ? -parsed.Duration() : parsed;
            args = [.. args.Take(position), .. args.Skip(position + 2)];
        }
        if (args.Length is < 1 or > 3 || args.Any(a => a.Length > 4096)) return Usage(stderr);
        var normalized = args.Contains("--normalized");
        var files = args.Where(a => a != "--normalized").ToArray();
        try
        {
            using var pythonReader = new StreamReader(files[0]);
            var (python, pythonProblems) = ReadPython(pythonReader, offset: offset);
            IReadOnlyList<NormalizedLogEvent> dotnet = [];
            string[] dotnetProblems = [];
            if (files.Length > 1)
            {
                using var dotnetReader = new StreamReader(files[1]);
                (dotnet, dotnetProblems) = ReadDotNet(dotnetReader);
            }
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                python = new { records = python.Count, problems = pythonProblems, kinds = python.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count()) },
                dotnet = new { records = dotnet.Count, problems = dotnetProblems, kinds = dotnet.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count()) },
                comparison = Compare(python, dotnet),
                events = normalized ? python.Concat(dotnet) : null
            }, options));
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine("The log could not be read: " + e.GetType().Name);
            return 3;
        }
    }
}
