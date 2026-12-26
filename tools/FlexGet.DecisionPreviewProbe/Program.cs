using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.DecisionPreview;
internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            using var reader = new StreamReader(Console.OpenStandardInput()); var buffer = new char[2_097_153];
            var count = reader.ReadBlock(buffer, 0, buffer.Length); if (count > 2_097_152) throw new InvalidDataException();
            var fixtures = JsonSerializer.Deserialize<JsonElement[]>(new string(buffer, 0, count))!;
            if (fixtures.Length > 512) throw new InvalidDataException();
            var results = fixtures.Select(fixture =>
            {
                var yaml = fixture.GetProperty("yaml").GetString()!;
                var input = fixture.TryGetProperty("feedBase64", out var bytes) ? new CapturedInput(feed: Convert.FromBase64String(bytes.GetString()!))
                    : PreviewInputJson.ReadInput(fixture.GetProperty("input").GetRawText());
                var taskId = fixture.TryGetProperty("taskId", out var task) ? task.GetString()! : "T1";
                var request = new DecisionPreviewRequest(taskId, input, PreviewInputJson.ReadState(fixture.GetProperty("state").GetRawText()),
                    PreviewInputJson.Clock(fixture.GetProperty("clock").GetString()!), fixture.GetProperty("order").GetString(), fixture.TryGetProperty("preferBestSeriesRelease", out var best) && best.GetBoolean());
                return new { report = DecisionPreviewEngine.Preview(yaml, request), normalization = fixture.TryGetProperty("reportOnly", out var reportOnly) && reportOnly.GetBoolean() ? null : DecisionPreviewEngine.Normalization(yaml, request) };
            });
            Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } }));
        }
        catch { Console.Error.WriteLine("Offline decision reference probe failed."); return 1; }
        return 0;
    }
}
