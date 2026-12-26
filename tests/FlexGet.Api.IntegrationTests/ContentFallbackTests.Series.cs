using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A series whose history cannot be used is withheld alone; what concerns every series still
    /// withholds everything. The library of the harness holds "Show" as series 1, "Broken" as
    /// series 2 and "Another Series" as series 3.
    /// </summary>
    public sealed partial class ContentFallbackTests
    {
        private const string Held = "Broken.S01E01.720p.HDTV.x264-AAA";
        private const string Twice =
            "INSERT INTO series_episodes VALUES(20,'S02E01',2,1,'ep',2);" +
            "INSERT INTO episode_releases VALUES(20,20,'720p hdtv h264',0,1,'x','2020');" +
            "INSERT INTO episode_releases VALUES(21,20,'720p hdtv h264',0,1,'y','2020');";
        private const string SeasonPack =
            "INSERT INTO series_seasons VALUES(1,'S01','ep',1,2);" +
            "INSERT INTO season_releases VALUES(1,1,'720p hdtv',0,1,'x','2020');";

        private static string Damage(string kind) => kind switch
        {
            "quality" => "INSERT INTO series_episodes VALUES(10,'S01E01',1,1,'ep',2); INSERT INTO episode_releases VALUES(10,10,x'00',0,1,'x','2020')",
            "proper-count" => "INSERT INTO series_episodes VALUES(10,'S01E01',1,1,'ep',2); INSERT INTO episode_releases VALUES(10,10,'720p hdtv h264','many',1,'x','2020')",
            "episode-numbers" => "INSERT INTO series_episodes VALUES(10,'S09E09',1,1,'ep',2)",
            "date-history" => "INSERT INTO series_episodes VALUES(10,'2020-01-01',NULL,NULL,'date',2)",
            "season-pack" => SeasonPack,
            "ambiguous-name" => "INSERT INTO series VALUES(50,'Broken','broken','ep',NULL)",
            "conflicting-alias" => "INSERT INTO series_alternate_names VALUES(5,'Broken','broken',3)",
            "missing-begin" => "UPDATE series SET begin_episode_id=999 WHERE id=2",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        public static TheoryData<string> Damaged() => new("quality", "proper-count", "episode-numbers", "date-history",
            "season-pack", "ambiguous-name", "conflicting-alias", "missing-begin");

        private static void Sql(Harness h, string sql)
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={h.Fixture.DatabasePath};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        [Theory, MemberData(nameof(Damaged))]
        public async Task AnUnusableSeriesHistoryWithholdsThatSeriesAlone(string damage)
        {
            (string, string)[] healthy = [(A, "magnet"), (Next, "magnet")];
            await using var alone = await Harness.Start();
            var expected = (await alone.Plan(healthy)).GetProperty("entries").EnumerateArray().Select(Verdict).ToArray();

            await using var h = await Harness.Start(["Show", "Broken"]);
            Sql(h, Damage(damage));
            (string, string)[] feed = [(Held, "magnet"), .. healthy];
            var plan = (await h.Plan(feed)).GetProperty("entries").EnumerateArray().ToArray();

            Assert.Equal(expected, plan.Skip(1).Select(Verdict));
            Assert.Equal(("undecided", "blocked"), (Verdict(plan[0]).Item1, Verdict(plan[0]).Item2));
            Assert.StartsWith("legacy-", Verdict(plan[0]).Item3);

            var simulation = await h.Post("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            Assert.Equal("partial", simulation.GetProperty("status").GetString());

            var record = await h.Run(feed);
            Assert.Equal([A, Next], h.Sent());
            Assert.Equal("partial", record.GetProperty("status").GetString());
            // Never submitted, and nothing remembered against it.
            Assert.Equal("blocked", Statuses(record)[0].Item1);
            Assert.Equal(2, h.Rows("SELECT * FROM submission_intents").Length);
        }

        [Fact]
        public async Task WithEverySeriesUnusableNothingIsSubmitted()
        {
            await using var h = await Harness.Start(["Show", "Broken"]);
            Sql(h, SeasonPack + "INSERT INTO series_episodes VALUES(10,'S09E09',1,1,'ep',1)");

            var record = await h.Run((A, "magnet"), (Held, "magnet"));

            Assert.All(Statuses(record), status => Assert.Equal("blocked", status.Item1));
            Assert.Equal("partial", record.GetProperty("status").GetString());
            Assert.Empty(h.Daemon.Added);
        }

        [Theory]
        [InlineData("not-a-database")]
        [InlineData("DROP TABLE episode_releases")]
        [InlineData("ALTER TABLE episode_releases RENAME COLUMN proper_count TO other")]
        [InlineData("DROP TABLE season_releases;" + "INSERT INTO series_seasons VALUES(1,'S01','ep',1,2)")]
        [InlineData("INSERT INTO episode_releases VALUES(30,999,'720p hdtv h264',0,1,'x','2020')")]
        [InlineData("seen:DROP TABLE seen_field")]
        [InlineData("retry:DROP TABLE failed")]
        public async Task WhatConcernsEverySeriesStillWithholdsAll(string damage)
        {
            await using var h = await Harness.Start(["Show", "Broken"], seen: damage.StartsWith("seen:"));
            if (damage.StartsWith("retry:"))
                File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("retry_failed: false", "retry_failed: true"));
            if (damage == "not-a-database") File.WriteAllText(h.Fixture.DatabasePath, new string('x', 4096));
            else Sql(h, damage[(damage.IndexOf(':') + 1)..]);
            h.Feed.Entries = [(A, "magnet"), (Held, "magnet")];

            using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });

            if (response.IsSuccessStatusCode)
            {
                var plan = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
                Assert.All(Statuses(plan), status => Assert.NotEqual("eligible", status.Item1));
                await h.Confirm(plan);
            }
            Assert.Empty(h.Daemon.Added);
        }

        [Fact]
        public async Task ASourceChangedAfterThePlanSubmitsNothing()
        {
            await using var h = await Harness.Start(["Show", "Broken"]);
            var plan = await h.Plan((A, "magnet"));
            Sql(h, SeasonPack);

            var record = await h.Confirm(plan);

            Assert.Equal(("failed", "execution-sources-changed"), Assert.Single(Statuses(record)));
            Assert.Empty(h.Daemon.Added);
        }

        [Fact]
        public async Task ContentFallbackWorksBesideAnUnusableSeries()
        {
            await using var h = await Harness.Start(["Show", "Broken"]);
            Sql(h, SeasonPack);

            var record = await h.Run((Held, "mkv"), (A, "exe"), (B, "mkv"));

            Assert.Equal(["blocked", "filtered-out", "submitted"], Statuses(record).Select(s => s.Item1));
            Assert.Equal([B], h.Sent());
            Assert.DoesNotContain(Held, h.Acquirer.Fetched);
        }

        [Theory]
        [InlineData(SeasonPack + Twice, false, "blocked")]
        [InlineData("INSERT INTO series VALUES(50,'Broken','broken','ep',NULL);" + Twice, false, "blocked")]
        [InlineData(SeasonPack + Twice, true, "submitted")]
        [InlineData(SeasonPack, false, "submitted")]
        public async Task TheRepeatedDownloadGuardStillSeesAnUnreadableSeries(string damage, bool enabled, string outcome)
        {
            await using var h = await Harness.Start(["Show", "Broken"]);
            Sql(h, damage);
            h.Factory.Services.GetRequiredService<IConfiguration>()[RepeatedDownloadExecution.Setting] = enabled ? "true" : "false";

            // The release of the other series is in the feed, so its history is loaded.
            var record = await h.Run((Held, "magnet"), (A, "magnet"));

            Assert.Equal(outcome, Statuses(record)[1].Item1);
            if (outcome == "blocked") Assert.Equal(RepeatedDownloadExecution.WithheldReason, Statuses(record)[1].Item2);
            Assert.Equal("blocked", Statuses(record)[0].Item1);
        }

        [Fact]
        public async Task ConfirmedHandoffsAndPropersStandBesideAnUnusableSeries()
        {
            const string proper = "Show.S01E01.PROPER.720p.HDTV.x264-AAA";
            await using var h = await Harness.Start(["Show", "Broken"]);
            await h.Run((A, "magnet"));
            Sql(h, SeasonPack);
            await h.Restart();

            var record = await h.Run((Held, "magnet"), (A, "magnet"), (proper, "magnet"));

            Assert.Equal([("blocked", "legacy-downloaded-season-pack-history-unsupported"), ("filtered-out", "EpisodeNuked"), ("submitted", "transmission-confirmed")],
                Statuses(record));
            Assert.Equal(("filtered-out", "EpisodeQualityDownloaded"), Assert.Single(Statuses(await h.Run((proper, "magnet")))));
            Assert.Equal(2, h.Daemon.Added.Count);
        }

        private const string Fresh = "Fresh.S05E01.720p.HDTV.x264-AAA";

        /// <summary>"Show" is in the library and "Fresh", a bare name, is not.</summary>
        private static async Task<Harness> WithNewSeries(string fresh = "Fresh")
        {
            var h = await Harness.Start();
            File.WriteAllText(h.Fixture.YamlPath,
                "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}, " + fresh + "]}}\n" +
                "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
            return h;
        }

        private static string Episode(string identifier, string extra = "") => $"Fresh.{identifier}.{extra}720p.HDTV.x264-AAA";

        [Fact]
        public async Task ANewSeriesTakesItsFirstEpisodeAndHoldsItAfterARestart()
        {
            await using var h = await WithNewSeries();

            Assert.Equal(["submitted", "submitted"], Statuses(await h.Run((Fresh, "magnet"), (A, "magnet"))).Select(s => s.Item1));
            await h.Restart();
            var again = await h.Run((Fresh, "magnet"));

            Assert.Equal(("filtered-out", "EpisodeQualityDownloaded"), Assert.Single(Statuses(again)));
            Assert.Equal(2, h.Daemon.Added.Count);
        }

        [Fact]
        public async Task AfterAHandoffAnEarlierSeasonOfANewSeriesStaysUndecidedButItsHeldEpisodesTakePropers()
        {
            await using var h = await WithNewSeries();
            // One execution takes both seasons, as pinned FlexGet does with both in one run.
            await h.Run((Fresh, "magnet"), (Episode("S02E01"), "magnet"));
            Assert.Equal(2, h.Daemon.Added.Count);

            var record = await h.Run((Episode("S01E01"), "magnet"), (Episode("S05E02"), "magnet"),
                (Episode("S07E01"), "magnet"), (Episode("S02E01", "PROPER."), "magnet"));

            Assert.Equal([("blocked", "series-new-baseline-unestablished"), ("submitted", "transmission-confirmed"),
                ("submitted", "transmission-confirmed"), ("submitted", "transmission-confirmed")], Statuses(record));
        }

        [Fact]
        public async Task AConfiguredBeginDecidesForANewSeriesInstead()
        {
            await using var h = await WithNewSeries("{Fresh: {begin: S01E01}}");
            await h.Run((Fresh, "magnet"));

            var record = await h.Run((Episode("S01E01"), "magnet"));

            Assert.Equal("submitted", Assert.Single(Statuses(record)).Item1);
        }

        [Fact]
        public async Task APlanOvertakenByALaterSeasonIsWithheldAndNotRememberedAsAFailure()
        {
            await using var h = await WithNewSeries();
            var stale = await h.Plan((Episode("S01E01"), "magnet"));
            Assert.Equal("eligible", Assert.Single(Statuses(stale)).Item1);
            await h.Run((Fresh, "magnet"));

            var record = await h.Confirm(stale);

            Assert.Equal(("blocked", "series-new-baseline-unestablished"), Assert.Single(Statuses(record)));
            Assert.Single(h.Daemon.Added);
        }
    }
}
