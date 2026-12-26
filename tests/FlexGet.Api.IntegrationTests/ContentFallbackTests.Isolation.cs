using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// Duplicate entries, releases that are not evaluated beside ordinary ones, previously seen
    /// releases and new series, against what pinned FlexGet 3.22.6 did
    /// (Fixtures/isolation-cases.json, verified by release-identity-reference.py).
    /// </summary>
    public sealed partial class ContentFallbackTests
    {
        private static JsonElement[] IsolationCases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "isolation-cases.json")));
            return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        public static TheoryData<string> IsolationNames() => new(IsolationCases().Select(item => item.GetProperty("name").GetString()!).ToArray());

        private static Item[] Items(JsonElement run) => run.GetProperty("entries").EnumerateArray().Select(e =>
            new Item(e[0].GetString()!, e[1].GetString()!,
                e.GetArrayLength() > 2 ? e[2].GetString() : null, e.GetArrayLength() > 3 ? e[3].GetString() : null)).ToArray();

        private static bool Option(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.GetBoolean();

        [Theory, MemberData(nameof(IsolationNames))]
        public async Task TheSameReleasesAreSentAsPinnedFlexGetOrTheDifferenceIsStated(string name)
        {
            var item = IsolationCases().Single(c => c.GetProperty("name").GetString() == name);
            var filter = item.TryGetProperty("filter", out var rules)
                ? "{require: [" + string.Join(", ", Strings(rules.GetProperty("require")).Select(m => $"'{m}'")) + "]}" : null;
            await using var h = await Harness.Start(filter: filter, bare: Option(item, "bare"), seen: Option(item, "seen"));
            var expected = item.TryGetProperty("dotnet", out var different) ? different.GetProperty("runs") : item.GetProperty("python");
            var steps = item.GetProperty("runs").EnumerateArray().ToArray();
            if (different.ValueKind == JsonValueKind.Object) Assert.NotEmpty(different.GetProperty("reason").GetString()!);

            var observed = new List<(string[] Sent, string[] Fetched)>();
            for (var run = 0; run < steps.Length; run++)
            {
                h.Daemon.Mode = steps[run].TryGetProperty("output", out var output) ? output.GetString()! : "ok";
                var (added, fetched) = (h.Daemon.Added.Count, h.Acquirer.Fetched.Count);
                h.Feed.Items = Items(steps[run]);

                await h.Confirm(await h.Post("/api/execution/plan", new { task = "fixture_task" }));

                observed.Add((h.Daemon.Mode == "ok" ? h.Sent(added) : [], h.Acquirer.Fetched.Skip(fetched).ToArray()));
            }

            static string Text(IEnumerable<(string[] Sent, string[] Fetched)> runs) =>
                string.Join(" | ", runs.Select(r => "sent " + string.Join(',', r.Sent) + " fetched " + string.Join(',', r.Fetched)));
            Assert.Equal(Text(expected.EnumerateArray().Select(r => (Strings(r.GetProperty("sent")), Strings(r.GetProperty("fetched"))))),
                Text(observed));
        }
    }
}
