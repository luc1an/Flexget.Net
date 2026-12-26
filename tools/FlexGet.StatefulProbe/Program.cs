using System.Globalization;
using System.Text.Json;
using FlexGet.Core.Execution;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
internal static class Program
{
    public static void Main(string[] args)
    {

        try
        {
            using var input = Console.OpenStandardInput(); using var buffer = new MemoryStream(); var chunk = new byte[8192]; int read;
            while ((read = input.Read(chunk)) != 0) { if (buffer.Length + read > 2097152) throw new InvalidDataException(); buffer.Write(chunk, 0, read); }
            var cases = JsonSerializer.Deserialize<JsonElement[]>(buffer.ToArray(), new JsonSerializerOptions { MaxDepth = 32 }) ?? throw new InvalidDataException();
            if (cases.Length > 1024 || cases.Sum(c => c.GetProperty("entries").GetArrayLength()) > 4096) throw new InvalidDataException();
            Console.WriteLine(JsonSerializer.Serialize(cases.Select(StatefulProbe.Evaluate).ToArray()));
        }
        catch { Console.Error.WriteLine("Invalid synthetic state probe input"); Environment.ExitCode = 1; }
    }
}

public static class StatefulProbe
{
    public static object Evaluate(JsonElement c)
    {
        if (c.GetProperty("plugin").GetString() == "EpisodeAcceptance") return EpisodeAcceptance(c);
        Allowed(c, "id", "plugin", "rules", "snapshot", "entries", "clock", "expected");
        var compiled = StateRuleCompiler.Compile(c.GetProperty("rules").GetRawText());
        if (compiled.Rules is null) return View(new(compiled.Status, [], [], [], []));
        if (!Enum.TryParse<StatePlugin>(c.GetProperty("plugin").GetString(), false, out var plugin) || !Enum.IsDefined(plugin)) throw new InvalidDataException();
        var result = SyntheticStateEvaluator.Evaluate(plugin, compiled.Rules, Snapshot(c.GetProperty("snapshot")),
            c.GetProperty("entries").EnumerateArray().Select(Entry).ToArray(), Time(c.GetProperty("clock").GetString())!.Value);
        return View(result);
    }
    public static object EpisodeAcceptance(JsonElement c)
    {
        var snapshot = c.GetProperty("snapshot");
        var candidates = c.GetProperty("entries").EnumerateArray().Select(e => new EpisodeDecisionCandidate(
            Str(e, "id")!, Parse(Str(e, "title")!, "Show")!, Quality(Str(e, "quality")!), e.GetProperty("proper").GetInt32())).ToArray();
        var records = snapshot.GetProperty("releases").EnumerateArray().Select(r => new EpisodeHistoryRecord(
            Str(r, "id")!, Str(r, "identifier")!, Quality(Str(r, "quality")!), r.GetProperty("proper").GetInt32(), r.GetProperty("downloaded").GetBoolean()));
        var result = EpisodeAcceptanceEvaluator.Evaluate(candidates, new("Show", snapshot.GetProperty("complete").GetBoolean(),
            snapshot.GetProperty("beginAbsent").GetBoolean(), snapshot.GetProperty("seasonPacksAbsent").GetBoolean(), records),
            new(c.GetProperty("upgrade").GetBoolean(), c.GetProperty("propers").GetBoolean()));
        return new { status = result.Status.ToString(), items = result.Items.Select(i => new { id = i.Id, decision = i.Decision.ToString(), reason = i.Reason.ToString() }) };
    }
    public static SyntheticState Snapshot(JsonElement s)
    {
        Allowed(s, "version", "complete", "seen", "failures", "existing", "releases");
        IEnumerable<JsonElement> Items(string key) => s.TryGetProperty(key, out var value) ? value.EnumerateArray().ToArray() : [];
        return new(s.GetProperty("version").GetString()!, s.GetProperty("complete").GetBoolean(),
            Items("seen").Select(r => { Allowed(r, "id", "owner", "task", "local", "field", "value", "added"); return new SeenRecord(Str(r, "id")!, Str(r, "owner")!, Str(r, "task"), BoolNull(r, "local"), Str(r, "field")!, Str(r, "value"), Time(Str(r, "added"))); }),
            Items("failures").Select(r => { Allowed(r, "id", "title", "url", "count", "retry_at"); return new FailureRecord(Str(r, "id")!, Str(r, "title")!, Str(r, "url")!, r.GetProperty("count").GetInt32(), Time(Str(r, "retry_at"))); }),
            Items("existing").Select(r => { Allowed(r, "id", "key", "title", "name"); return new ExistingSeriesRecord(Str(r, "id")!, Str(r, "key")!, Parse(Str(r, "title")!, Str(r, "name")!)!); }),
            Items("releases").Select(r => { Allowed(r, "id", "key", "date", "quality", "proper", "downloaded"); return new SeriesReleaseRecord(Str(r, "id")!, Str(r, "key")!, DateOnly.ParseExact(Str(r, "date")!, "yyyy-MM-dd", CultureInfo.InvariantCulture), Quality(Str(r, "quality")!), r.GetProperty("proper").GetInt32(), r.GetProperty("downloaded").GetBoolean()); }));
    }
    private static StateEntry Entry(JsonElement e)
    {
        Allowed(e, "id", "fields", "state", "immortal", "key", "parsed", "name", "quality");
        var fields = e.GetProperty("fields").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind switch
        { JsonValueKind.Null => StateAtom.Null, JsonValueKind.String => StateAtom.From(p.Value.GetString()!), JsonValueKind.Number => StateAtom.From(p.Value.GetInt64()), _ => throw new InvalidDataException() }, StringComparer.Ordinal);
        var state = e.TryGetProperty("state", out var v) ? Enum.Parse<EntryState>(v.GetString()!, false) : EntryState.Undecided;
        return new(Str(e, "id")!, fields, state, e.TryGetProperty("immortal", out var i) && i.GetBoolean(), Str(e, "key"),
            Str(e, "parsed") is { } title ? Parse(title, Str(e, "name") ?? "Show") : null, Str(e, "quality") is { } q ? Quality(q) : null);
    }
    public static object View(StateResult r) => new
    {
        status = r.Status.ToString(),
        decisions = r.Decisions.Select(d => new { entry = d.EntryId, before = d.Before.ToString(), after = d.After.ToString(), reason = d.Reason.ToString(), retry = d.Retry.ToString(), consulted = d.Consulted }),
        intents = r.Intents.Select(i => new
        {
            sequence = i.Sequence,
            kind = i.Kind.ToString(),
            plugin = i.Plugin.ToString(),
            phase = i.Phase.ToString(),
            entry = i.EntryId,
            record = i.RecordId,
            version = i.SnapshotVersion,
            precondition = i.Precondition.ToString(),
            reason = i.Reason.ToString(),
            fields = i.Fields,
            count = i.Count,
            retryAt = Format(i.RetryAt),
            failedAt = Format(i.FailedAt),
            task = i.Task,
            local = i.Local,
            title = i.Title,
            url = i.OriginalUrl,
            disposition = i.Disposition.ToString()
        }),
        trace = r.Trace.Select(t => new { sequence = t.Sequence, plugin = t.Plugin.ToString(), phase = t.Phase.ToString(), entry = t.EntryOrdinal, reason = t.Reason.ToString(), before = t.Before?.ToString(), after = t.After?.ToString() }),
        evidence = r.Evidence
    };
    private static string? Format(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
    public static DateTimeOffset? Time(string? text) => text is null ? null : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).ToUniversalTime();
    private static string? Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetString() : null;
    private static bool? BoolNull(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetBoolean() : null;
    public static QualityValue Quality(string text) => text == "unknown" ? OfflineQuality.ParseTitle("").Value! : OfflineQuality.ParseDescription(text).Value ?? throw new InvalidDataException();
    public static SeriesIdentity? Parse(string title, string name) => OfflineSeriesParser.Parse(title, name, new(ReferenceDate: new(2026, 10, 24))).Value;
    private static void Allowed(JsonElement e, params string[] keys)
    { var names = new HashSet<string>(StringComparer.Ordinal); foreach (var p in e.EnumerateObject()) if (!names.Add(p.Name) || !keys.Contains(p.Name, StringComparer.Ordinal)) throw new InvalidDataException(); }
}
