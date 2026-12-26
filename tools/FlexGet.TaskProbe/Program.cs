using System.Text.Json;
using FlexGet.Api.Configuration;
using Microsoft.Extensions.Configuration;
internal static class Program
{
    public static void Main(string[] args)
    {

        // Offline metadata projection only. Never start a host, worker or plugin.
        var paths = JsonSerializer.Deserialize<string[]>(Console.In.ReadToEnd())!;
        var results = new List<object>();
        foreach (var path in paths)
        {
            var reader = new ConfiguredTaskReader(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["FLEXGET_CONFIG_PATH"] = path }).Build());
            try { results.Add(new { status = "ok", tasks = reader.Read() }); }
            catch (InvalidDataException) { results.Add(new { status = "invalid" }); }
            catch (IOException) { results.Add(new { status = "unavailable" }); }
            catch (UnauthorizedAccessException) { results.Add(new { status = "unavailable" }); }
        }
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
