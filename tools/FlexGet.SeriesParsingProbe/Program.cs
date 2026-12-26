using System.Text.Json;
using FlexGet.SeriesParsing;
internal static class Program
{
    public static void Main(string[] args)
    {

        try
        {
            using var input = Console.OpenStandardInput(); using var buffer = new MemoryStream(); var chunk = new byte[8192]; int read;
            while ((read = input.Read(chunk)) != 0)
            { if (buffer.Length + read > 2097152) throw new InvalidDataException(); buffer.Write(chunk, 0, read); }
            var cases = JsonSerializer.Deserialize<JsonElement[]>(buffer.ToArray(), new JsonSerializerOptions { MaxDepth = 32 }) ?? throw new InvalidDataException();
            if (cases.Length > 1024) throw new InvalidDataException();
            Console.WriteLine(JsonSerializer.Serialize(cases.Select(SeriesParsingProbe.Evaluate).ToArray()));
        }
        catch { Console.Error.WriteLine("Invalid synthetic series probe input"); Environment.ExitCode = 1; }
    }
}

public static class SeriesParsingProbe
{
    public static string Mode(SeriesIdentification mode) => mode switch
    { SeriesIdentification.Episode => "ep", SeriesIdentification.Date => "date", SeriesIdentification.Sequence => "sequence", SeriesIdentification.CustomId => "id", _ => "auto" };
    public static object Evaluate(JsonElement item)
    {
        foreach (var property in item.EnumerateObject())
            if (property.Name is not ("id" or "title" or "name" or "options" or "expected")) throw new InvalidDataException();
        var options = item.TryGetProperty("options", out var o) ? o : JsonSerializer.SerializeToElement(new { });
        foreach (var p in options.EnumerateObject())
            if (p.Name is not ("identified_by" or "strict_name" or "alternate_names" or "allow_groups" or "allow_seasonless" or "date_dayfirst" or "date_yearfirst" or "special_ids" or "prefer_specials" or "assume_special" or "reference_date"))
                throw new InvalidDataException();
        bool Bool(string key, bool fallback = false) => options.TryGetProperty(key, out var v) ? v.GetBoolean() : fallback;
        bool? NullableBool(string key) => options.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetBoolean() : null;
        string[]? Strings(string key) => options.TryGetProperty(key, out var v) ? v.EnumerateArray().Select(x => x.GetString()!).ToArray() : null;
        var mode = options.TryGetProperty("identified_by", out var m) ? m.GetString() switch
        {
            "ep" => SeriesIdentification.Episode,
            "date" => SeriesIdentification.Date,
            "sequence" => SeriesIdentification.Sequence,
            "id" => SeriesIdentification.CustomId,
            "auto" => SeriesIdentification.Auto,
            _ => throw new InvalidDataException()
        } : SeriesIdentification.Auto;
        var result = OfflineSeriesParser.Parse(item.GetProperty("title").GetString(), item.TryGetProperty("name", out var n) ? n.GetString() : null,
            new(mode, Strings("alternate_names"), Bool("strict_name"), Strings("allow_groups"), Bool("allow_seasonless", true),
                NullableBool("date_dayfirst"), NullableBool("date_yearfirst"), Strings("special_ids"), Bool("prefer_specials"), Bool("assume_special"),
                options.TryGetProperty("reference_date", out var r) ? DateOnly.ParseExact(r.GetString()!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null));
        if (result.Value is not { } value) return new { status = result.Status.ToString(), value = (object?)null };
        string[] kinds = ["resolution", "source", "codec", "color_range", "audio"];
        return new
        {
            status = result.Status.ToString(),
            value = new
            {
                name = value.Name,
                identifiedBy = Mode(value.IdentifiedBy),
                idType = value.IdType,
                season = value.Season,
                episode = value.Episode,
                date = value.EpisodeDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                sequence = value.Sequence,
                specialId = value.SpecialId,
                episodes = value.Episodes,
                seasonPack = value.SeasonPack,
                special = value.Special,
                properCount = value.ProperCount,
                group = value.Group,
                strictName = value.StrictName,
                quality = new
                {
                    name = value.Quality.Name,
                    known = value.Quality.IsKnown,
                    components = value.Quality.Components.Select(c => new { kind = kinds[(int)c.Kind], rank = c.Rank, name = c.Name, modifier = c.Modifier }),
                    remaining = value.Quality.RemainingText
                },
                identifiers = value.Identifiers,
                packIdentifier = value.PackIdentifier
            }
        };
    }
}
