using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>A release that cannot be evaluated concerns itself, and what a confirmation authorizes is said.</summary>
    public sealed partial class ContentFallbackTests
    {
        private const string Next = "Show.S01E02.720p.HDTV.x264-AAA";
        private const string OtherShow = "Other.S01E01.720p.HDTV.x264-AAA";

        public static TheoryData<string, string> NotEvaluated() => new()
        {
            { "Show.S01E03E04.720p.HDTV.x264-AAA", "series-multi-episode-unsupported" },
            { "Show.S01.Special.720p.HDTV.x264-AAA", "series-special-unsupported" },
            { "Show.2024.01.02.720p.HDTV.x264-AAA", "series-not-subscribed" },
            { "Show.S02.720p.HDTV.x264-AAA", "SeriesSeasonPackDisabled" },
            { "Show.S01E01.720p.HDTV.x264-é", "series-unidentified" },
        };

        private static async Task<JsonElement[]> Planned(Harness h, params string[] titles) =>
            (await h.Plan([.. titles.Select(title => (title, "magnet"))])).GetProperty("entries").EnumerateArray().ToArray();

        private static (string?, string?, string?) Verdict(JsonElement entry) => (entry.GetProperty("decision").GetString(),
            entry.GetProperty("status").GetString(), entry.GetProperty("reason").GetString());

        [Theory, MemberData(nameof(NotEvaluated))]
        public async Task HealthyReleasesDecideAsWhenAloneBeforeAndAfterOneThatIsNotEvaluated(string title, string reason)
        {
            await using var h = await Harness.Start(["Show", "Other"]);
            string[] healthy = [A, Next, OtherShow];
            var alone = new List<(string?, string?, string?)>();
            foreach (var release in healthy) alone.Add(Verdict(Assert.Single(await Planned(h, release))));
            Assert.All(alone, verdict => Assert.Equal("eligible", verdict.Item2));

            var before = await Planned(h, [title, .. healthy]);
            var after = await Planned(h, [.. healthy, title]);

            Assert.Equal(alone, before.Skip(1).Select(Verdict));
            Assert.Equal(alone, after.Take(3).Select(Verdict));
            Assert.Equal(reason, Verdict(before[0]).Item3);
            Assert.Equal(reason, Verdict(after[3]).Item3);
            Assert.NotEqual("eligible", Verdict(before[0]).Item2);

            var record = await h.Run([.. new[] { title }.Concat(healthy).Select(t => (t, "magnet"))]);
            Assert.Equal(healthy, h.Sent());
            Assert.NotEqual("submitted", record.GetProperty("entries")[0].GetProperty("status").GetString());
        }

        [Fact]
        public async Task ATaskWithNothingEvaluableSubmitsNothingAndSaysItIsPartial()
        {
            await using var h = await Harness.Start();

            var record = await h.Run(("Show.S01E03E04.720p.HDTV.x264-AAA", "magnet"), ("Show.S01.Special.720p.HDTV.x264-AAA", "magnet"));

            Assert.All(record.GetProperty("entries").EnumerateArray(), entry =>
            {
                Assert.Equal("blocked", entry.GetProperty("status").GetString());
                Assert.Equal("undecided", entry.GetProperty("decision").GetString());
            });
            Assert.Equal("partial", record.GetProperty("status").GetString());
            Assert.Empty(h.Daemon.Added);
            // Withheld, never failed: nothing is remembered against either.
            Assert.Empty(h.Rows("SELECT * FROM submission_reservations"));
        }

        [Fact]
        public async Task DuplicateEntriesStayThemselvesAndNameTheFirstOne()
        {
            await using var h = await Harness.Start();
            h.Feed.Entries = [(A, "magnet"), (A, "magnet")];

            var simulation = await h.Post("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            var entries = simulation.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(["E1", "E2"], entries.Select(e => e.GetProperty("id").GetString()));
            Assert.Equal(["accepted", "rejected"], entries.Select(e => e.GetProperty("decision").GetString()));
            Assert.DoesNotContain("feed:duplicate-of:E1", entries[0].GetProperty("trace").EnumerateArray().Select(t => t.GetString()));
            Assert.Contains("feed:duplicate-of:E1", entries[1].GetProperty("trace").EnumerateArray().Select(t => t.GetString()));

            var record = await h.Confirm(await h.Post("/api/execution/plan", new { task = "fixture_task" }));
            Assert.Equal([("submitted", "transmission-confirmed"), ("filtered-out", "SeriesLowerCandidate")], Statuses(record));
            Assert.Contains("feed:duplicate-of:E1", record.GetProperty("entries")[1].GetProperty("provenance").EnumerateArray().Select(t => t.GetString()));
            Assert.Single(h.Daemon.Added);
        }

        [Fact]
        public async Task AFailedDownloadOfADuplicateIsNotFetchedAgainByAnotherEpisodesFallback()
        {
            await using var h = await Harness.Start();

            await h.Run((A, "missing"), (A, "missing"), (Next, "exe"), ("Show.S01E02.720p.HDTV.x264-BBB", "mkv"));

            Assert.Equal([A, Next, "Show.S01E02.720p.HDTV.x264-BBB"], h.Acquirer.Fetched);
            Assert.Single(h.Daemon.Added);
        }

        [Fact]
        public async Task AnInvalidConfigurationAndAnExhaustedLimitStillStopTheWholeRun()
        {
            await using var h = await Harness.Start();
            var tooMany = Enumerable.Range(1, FlexGet.Rss.RssLimits.FeedEntries + 1).Select(i => ($"Show.S01E{i:00}.720p.HDTV.x264-AAA", "magnet")).ToArray();
            h.Feed.Entries = tooMany;
            using var limit = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            Assert.Equal(413, (int)limit.StatusCode);

            File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("series: [", "series: [{Broken: {unknown_option: 1}}, "));
            h.Feed.Entries = [(A, "magnet")];
            using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            if (response.IsSuccessStatusCode)
            {
                var entry = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")[0];
                Assert.Equal("blocked", entry.GetProperty("status").GetString());
            }
            Assert.Empty(h.Daemon.Added);
        }

        [Fact]
        public async Task ACancelledPlanEvaluatesNothing()
        {
            await using var h = await Harness.Start();
            h.Feed.Entries = [("Show.S01E03E04.720p.HDTV.x264-AAA", "magnet"), (A, "magnet")];
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var coordinator = h.Factory.Services.GetRequiredService<ITaskExecutionCoordinator>();

            var owner = await h.Owner();

            Assert.ThrowsAny<OperationCanceledException>(() => coordinator.Plan(owner, "fixture_task", null, cancel.Token));
        }

        private static (string?, string?, string?)[] Fallbacks(JsonElement record) => record.GetProperty("entries").EnumerateArray()
            .Select(entry => (entry.GetProperty("status").GetString(),
                entry.TryGetProperty("fallback", out var mark) ? mark.GetString() : null,
                entry.TryGetProperty("fallbackFor", out var of) ? of.GetString() : null)).ToArray();

        [Fact]
        public async Task ThePlanSaysWhatAConfirmationAlsoAuthorizesAndTheReceiptWhatWasUsed()
        {
            await using var h = await Harness.Start(["Show", "Other"]);
            (string, string)[] feed = [(A, "exe"), (B, "mkv"), (Show + "CCC", "mkv"), (OtherShow, "mkv"), (Show + "DVD.SDTV", "mkv")];

            var plan = await h.Plan(feed);

            Assert.Equal(5, plan.GetProperty("contentFallback").GetProperty("maxRounds").GetInt32());
            Assert.Equal([("eligible", null, null), ("filtered-out", "candidate", "E1"), ("filtered-out", "candidate", "E1"),
                ("eligible", null, null)], Fallbacks(plan).Take(4));

            // The feed has moved on: only what the plan captured is considered.
            h.Feed.Entries = [("Show.S01E01.1080p.HDTV.x264-NEW", "mkv")];
            var record = await h.Confirm(plan);

            Assert.Equal([("filtered-out", null, null), ("submitted", "attempted", "E1"), ("filtered-out", "candidate", "E1"),
                ("submitted", null, null)], Fallbacks(record).Take(4));
            Assert.Equal([OtherShow, B], h.Sent().Order(StringComparer.Ordinal));
            Assert.DoesNotContain(h.Acquirer.Fetched, title => title.EndsWith("NEW"));
            // The stored receipt says the same.
            var stored = h.History.Receipt(await h.Owner(), record.GetProperty("id").GetString()!)!;
            Assert.Equal("attempted", stored.Entries[1].Fallback);
            Assert.Equal(5, stored.ContentFallback!.MaxRounds);
        }

        [Fact]
        public async Task ATaskWithoutAContentFilterAuthorizesNoOtherRelease()
        {
            await using var h = await Harness.Start(filter: null);

            var plan = await h.Plan((A, "magnet"), (B, "magnet"));

            Assert.False(plan.TryGetProperty("contentFallback", out _));
            Assert.All(plan.GetProperty("entries").EnumerateArray(), entry => Assert.False(entry.TryGetProperty("fallback", out _)));
        }
    }
}
