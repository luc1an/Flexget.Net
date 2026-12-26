using System.Text.Json;
using FlexGet.ConfigurationPreview;
internal static class Program
{
    public static int Main(string[] args)
    {
        // Synthetic reference fixtures only. This friend probe is never shipped in production.
        try
        {
            using var reader = new StreamReader(Console.OpenStandardInput());
            var chars = new char[1_048_577];
            var length = reader.ReadBlock(chars, 0, chars.Length);
            if (length > 1_048_576) throw new InvalidDataException();
            var cases = JsonSerializer.Deserialize<Fixture[]>(new string(chars, 0, length), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            if (cases.Length > 256) throw new InvalidDataException();
            var results = cases.Select(fixture =>
            {
                var result = TaskPreviewReader.Compare(fixture.Yaml, fixture.Task);
                return new
                {
                    status = result.Status.ToString(),
                    diagnostic = result.Diagnostic.ToString(),
                    digest = result.Configuration?.Digest(),
                    appliedTemplates = result.AppliedTemplates
                };
            });
            Console.WriteLine(JsonSerializer.Serialize(results));
        }
        catch { Console.Error.WriteLine("Offline reference probe failed."); return 1; }
        return 0;
    }
}
internal sealed record Fixture(string Yaml, string Task);
