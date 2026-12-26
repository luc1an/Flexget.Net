using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Rss;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Larger feeds, unusable items, Unicode torrent names and what readiness claims.</summary>
    public sealed partial class ContentFallbackTests
    {
        private static string Rss(IEnumerable<string> items) =>
            "<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(items) + "</channel></rss>";
        private static string Element(string title, string? url = null, string description = "") =>
            $"<item><title>{title}</title><link>{url ?? Url(title, "magnet")}</link><description>{description}</description></item>";

        /// <summary>Lets the acquirer know the titles of a feed served as written.</summary>
        private static void Serve(Harness h, params string[] titles) => h.Feed.Entries = [.. titles.Select(title => (title, "magnet"))];

        private static async Task<JsonElement[]> Simulate(Harness h) => (await h.Post("/api/simulation/run",
            new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true, showTitles = true })).GetProperty("entries").EnumerateArray().ToArray();

        private static (string?, string?, string?) Reported(JsonElement entry) => (entry.GetProperty("title").GetString(),
            entry.GetProperty("decision").GetString(), entry.GetProperty("reason").GetString());

        [Theory]
        [InlineData(100)]
        [InlineData(101)]
        [InlineData(250)]
        [InlineData(500)]
        public async Task AFullFeedIsEvaluatedPlannedAndExecuted(int items)
        {
            await using var h = await Harness.Start(filter: "{require: ['*.mkv']}", seen: true);
            // Many releases of few episodes, with the long descriptions a tracker sends.
            var titles = Enumerable.Range(0, items).Select(i => $"Show.S01E{1 + i % 3:00}.720p.HDTV.x264-G{i:000}").ToArray();
            Serve(h, titles);
            h.Feed.Xml = Rss(titles.Select(title => Element(title, description: new string('d', 2000))));

            var simulated = await Simulate(h);
            var record = await h.Confirm(await h.Post("/api/execution/plan", new { task = "fixture_task" }));

            Assert.Equal(items, simulated.Length);
            Assert.Equal(3, simulated.Count(e => e.GetProperty("decision").GetString() == "accepted"));
            Assert.Equal(items, record.GetProperty("entries").GetArrayLength());
            Assert.Equal(titles.Take(3), h.Sent());
        }

        [Fact]
        public async Task UnusableItemsChangeNothingAboutTheOthers()
        {
            await using var h = await Harness.Start(filter: "{require: ['*.mkv']}", seen: true);
            Serve(h, A, B, Next);
            string[] healthy = [Element(A), Element(B), Element(Next), Element(A)];
            h.Feed.Xml = Rss(healthy);
            var alone = (await Simulate(h)).Select(Reported).ToArray();

            h.Feed.Xml = Rss(["<item><title>Show.S01E03.720p</title></item>", healthy[0], "<item><link>https://fixture.invalid/x</link></item>",
                healthy[1], healthy[2], Element("Show.S01E04.720p." + new string('x', 1100), "https://fixture.invalid/long"), healthy[3]]);
            var mixed = await Simulate(h);

            Assert.Equal(["E1", "E2", "E3", "E4", "E5", "E6", "E7"], mixed.Select(e => e.GetProperty("id").GetString()));
            Assert.Equal(alone, new[] { 1, 3, 4, 6 }.Select(i => Reported(mixed[i])));
            Assert.Equal(["entry-url-missing", "entry-title-missing", "entry-field-too-long"],
                new[] { 0, 2, 5 }.Select(i => mixed[i].GetProperty("reason").GetString()));
            // The duplicate is still told apart by the position it really has.
            Assert.Contains("feed:duplicate-of:E2", mixed[6].GetProperty("trace").EnumerateArray().Select(t => t.GetString()));

            var record = await h.Confirm(await h.Post("/api/execution/plan", new { task = "fixture_task" }));

            Assert.Equal([A, Next], h.Sent());
            Assert.Equal("partial", record.GetProperty("status").GetString());
            Assert.All(new[] { 0, 2, 5 }, i => Assert.Equal("blocked", Statuses(record)[i].Item1));
            Assert.DoesNotContain("https://fixture.invalid/long", h.Acquirer.Fetched);
            // Observed releases keep the positions of their entries.
            Assert.Equal(["E2", "E4", "E5", "E7"], h.Rows("SELECT entry_id FROM release_observations ORDER BY sequence"));
        }

        [Fact]
        public async Task MoreItemsThanTheBoundRefuseTheWholeRun()
        {
            await using var h = await Harness.Start();
            h.Feed.Xml = Rss(Enumerable.Range(0, RssLimits.FeedEntries + 1).Select(i => Element($"Show.S01E01.720p.HDTV.x264-G{i:000}")));

            using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });

            Assert.Equal(413, (int)response.StatusCode);
            Assert.Empty(h.Daemon.Added);
        }

        /// <summary>The notification contract holds an entry as far down as a feed goes.</summary>
        [Fact]
        public async Task AReleaseBeyondTheFirstHundredIsSubmittedAndNotified()
        {
            await using var h = await Harness.Start(filter: "{require: ['*.mkv']}");
            File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true}}",
                "transmission: true, notify: {entries: {via: [{email: {to: 'someone@example.com', smtp_host: '127.0.0.1', smtp_port: 1}}]}}}}"));
            var feed = Enumerable.Range(0, 149).Select(i => ($"Unrelated.{i:000}.S01E01.720p", "magnet")).Append((A, "magnet")).ToArray();

            var record = await h.Run(feed);

            Assert.Equal("submitted", Statuses(record)[149].Item1);
            var notification = Assert.Single(record.GetProperty("notifications").EnumerateArray());
            Assert.Equal("E150", notification.GetProperty("entryId").GetString());
            Assert.NotEqual("interrupted", notification.GetProperty("status").GetString());
        }

        private static JsonElement[] NameCases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "torrent-name-cases.json")));
            return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        public static TheoryData<string> TorrentNames() => new(NameCases().Select(item => item.GetProperty("name").GetString()!).ToArray());

        private static byte[] Bencode(object value)
        {
            var output = new MemoryStream();
            void Write(object item)
            {
                void Raw(string text) => output.Write(Encoding.ASCII.GetBytes(text));
                switch (item)
                {
                    case byte[] bytes: Raw(bytes.Length + ":"); output.Write(bytes); break;
                    case string text: Write(Encoding.UTF8.GetBytes(text)); break;
                    case int number: Raw($"i{number}e"); break;
                    case SortedDictionary<string, object> map:
                        Raw("d"); foreach (var pair in map) { Write(pair.Key); Write(pair.Value); } Raw("e"); break;
                    case IEnumerable<object> list: Raw("l"); foreach (var element in list) Write(element); Raw("e"); break;
                }
            }
            Write(value);
            return output.ToArray();
        }

        private static SortedDictionary<string, object> Map(params (string, object)[] pairs)
        {
            var map = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var (key, value) in pairs) map[key] = value;
            return map;
        }

        private static object Name(JsonElement value) => value.ValueKind == JsonValueKind.Object
            ? Convert.FromHexString(value.GetProperty("hex").GetString()!) : value.GetString()!;

        /// <summary>The names of pinned FlexGet's torrent-names scenarios, through the decoder and the filter.</summary>
        [Theory, MemberData(nameof(TorrentNames))]
        public void ATorrentNameIsFilteredAsInPinnedFlexGet(string name)
        {
            var item = NameCases().Single(c => c.GetProperty("name").GetString() == name);
            var info = item.GetProperty("info");
            var data = Map(("piece length", 16384), ("pieces", new byte[20]), ("name", Name(info.GetProperty("name"))));
            if (info.TryGetProperty("name.utf-8", out var preferred)) data["name.utf-8"] = preferred.GetString()!;
            if (info.TryGetProperty("files", out var files))
                data["files"] = files.EnumerateArray().Select(path => (object)Map(("length", 1), ("path", path.EnumerateArray().Select(Name).ToList()))).ToList();
            else data["length"] = 1;
            var bytes = Bencode(Map(("info", data)));
            var original = bytes.ToArray();

            bool accepted;
            try
            {
                var payload = TorrentMetainfo.Parse(bytes);
                // The metainfo is sent as it came, and its hash is of its own bytes.
                Assert.Equal(original, payload.Metainfo);
                Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(original.AsSpan(7, original.Length - 8))), payload.Hash);
                var require = JsonSerializer.Serialize(item.GetProperty("require"));
                var rules = OfflineRuleCompiler.Compile("tasks:\n  fixture:\n    fixture_data: {\"profile\":\"offline-pipeline-v1\",\"content\":{\"require\":" + require + "}}", "fixture").Configuration!;
                var entry = new RssEntry[] { OfflineRssParser.Parse(Encoding.UTF8.GetBytes(Rss([Element("t", "https://fixture.invalid/t")]))).Entries[0] };
                var result = OfflineTaskPipeline.Run([new("f", Entries: [new("e", entry[0], FlexGet.Core.Execution.EntryState.Accepted, ContentFiles: payload.Files)])],
                    rules, new(2026, 11, 28));
                accepted = result.Entries[0].State == FlexGet.Core.Execution.EntryState.Accepted;
            }
            catch (ExecutionProblem problem)
            {
                Assert.Equal("torrent-filename-encoding-invalid", problem.Message);
                accepted = false;
            }

            var expected = item.TryGetProperty("dotnet", out var different) ? different.GetProperty("accepted") : item.GetProperty("python");
            Assert.Equal(expected.GetBoolean(), accepted);
        }

        [Theory]
        [InlineData("..")]
        [InlineData("a/b")]
        [InlineData("a\\b")]
        public void AUnicodeNameBesideItDoesNotExcuseAPathThatEscapes(string part)
        {
            var info = Map(("piece length", 16384), ("pieces", new byte[20]), ("name", "n"),
                ("files", new List<object> { Map(("length", 1), ("path", new List<object> { part }), ("path.utf-8", new List<object> { "ok.mkv" })) }));
            var escaping = Map(("piece length", 16384), ("pieces", new byte[20]), ("length", 1), ("name", part), ("name.utf-8", "ok.mkv"));

            foreach (var data in new[] { info, escaping })
                Assert.Equal("torrent-metainfo-invalid", Assert.Throws<ExecutionProblem>(() => TorrentMetainfo.Parse(Bencode(Map(("info", data))))).Message);
        }

        [Fact]
        public async Task AReleaseWithRomanianFileNamesIsDownloadedAndAWrongOneSetAside()
        {
            await using var h = await Harness.Start();

            // The harness torrent holds one file named by title and kind.
            var record = await h.Run((Show + "AAA", "Știință Țară.exe"), (Show + "BBB", "Împărăție 第一話.mkv"));

            Assert.Equal(["filtered-out", "submitted"], Statuses(record).Select(s => s.Item1));
        }

        private static async Task<JsonElement> Readiness(Harness h) => (await h.Client.GetFromJsonAsync<JsonElement>("/api/management/readiness"))
            .GetProperty("tasks")[0];

        [Fact]
        public async Task ReadinessSeparatesWhatItKnowsAndNeverSaysAFeedWillSucceed()
        {
            await using var h = await Harness.Start(["Show", "Broken"]);
            var healthy = (await Readiness(h)).GetProperty("assessment");
            Assert.Equal("runtime-validation-required", healthy.GetProperty("overall").GetString());
            Assert.Equal(("supported", "configured", "enabled", "available"), (healthy.GetProperty("configuration").GetString(),
                healthy.GetProperty("dependencies").GetString(), healthy.GetProperty("execution").GetString(), healthy.GetProperty("history").GetString()));
            Assert.Contains("torrent-contents-checked-only-during-execution", healthy.GetProperty("limitations").EnumerateArray().Select(v => v.GetString()));

            Sql(h, SeasonPack + Twice);
            var task = await Readiness(h);
            var partial = task.GetProperty("assessment");

            // The states scheduling gates on are as before.
            Assert.Equal("ready", task.GetProperty("execution").GetProperty("state").GetString());
            Assert.Equal(("limited", "partial"), (partial.GetProperty("overall").GetString(), partial.GetProperty("history").GetString()));
            var series = partial.GetProperty("series");
            Assert.Equal((2, 1, 1, true), (series.GetProperty("configured").GetInt32(), series.GetProperty("usable").GetInt32(),
                series.GetProperty("withheld").GetInt32(), series.GetProperty("repeatedDownloads").GetBoolean()));
            Assert.Contains("repeated-download-history-may-withhold-every-submission", partial.GetProperty("limitations").EnumerateArray().Select(v => v.GetString()));

            File.WriteAllText(h.Fixture.DatabasePath, new string('x', 4096));
            var broken = (await Readiness(h)).GetProperty("assessment");
            Assert.Equal(("blocked", "unavailable"), (broken.GetProperty("overall").GetString(), broken.GetProperty("history").GetString()));
            Assert.Empty(h.Daemon.Added);
        }
    }
}
