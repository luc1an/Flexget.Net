using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Series;
using Microsoft.Extensions.Configuration;
internal static class Program
{
    public static void Main(string[] args)
    {

        // Offline verification only: no API host, bootstrap, worker, plugins or execution.
        var input = JsonSerializer.Deserialize<ProbeInput>(Console.In.ReadToEnd())!;
        var before = SHA256.HashData(File.ReadAllBytes(input.Database));
        var reader = new SeriesReader(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["FLEXGET_LEGACY_DB"] = input.Database }).Build());
        var results = new List<object>();
        foreach (var filter in new[] { "configured", "unconfigured", "all" })
        {
            for (var index = 0; index < input.Queries.Length; index++)
            {
                var first = reader.List(filter, input.Queries[index], perPage: 100);
                var items = first.Items.ToList();
                for (var page = 2; (page - 1L) * 100 < first.Total; page++)
                    items.AddRange(reader.List(filter, input.Queries[index], page, 100).Items);
                if (items.Count != first.Total || items.Select(item => item.Id).Distinct().Count() != items.Count)
                    throw new InvalidOperationException("Series pagination verification failed.");
                if (filter == "all" && input.Queries[index] is null)
                    foreach (var item in items)
                    {
                        var detail = reader.Get((long)item.Id);
                        if (detail is null || detail.Name != item.Name || !detail.AlternateNames.SequenceEqual(item.AlternateNames) || !detail.InTasks.SequenceEqual(item.InTasks))
                            throw new InvalidOperationException("Series detail consistency verification failed.");
                    }
                var ids = string.Join(",", items.Select(item => item.Id).Order());
                results.Add(new
                {
                    filter,
                    queryIndex = index,
                    total = first.Total,
                    idsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ids))).ToLowerInvariant()
                });
            }
        }
        if (!before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(input.Database))))
            throw new InvalidOperationException("Copied fixture changed during verification.");
        Console.WriteLine(JsonSerializer.Serialize(results));
    }
}

internal sealed record ProbeInput(string Database, string?[] Queries);
