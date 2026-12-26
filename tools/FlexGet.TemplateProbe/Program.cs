using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.TemplateCompiler;
internal static class Program
{
    public static void Main(string[] args)
    {

        // Offline synthetic fixtures only; no hosts, plugins or runtime services.
        try
        {
            using var input = Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = input.Read(chunk)) != 0)
            {
                if (buffer.Length + read > 1_048_576) throw new InvalidDataException();
                buffer.Write(chunk, 0, read);
            }
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                MaxDepth = 32,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectRequiredConstructorParameters = true
            };
            var cases = JsonSerializer.Deserialize<ProbeCase[]>(buffer.ToArray(), options) ?? throw new InvalidDataException();
            if (cases.Length > 256) throw new InvalidDataException();
            var results = cases.Select(fixture =>
            {
                var result = OfflineTemplateCompiler.Compile(fixture.Yaml, fixture.Task, fixture.Filter);
                var repeated = OfflineTemplateCompiler.Compile(fixture.Yaml, fixture.Task, fixture.Filter);
                if (result.Configuration?.Digest() != repeated.Configuration?.Digest() || result.Status != repeated.Status ||
                    result.Diagnostic != repeated.Diagnostic || !result.Provenance.SequenceEqual(repeated.Provenance))
                    throw new InvalidDataException();
                return new
                {
                    status = result.Status.ToString(),
                    diagnostic = result.Diagnostic.ToString(),
                    digest = result.Configuration?.Digest(),
                    appliedTemplates = result.AppliedTemplates,
                    provenance = result.Provenance.Select(item => new { item.Sequence, kind = item.Kind.ToString(), item.TemplateId })
                };
            }).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(results, options));
        }
        catch
        {
            Console.Error.WriteLine("Invalid or unsupported synthetic template probe input");
            Environment.ExitCode = 1;
        }
    }
}

internal sealed record ProbeCase(string Yaml, string Task, string? Filter = null);
