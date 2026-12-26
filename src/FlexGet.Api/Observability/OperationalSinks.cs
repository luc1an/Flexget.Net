using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Compact;
using Serilog.Parsing;

namespace FlexGet.Api.Observability;

/// <summary>
/// Every destination receives events through this: property values, message templates and
/// exceptions with credentials removed and control characters escaped (<see cref="LogSafety"/>).
/// A destination that fails is counted, never retried and never allowed to stop the caller.
/// </summary>
internal sealed class RedactingSink(ILogEventSink inner, Action? failed = null) : ILogEventSink
{
    private static readonly MessageTemplateParser Parser = new();
    private static readonly ConcurrentDictionary<string, MessageTemplate> Templates = new(StringComparer.Ordinal);

    internal static LogEvent Clean(LogEvent original)
    {
        var text = original.MessageTemplate.Text;
        var template = Templates.Count < 4096
            ? Templates.GetOrAdd(text, value => LogSafety.Redact(value) is var safe && safe == value ? original.MessageTemplate : Parser.Parse(LogSafety.Escape(safe)))
            : LogSafety.Redact(text) == text ? original.MessageTemplate : Parser.Parse(LogSafety.Escape(LogSafety.Redact(text)));
        var properties = original.Properties.Select(p => new LogEventProperty(p.Key, Clean(p.Value, 0)));
        var exception = original.Exception is null ? null : LogSafety.Exception(original.Exception);
        // Without an activity there is no trace to name; a default identity is not one.
        return original.TraceId is { } trace && original.SpanId is { } span
            ? new LogEvent(original.Timestamp, original.Level, exception, template, properties, trace, span)
            : new LogEvent(original.Timestamp, original.Level, exception, template, properties);
    }

    private static LogEventPropertyValue Clean(LogEventPropertyValue value, int depth) => depth > 8 ? new ScalarValue("…") : value switch
    {
        ScalarValue { Value: string text } => new ScalarValue(LogSafety.Value(text)),
        ScalarValue { Value: Uri uri } => new ScalarValue(LogSafety.Value(uri.ToString())),
        ScalarValue scalar => scalar,
        SequenceValue sequence => new SequenceValue(sequence.Elements.Take(64).Select(e => Clean(e, depth + 1))),
        StructureValue structure => new StructureValue(structure.Properties.Take(64).Select(p => new LogEventProperty(p.Name, Clean(p.Value, depth + 1))),
            structure.TypeTag),
        DictionaryValue dictionary => new DictionaryValue(dictionary.Elements.Take(64).Select(e =>
            new KeyValuePair<ScalarValue, LogEventPropertyValue>((ScalarValue)Clean(e.Key, depth + 1), Clean(e.Value, depth + 1)))),
        _ => value
    };

    public void Emit(LogEvent logEvent)
    {
        try { inner.Emit(Clean(logEvent)); }
        catch (Exception e) when (e is not OutOfMemoryException) { failed?.Invoke(); }
    }
}

/// <summary>
/// The human readable line, after the Python FlexGet daemon log: time, level, component, task,
/// message, then the correlation that tells concurrent work apart.
/// <code>2026-11-28 19:49:03 INF task         series_feed  Execution exec-… completed in 6200 ms [exec=1a2b3c4d]</code>
/// </summary>
internal sealed class OperationalTextFormatter : ITextFormatter
{
    private static string Level(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "VRB", LogEventLevel.Debug => "DBG", LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN", LogEventLevel.Error => "ERR", _ => "FTL"
    };

    private static string? Scalar(LogEvent e, string name) =>
        e.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: { } v } ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    internal static string Component(LogEvent e)
    {
        if (Scalar(e, "Component") is { } component) return component;
        var source = Scalar(e, "SourceContext") ?? "app";
        // Readable names rather than full internal class names.
        return source switch
        {
            "Serilog.AspNetCore.RequestLoggingMiddleware" => "http",
            "Microsoft.Hosting.Lifetime" => "manager",
            _ when source.EndsWith("HostedScheduler", StringComparison.Ordinal) || source.EndsWith("ScheduleDispatcher", StringComparison.Ordinal) => "scheduler",
            _ when source.Contains(".Shadow.", StringComparison.Ordinal) => "shadow",
            _ when source.Contains(".Authority.", StringComparison.Ordinal) => "authority",
            _ when source.Contains(".Recovery.", StringComparison.Ordinal) => "recovery",
            _ when source.Contains(".Import.", StringComparison.Ordinal) => "import",
            _ when source.Contains(".Execution.", StringComparison.Ordinal) => "task",
            _ when source.Contains(".Simulation.", StringComparison.Ordinal) => "simulation",
            _ => source[(source.LastIndexOf('.') + 1)..].ToLowerInvariant()
        };
    }

    public void Format(LogEvent e, TextWriter output)
    {
        output.Write(e.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        output.Write(' ');
        output.Write(Level(e.Level));
        output.Write(' ');
        output.Write(Component(e).PadRight(12));
        output.Write(' ');
        output.Write((Scalar(e, "Task") ?? "-").PadRight(16));
        output.Write(' ');
        // Properties are already escaped, so the rendering is one line.
        output.Write(LogSafety.Escape(Render(e)));
        var correlation = new[] { ("exec", Scalar(e, "ExecutionId")), ("occ", Scalar(e, "ScheduleOccurrenceId")), ("cap", Scalar(e, "CaptureId")),
            ("event", Scalar(e, "EventCode")) }.Where(p => p.Item2 is not null).Select(p => p.Item1 + "=" + Short(p.Item2!)).ToArray();
        if (correlation.Length > 0) output.Write(" [" + string.Join(' ', correlation) + "]");
        if (e.Exception is not null) output.Write(" | " + LogSafety.Escape(e.Exception.Message));
        output.WriteLine();
    }

    /// <summary>The message with text values as they are: no quotes and no second escaping.</summary>
    internal static string Render(LogEvent e)
    {
        var text = new StringBuilder();
        foreach (var token in e.MessageTemplate.Tokens)
        {
            if (token is not PropertyToken property) { text.Append(token.ToString()); continue; }
            if (!e.Properties.TryGetValue(property.PropertyName, out var value)) { text.Append(token.ToString()); continue; }
            text.Append(value is ScalarValue { Value: string s } ? s : value is ScalarValue scalar
                ? Convert.ToString(scalar.Value, CultureInfo.InvariantCulture) : value.ToString());
        }
        return text.ToString();
    }
    private static string Short(string id) => id.StartsWith("exec-", StringComparison.Ordinal) && id.Length > 13 ? id[5..13] : id.Length > 40 ? id[..40] : id;
}

/// <summary>
/// A bounded daily rolling file of one format. A day that reaches the size limit stops writing
/// and counts what it drops; files older than the retention are deleted. A failure to write is
/// counted and never thrown: logging decides nothing.
/// </summary>
internal sealed class RollingFileSink(string directory, string prefix, string extension, ITextFormatter formatter, long maximumBytes,
    int retainedDays, TimeProvider clock) : ILogEventSink, IDisposable
{
    private readonly object gate = new();
    private StreamWriter? writer;
    private string? day;
    private long written;
    private long dropped, failures;

    internal long Dropped => Interlocked.Read(ref dropped);
    internal long Failures => Interlocked.Read(ref failures);
    internal string Directory => directory;

    public void Emit(LogEvent logEvent)
    {
        try
        {
            using var text = new StringWriter(CultureInfo.InvariantCulture);
            formatter.Format(logEvent, text);
            var line = text.ToString();
            var bytes = Encoding.UTF8.GetByteCount(line);
            lock (gate)
            {
                var today = clock.GetUtcNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (today != day) Open(today);
                if (written + bytes > maximumBytes)
                {
                    Interlocked.Increment(ref dropped);
                    return;
                }
                writer!.Write(line);
                writer.Flush();
                written += bytes;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            Interlocked.Increment(ref failures);
            lock (gate) { writer?.Dispose(); writer = null; day = null; }
        }
    }

    private void Open(string today)
    {
        writer?.Dispose();
        System.IO.Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, prefix + today + extension);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        written = stream.Length;
        writer = new StreamWriter(stream, new UTF8Encoding(false));
        day = today;
        Prune();
    }

    private void Prune()
    {
        var oldest = clock.GetUtcNow().AddDays(-retainedDays).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, prefix + "*" + extension))
        {
            var stamp = Path.GetFileNameWithoutExtension(file)[prefix.Length..];
            if (stamp.Length == 8 && stamp.All(char.IsAsciiDigit) && string.CompareOrdinal(stamp, oldest) < 0)
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        lock (gate) { writer?.Dispose(); writer = null; }
    }
}

/// <summary>Where operational logs go (docs/operational-logging.md).</summary>
internal sealed record OperationalLoggingSettings(string ConsoleFormat, string? Directory, bool TextFile, bool JsonFile, long MaximumFileBytes,
    int RetainedDays)
{
    /// <summary>The console format was chosen with <c>FLEXGET_LOG_CONSOLE_FORMAT</c>.</summary>
    internal bool ConsoleFormatSet { get; init; }

    internal static OperationalLoggingSettings Read(IConfiguration configuration)
    {
        var console = configuration["FLEXGET_LOG_CONSOLE_FORMAT"] is "text" ? "text" : "json";
        var directory = configuration["FLEXGET_LOG_DIR"];
        if (string.IsNullOrWhiteSpace(directory))
        {
            var beside = configuration["FLEXGET_STATE_DB"] ?? configuration["FLEXGET_AUTH_DB"];
            directory = beside is null ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(beside))!, "logs");
        }
        static bool Flag(string? value, bool fallback) => value is null ? fallback : value == "true";
        var megabytes = int.TryParse(configuration["FLEXGET_LOG_MAX_FILE_MB"], out var mb) && mb is >= 1 and <= 1024 ? mb : 50;
        var days = int.TryParse(configuration["FLEXGET_LOG_RETAINED_DAYS"], out var d) && d is >= 1 and <= 365 ? d : 14;
        return new(console, directory, Flag(configuration["FLEXGET_LOG_TEXT_FILE"], true) && directory is not null,
            Flag(configuration["FLEXGET_LOG_JSON_FILE"], false) && directory is not null, megabytes * 1024L * 1024, days)
        { ConsoleFormatSet = configuration["FLEXGET_LOG_CONSOLE_FORMAT"] is "text" or "json" };
    }
}

/// <summary>The destinations built from the settings, and what they could not write.</summary>
internal sealed class OperationalLogOutputs : ILogEventSink, IDisposable
{
    private readonly List<ILogEventSink> sinks = [];
    private readonly List<RollingFileSink> files = [];
    private long failures;
    internal OperationalLoggingSettings Settings { get; }

    /// <param name="configured">
    /// Destinations configured under <c>Serilog:WriteTo</c>, used in place of the console when no
    /// console format is set: they receive events only after redaction, like every other.
    /// </param>
    internal OperationalLogOutputs(OperationalLoggingSettings settings, TimeProvider clock, TextWriter? console = null,
        ILogEventSink? configured = null)
    {
        Settings = settings;
        if (configured is not null && !settings.ConsoleFormatSet) sinks.Add(configured);
        else
        {
            ITextFormatter consoleFormat = settings.ConsoleFormat == "text" ? new OperationalTextFormatter() : new RenderedCompactJsonFormatter();
            sinks.Add(new WriterSink(console ?? Console.Out, consoleFormat));
        }
        if (settings.Directory is { } directory)
        {
            if (settings.TextFile) files.Add(new(directory, "flexget-", ".log", new OperationalTextFormatter(), settings.MaximumFileBytes, settings.RetainedDays, clock));
            if (settings.JsonFile) files.Add(new(directory, "flexget-", ".json", new RenderedCompactJsonFormatter(), settings.MaximumFileBytes, settings.RetainedDays, clock));
        }
        sinks.AddRange(files);
    }

    internal long Dropped => files.Sum(f => f.Dropped);
    /// <summary>The type of the last failure of a destination, for diagnostics.</summary>
    internal string? LastFailure { get; private set; }
    internal long Failures => Interlocked.Read(ref failures) + files.Sum(f => f.Failures);

    public void Emit(LogEvent logEvent)
    {
        var clean = RedactingSink.Clean(logEvent);
        foreach (var sink in sinks)
            try { sink.Emit(clean); }
            catch (Exception e) when (e is not OutOfMemoryException) { Interlocked.Increment(ref failures); LastFailure = e.GetType().Name; }
    }

    public void Dispose()
    {
        foreach (var file in files) file.Dispose();
    }

    private sealed class WriterSink(TextWriter writer, ITextFormatter formatter) : ILogEventSink
    {
        private readonly object gate = new();
        public void Emit(LogEvent logEvent)
        {
            lock (gate) formatter.Format(logEvent, writer);
        }
    }
}

internal static class OperationalLogging
{
    /// <summary>
    /// The destinations configured under <c>Serilog:WriteTo</c>, as one sink that the redacting
    /// outputs feed, or null when none is configured. They never receive an event directly.
    /// </summary>
    internal static Serilog.Core.Logger? ConfiguredDestinations(IConfiguration configuration)
    {
        var section = configuration.GetSection("Serilog").AsEnumerable()
            .Where(pair => pair.Value is not null && (pair.Key.StartsWith("Serilog:WriteTo", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.StartsWith("Serilog:Using", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!section.Any(pair => pair.Key.StartsWith("Serilog:WriteTo", StringComparison.OrdinalIgnoreCase))) return null;
        return Serilog.ConfigurationLoggerConfigurationExtensions.Configuration(new Serilog.LoggerConfiguration().MinimumLevel.Verbose().ReadFrom,
            new ConfigurationBuilder().AddInMemoryCollection(section).Build()).CreateLogger();
    }

    /// <summary>
    /// The Serilog section without its destinations: those are fed by the redacting outputs only.
    /// </summary>
    internal static IConfiguration WithoutDestinations(IConfiguration configuration)
    {
        var kept = configuration.GetSection("Serilog").AsEnumerable()
            .Where(pair => pair.Value is not null && !pair.Key.StartsWith("Serilog:WriteTo", StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.StartsWith("Serilog:Using", StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.StartsWith("Serilog:AuditTo", StringComparison.OrdinalIgnoreCase));
        return new ConfigurationBuilder().AddInMemoryCollection(kept).Build();
    }
}

