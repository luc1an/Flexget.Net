using FlexGet.SeriesParsing;

namespace FlexGet.Api.Simulation;

public enum SeriesParsePhase { History, Decision, Inventory }

/// <summary>A parser dependency; failure state belongs to each capture, never this service.</summary>
public interface ISeriesParseSource
{
    SeriesParseResult Parse(int ordinal, SeriesParsePhase phase, string? title, string? name,
        SeriesParseOptions? options, SeriesParseLimits? limits, CancellationToken cancellation);
}

/// <summary>
/// Parse results by everything the parser reads: the title, the series name and every option,
/// the reference date among them. The parser is a pure function of those, so a result holds
/// for any later evaluation. It holds no evidence: no history, no ledger, no decision. A
/// timeout depends on the machine and is never kept.
/// </summary>
internal sealed class SeriesParseCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SeriesParseResult> results = new(StringComparer.Ordinal);
    private readonly int limit;
    private readonly long characterLimit;
    private int count;
    private long characters;

    /// <param name="limit">
    /// Results kept at most. A matched result and its key take about 1.4 KB, so the default
    /// is about 80 MB, and still holds one feed of 500 entries against 120 series.
    /// </param>
    /// <param name="characterLimit">
    /// Characters of keys kept at most, two bytes each: a key holds the title, the name and
    /// the alternate names, so a count alone would not bound the memory.
    /// </param>
    internal SeriesParseCache(int limit = 60_000, long characterLimit = 16 * 1024 * 1024)
    {
        this.limit = limit;
        this.characterLimit = characterLimit;
    }

    internal int Count => results.Count;

    internal SeriesParseResult Parse(string title, string? name, SeriesParseOptions options, CancellationToken cancellation,
        SeriesParsePhase phase = SeriesParsePhase.Decision)
    {
        var key = Key(title, name, options);
        if (results.TryGetValue(key, out var known))
        {
            Observability.OperationalTelemetry.ParseCache.Add(1, Observability.OperationalTelemetry.Tag("flexget.cache", "hit"));
            return known;
        }
        Observability.OperationalTelemetry.ParseCache.Add(1, Observability.OperationalTelemetry.Tag("flexget.cache", "miss"));
        var result = ParseTelemetry.Measured(phase, () => OfflineSeriesParser.Parse(title, name, options, null, cancellation));
        if (result.Status is not (SeriesParseStatus.Success or SeriesParseStatus.NoMatch)) return result;
        // Bounded by starting over; nothing depends on a result still being here.
        if (Interlocked.Increment(ref count) > limit || Interlocked.Add(ref characters, key.Length) > characterLimit)
        {
            Observability.OperationalTelemetry.ParseCache.Add(1, Observability.OperationalTelemetry.Tag("flexget.cache", "reset"));
            results.Clear();
            Interlocked.Exchange(ref count, 1);
            Interlocked.Exchange(ref characters, key.Length);
        }
        if (key.Length <= characterLimit) results[key] = result;
        return result;
    }

    /// <summary>Length prefixed, so no value can read as another.</summary>
    internal static string Key(string title, string? name, SeriesParseOptions options)
    {
        var key = new System.Text.StringBuilder(title.Length + 96);
        void Text(string? value) => key.Append(value?.Length ?? -1).Append(':').Append(value);
        void List(IReadOnlyList<string>? values)
        {
            key.Append(values?.Count ?? -1).Append('[');
            foreach (var value in values ?? []) Text(value);
        }
        Text(title); Text(name);
        key.Append((int)options.IdentifiedBy).Append(options.StrictName ? '1' : '0').Append(options.AllowSeasonless ? '1' : '0')
            .Append(options.PreferSpecials ? '1' : '0').Append(options.AssumeSpecial ? '1' : '0')
            .Append(options.DateDayFirst is { } day ? day ? '1' : '0' : '-').Append(options.DateYearFirst is { } year ? year ? '1' : '0' : '-')
            .Append(options.ReferenceDate?.DayNumber ?? -1).Append('|');
        List(options.AlternateNames); List(options.AllowGroups); List(options.SpecialIds);
        return key.ToString();
    }
}

/// <summary>Remembers terminal failures by source position across one capture's reparses.</summary>
internal sealed class CandidateParsing(ISeriesParseSource? source = null, SeriesParseCache? cache = null)
{
    private readonly Dictionary<int, SeriesParseResult> failures = new();
    internal bool TimedOut(int ordinal) => failures.ContainsKey(ordinal);
    internal SeriesCandidateParser For(SeriesParsePhase phase) =>
        (ordinal, title, name, options, limits, cancellation) => Parse(ordinal, phase, title, name, options, limits, cancellation);

    internal SeriesParseResult Parse(int ordinal, SeriesParsePhase phase, string? title, string? name,
        SeriesParseOptions? options, SeriesParseLimits? limits, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (failures.TryGetValue(ordinal, out var failure)) return failure;
        var result = source?.Parse(ordinal, phase, title, name, options, limits, cancellation)
            ?? (cache is not null && title is not null && options is not null && limits is null
                ? cache.Parse(title, name, options, cancellation, phase)
                : ParseTelemetry.Measured(phase, () => OfflineSeriesParser.Parse(title, name, options, limits, cancellation)));
        if (result.Status == SeriesParseStatus.OperationLimit) failures.Add(ordinal, result);
        return result;
    }
}

/// <summary>
/// Parse duration and status (OV1.9). It measures a parse that happened and changes nothing:
/// the result, the time limit and the cache are those of the parser. Phase and status are a
/// fixed set of tags; no title or name is ever recorded.
/// </summary>
internal static class ParseTelemetry
{
    internal static SeriesParseResult Measured(SeriesParsePhase phase, Func<SeriesParseResult> parse)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = parse();
        var tags = new[]
        {
            Observability.OperationalTelemetry.Tag("flexget.parse.phase", phase switch
            {
                SeriesParsePhase.History => "history", SeriesParsePhase.Decision => "decision", SeriesParsePhase.Inventory => "inventory", _ => "other"
            }),
            Observability.OperationalTelemetry.Tag("flexget.parse.status", Status(result.Status))
        };
        Observability.OperationalTelemetry.ParseDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        Observability.OperationalTelemetry.ParseResults.Add(1, tags);
        return result;
    }

    internal static string Status(SeriesParseStatus status) => status switch
    {
        SeriesParseStatus.Success => "success",
        SeriesParseStatus.NoMatch => "no-match",
        SeriesParseStatus.OperationLimit => "operation-limit",
        SeriesParseStatus.InputLimit => "input-limit",
        SeriesParseStatus.ComplexityLimit => "complexity-limit",
        SeriesParseStatus.InvalidInput or SeriesParseStatus.InvalidLimits => "invalid",
        SeriesParseStatus.UnsupportedInput or SeriesParseStatus.UnsupportedDate => "unsupported",
        SeriesParseStatus.Cancelled => "cancelled",
        _ => "other"
    };
}
