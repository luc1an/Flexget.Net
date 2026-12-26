using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Rss;
internal static class Program
{
    public static void Main(string[] args)
    {

        try
        {
            using var input = Console.OpenStandardInput(); using var buffer = new MemoryStream(); var chunk = new byte[8192]; int read;
            while ((read = input.Read(chunk)) != 0)
            { if (buffer.Length + read > 2_097_152) throw new InvalidDataException(); buffer.Write(chunk, 0, read); }
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };
            var cases = JsonSerializer.Deserialize<ProbeCase[]>(buffer.ToArray(), options) ?? throw new InvalidDataException();
            if (cases.Length > 256) throw new InvalidDataException();
            var results = cases.Select(item =>
            {
                var bytes = Convert.FromBase64String(item.Base64);
                var result = OfflineRssParser.Parse(bytes, item.Options); var repeated = OfflineRssParser.Parse(bytes, item.Options);
                var digest = ResultDigest(result);
                if (digest != ResultDigest(repeated) || result.Status != repeated.Status || !result.Diagnostics.SequenceEqual(repeated.Diagnostics))
                    throw new InvalidDataException();
                return new
                {
                    status = result.Status.ToString(),
                    digest,
                    count = result.Entries.Count,
                    diagnostics = result.Diagnostics.Select(d => new { code = d.Code.ToString(), d.Item })
                };
            }).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(results, options));
        }
        catch { Console.Error.WriteLine("Invalid synthetic RSS probe input"); Environment.ExitCode = 1; }

        static string ResultDigest(RssResult result) => Hash("L" + string.Concat(result.Entries.Select(entry =>
            Hash("M" + string.Concat(entry.Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => Hash("S" + pair.Key) + ValueDigest(pair.Value)))))));
        static string ValueDigest(RssValue value) => value.Kind switch
        {
            RssValueKind.String => Hash("S" + value.Text),
            RssValueKind.Integer => Hash("I" + value.Integer!.Value.ToString(CultureInfo.InvariantCulture)),
            RssValueKind.Timestamp => Hash("T" + value.Timestamp!.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)),
            _ => Hash("L" + string.Concat(value.Strings.Select(text => Hash("S" + text))))
        };
        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
internal sealed record ProbeCase(string Base64, RssOptions? Options = null);
