using System.Security;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Rss;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
internal static class Program
{
    public static void Main(string[] args)
    {

        try
        {
            using var input = Console.OpenStandardInput(); using var buffer = new MemoryStream(); var chunk = new byte[8192]; int read;
            while ((read = input.Read(chunk)) != 0) { if (buffer.Length + read > 2097152) throw new InvalidDataException(); buffer.Write(chunk, 0, read); }
            var cases = JsonSerializer.Deserialize<JsonElement[]>(buffer.ToArray(), new JsonSerializerOptions { MaxDepth = 32 }) ?? throw new InvalidDataException();
            if (cases.Length > 512) throw new InvalidDataException();
            if (cases.Sum(c => c.GetProperty("entries").GetArrayLength()) > 4096) throw new InvalidDataException();
            Console.WriteLine(JsonSerializer.Serialize(cases.Select(PipelineProbe.Evaluate).ToArray()));
        }
        catch { Console.Error.WriteLine("Invalid synthetic pipeline probe input"); Environment.ExitCode = 1; }
    }
}

public static class PipelineProbe
{
    public static object Evaluate(JsonElement item)
    {
        foreach (var p in item.EnumerateObject()) if (p.Name is not ("id" or "rules" or "entries" or "raw" or "expected" or "yaml")) throw new InvalidDataException();
        string yaml = item.TryGetProperty("yaml", out var suppliedYaml) ? suppliedYaml.GetString()! :
            "tasks:\n  fixture:\n    fixture_data: " + item.GetProperty("rules").GetRawText();
        var compiled = OfflineRuleCompiler.Compile(yaml, "fixture");
        if (compiled.Configuration is null) return new { configuration = (string?)null, result = new { status = compiled.Status.ToString(), entries = Array.Empty<object>(), trace = Array.Empty<object>(), deferred = Array.Empty<object>() } };
        var seeds = item.GetProperty("entries").EnumerateArray().ToArray();
        var xml = new StringBuilder("<rss version=\"2.0\"><channel>");
        foreach (var seed in seeds)
        {
            foreach (var p in seed.EnumerateObject()) if (p.Name is not ("title" or "url" or "quality" or "files" or "state" or "immortal")) throw new InvalidDataException();
            xml.Append("<item><title>").Append(SecurityElement.Escape(seed.GetProperty("title").GetString())).Append("</title><link>")
                .Append(SecurityElement.Escape(seed.TryGetProperty("url", out var url) ? url.GetString() : "https://fixture.invalid/entry")).Append("</link>");
            if (seed.TryGetProperty("quality", out var quality)) xml.Append("<quality>").Append(SecurityElement.Escape(quality.GetString())).Append("</quality>");
            xml.Append("</item>");
        }
        xml.Append("</channel></rss>");
        byte[] bytes = Encoding.UTF8.GetBytes(xml.ToString());
        var options = new RssOptions(OtherFields: seeds.Any(s => s.TryGetProperty("quality", out _)) ? [new("quality", "quality")] : null);
        var rss = OfflineRssParser.Parse(bytes, options);
        if (rss.Status != RssStatus.Success || rss.Entries.Count != seeds.Length) throw new InvalidDataException();
        var inputSeeds = rss.Entries.Select((r, i) => new PipelineSeed("seed-" + (i + 1), r,
            seeds[i].TryGetProperty("state", out var state) ? state.GetString() switch
            { "Accepted" => EntryState.Accepted, "Rejected" => EntryState.Rejected, "Failed" => EntryState.Failed, "Undecided" => EntryState.Undecided, _ => throw new InvalidDataException() } : EntryState.Undecided,
            seeds[i].TryGetProperty("immortal", out var immortal) && immortal.GetBoolean(),
            seeds[i].TryGetProperty("files", out var files) && files.ValueKind != JsonValueKind.Null ? files.EnumerateArray().Select(v => v.GetString()!).ToArray() : null)).ToArray();
        PipelineFeed feed = item.TryGetProperty("raw", out var raw) && raw.GetBoolean() ? new("feed", bytes, Options: options) : new("feed", Entries: inputSeeds);
        var result = OfflineTaskPipeline.Run([feed], compiled.Configuration, new DateOnly(2026, 10, 24));
        return new { configuration = compiled.Configuration.Digest, result = View(result) };
    }
    public static object View(PipelineResult result) => new
    {
        status = result.Status.ToString(),
        entries = result.Entries.Select(e => new
        {
            ordinal = e.Ordinal,
            id = e.Id,
            feed = e.FeedId,
            feedOrdinal = e.FeedOrdinal,
            originalTitle = e.OriginalTitle,
            title = e.Title,
            originalUrl = e.OriginalUrl,
            url = e.Url,
            explicitQuality = e.ExplicitQuality,
            detected = e.DetectedQuality?.Name,
            effective = e.EffectiveQuality?.Name,
            origin = e.QualityOrigin.ToString(),
            detectedDetails = QualityView(e.DetectedQuality),
            effectiveDetails = QualityView(e.EffectiveQuality),
            metadataDigest = MetadataDigest(e.Metadata),
            files = e.ContentFiles,
            seriesStatus = e.Series?.Status.ToString(),
            seriesName = e.Series?.Value?.Name,
            identifiers = e.Series?.Value?.Identifiers,
            seriesDetails = SeriesView(e.Series?.Value),
            seriesQuality = e.Series?.Value?.Quality.Name,
            state = e.State.ToString(),
            reason = e.Reason.ToString(),
            final = e.IsFinal
        }),
        trace = result.Trace.Select(e => new
        {
            sequence = e.Sequence,
            stage = e.Stage.ToString(),
            kind = e.Kind.ToString(),
            entry = e.Entry,
            before = e.Before?.ToString(),
            after = e.After?.ToString(),
            reason = e.Reason.ToString()
        }),
        deferred = result.Deferred.Select(d => new { entry = d.Entry, kind = d.Kind.ToString() })
    };
    private static object? QualityView(QualityValue? q)
    {
        if (q is null) return null;
        string[] kinds = ["resolution", "source", "codec", "color_range", "audio"];
        return new
        {
            name = q.Name,
            known = q.IsKnown,
            components = q.Components.Select(c => new
            { kind = kinds[(int)c.Kind], rank = c.Rank, name = c.Name, modifier = c.Modifier }),
            remaining = q.RemainingText
        };
    }
    private static object? SeriesView(SeriesIdentity? s) => s is null ? null : new
    {
        identifiedBy = s.IdentifiedBy switch
        {
            SeriesIdentification.Episode => "ep",
            SeriesIdentification.Date => "date",
            SeriesIdentification.Sequence => "sequence",
            SeriesIdentification.CustomId => "id",
            _ => "auto"
        },
        idType = s.IdType,
        season = s.Season,
        episode = s.Episode,
        date = s.EpisodeDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        sequence = s.Sequence,
        specialId = s.SpecialId,
        episodes = s.Episodes,
        seasonPack = s.SeasonPack,
        special = s.Special,
        properCount = s.ProperCount,
        group = s.Group,
        strictName = s.StrictName,
        quality = QualityView(s.Quality),
        packIdentifier = s.PackIdentifier
    };
    private static string MetadataDigest(RssEntry entry) => Hash("M" + string.Concat(entry.Fields.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => Hash("S" + p.Key) + ValueDigest(p.Value))));
    private static string ValueDigest(RssValue value) => value.Kind switch
    {
        RssValueKind.String => Hash("S" + value.Text),
        RssValueKind.Integer => Hash("I" + value.Integer!.Value.ToString(CultureInfo.InvariantCulture)),
        RssValueKind.Timestamp => Hash("T" + value.Timestamp!.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)),
        _ => Hash("L" + string.Concat(value.Strings.Select(v => Hash("S" + v))))
    };
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
