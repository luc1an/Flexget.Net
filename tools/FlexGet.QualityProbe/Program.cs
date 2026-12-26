using System.Text.Json;
using FlexGet.Quality;
internal static class Program
{
    public static void Main(string[] args)
    {

        try
        {
            using var input = Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            var chunk = new byte[8192]; int read;
            while ((read = input.Read(chunk)) != 0)
            {
                if (buffer.Length + read > 2097152) throw new InvalidDataException();
                buffer.Write(chunk, 0, read);
            }
            var cases = JsonSerializer.Deserialize<JsonElement[]>(buffer.ToArray(), new JsonSerializerOptions { MaxDepth = 32 })
                ?? throw new InvalidDataException();
            if (cases.Length > 1024) throw new InvalidDataException();
            var results = cases.Select(QualityProbe.Evaluate).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(results));
        }
        catch { Console.Error.WriteLine("Invalid synthetic quality probe input"); Environment.ExitCode = 1; }
    }
}

public static class QualityProbe
{
    private static readonly string[] Kinds = ["resolution", "source", "codec", "color_range", "audio"];
    public static object Evaluate(JsonElement fixture)
    {
        foreach (var property in fixture.EnumerateObject())
            if (property.Name is not ("id" or "op" or "text" or "other" or "titles" or "loose" or "expected"))
                throw new InvalidDataException();
        string op = fixture.GetProperty("op").GetString()!;
        if (op is not ("detect" or "describe" or "requirements" or "compare")) throw new InvalidDataException();
        string text = fixture.GetProperty("text").GetString()!;
        if (op == "requirements")
        {
            var result = OfflineQuality.ParseRequirements(text);
            if (result.Value is not { } req) return new { status = result.Status.ToString() };
            return new
            {
                status = "Success",
                requirements = req.Components.Select(c => new
                {
                    kind = Kinds[(int)c.Kind],
                    min = c.Minimum?.Name,
                    max = c.Maximum?.Name,
                    acceptable = c.Acceptable.Select(v => v.Name),
                    excluded = c.Excluded.Select(v => v.Name)
                }),
                canonical = req.Expression,
                matches = fixture.GetProperty("titles").EnumerateArray().Select(t => req.Allows(OfflineQuality.ParseTitle(t.GetString()).Value,
                    fixture.TryGetProperty("loose", out var loose) && loose.GetBoolean())).ToArray()
            };
        }
        var parsed = op == "describe" ? OfflineQuality.ParseDescription(text) : OfflineQuality.ParseTitle(text);
        if (parsed.Value is not { } value) return new { status = parsed.Status.ToString() };
        if (op == "compare")
        {
            var other = OfflineQuality.ParseTitle(fixture.GetProperty("other").GetString()).Value!;
            return new { status = "Success", comparison = Math.Sign(value.CompareTo(other)), equal = value.Equals(other), contains = value.Contains(other) };
        }
        return new
        {
            status = "Success",
            quality = new
            {
                name = value.Name,
                known = value.IsKnown,
                components = value.Components.Select(c => new { kind = Kinds[(int)c.Kind], rank = c.Rank, name = c.Name, modifier = c.Modifier }),
                remaining = value.RemainingText
            }
        };
    }
}
