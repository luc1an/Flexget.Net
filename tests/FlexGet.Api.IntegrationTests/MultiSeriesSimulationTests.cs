using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class MultiSeriesSimulationTests
    {
        private const string Clock = "2026-10-26T12:00:00Z";
        private const string Names = "[Wardens, Northern Harbor]";
        private static void Seed(ApiFixture f, string series = Names, string extras = "", string sql = "")
        {
            RssSimulationTests.Seed(f);
            using var db = new SqliteConnection($"Data Source={f.DatabasePath};Pooling=False"); db.Open(); using var c = db.CreateCommand();
            c.CommandText = "UPDATE series SET name='Wardens',name_lower='wardens'; INSERT INTO series VALUES(2,'Northern Harbor','northern harbor','ep',NULL);" + sql; c.ExecuteNonQuery();
            File.WriteAllText(f.YamlPath, "templates: {base: {seen: false, retry_failed: false, series: " + series + "}}\ntasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED'" + extras + "}}");
        }
        private static string Feed(params string[] titles) => "<rss version='2.0'><channel><title>Synthetic captured feed</title>" + string.Join("", titles.Select((t, i) => $"<item><title>{t}</title><link>https://fixture.invalid/PRIVATE_LINK_{i}</link></item>")) + "</channel></rss>";
        private static string[] Pair(string name, string id) => [$"{name} {id} 720p WEB-DL H264", $"{name} {id} 1080p WEB-DL H264"];
        private static async Task<JsonElement> Run(HttpClient client, string[] titles, bool showTitles = false)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed(titles), simulationTime = Clock, showTitles });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }
        private static string[] Decisions(JsonElement r) => r.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("decision").GetString()!).ToArray();
        [Fact]
        public async Task ActualMultiSubscriptionConfigurationSelectsTheFirstReleaseOfBothEpisodesWithoutEffects()
        {
            using var f = new ApiFixture(); Seed(f); var db = SHA256.HashData(File.ReadAllBytes(f.DatabasePath)); var yaml = File.ReadAllBytes(f.YamlPath);
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var titles = Pair("Wardens", "S02E04").Concat(Pair("Northern Harbor", "S01E07")).ToArray();
            var result = await Run(client, titles);
            Assert.Equal(new[] { "accepted", "rejected", "accepted", "rejected" }, Decisions(result));
            Assert.All(result.GetProperty("entries").EnumerateArray(), e => Assert.Equal("matched", e.GetProperty("subscription").GetString()));
            Assert.Equal("first-eligible", result.GetProperty("entries")[0].GetProperty("ranking").GetString());
            Assert.Equal("later-eligible", result.GetProperty("entries")[1].GetProperty("ranking").GetString());
            Assert.Contains("selection:first-acceptable-feed-order", result.GetRawText());
            Assert.False(result.GetProperty("entries")[0].GetProperty("sourceVerified").GetBoolean()); // Other candidates were set aside by the selection.
            Assert.DoesNotContain("Wardens", result.GetRawText()); Assert.DoesNotContain("PRIVATE", result.GetRawText());
            var visible = await Run(client, titles, true); Assert.Equal(titles[0], visible.GetProperty("entries")[0].GetProperty("title").GetString());
            Assert.NotEqual(result.GetProperty("simulationId").GetString(), visible.GetProperty("simulationId").GetString());
            Assert.Equal(db, SHA256.HashData(File.ReadAllBytes(f.DatabasePath))); Assert.Equal(yaml, File.ReadAllBytes(f.YamlPath));
        }
        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("auto", false)]
        [InlineData(null, true)]
        [InlineData("", true)]
        [InlineData("auto", true)]
        public async Task UnresolvedSeriesIdentificationAllowsVerifiedEpisodeHistory(string? identification, bool downloaded)
        {
            using var f = new ApiFixture();
            Seed(f, sql: "UPDATE series SET identified_by=" + (identification is null ? "NULL" : "'" + identification + "'") + " WHERE id=2;" +
                (downloaded ? "INSERT INTO series_episodes VALUES(1,2,'S01E07',1,7,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p webdl h264',0,1);" : ""));
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var titles = new[] {
                @"Northern.Harbor.S01E07.Tomorrow\.is.Here.1080p.AMZN.WEB-DL.DDP5.1.H.264-RAWR",
                @"Northern.Harbor.S01E07.Tomorrow\.is.Here.720p.AMZN.WEB-DL.DDP5.1.H.264-RAWR"
            };
            var result = await Run(client, titles);
            Assert.Equal(downloaded ? new[] { "rejected", "rejected" } : new[] { "accepted", "rejected" }, Decisions(result));
            Assert.DoesNotContain("legacy-series-identification-unsupported", result.GetRawText());
            Assert.All(result.GetProperty("entries").EnumerateArray(), e =>
            {
                Assert.Equal("matched", e.GetProperty("subscription").GetString());
                Assert.Equal("S01E07", e.GetProperty("episode").GetString());
                Assert.Equal(downloaded ? 1 : 0, e.GetProperty("downloadedReleases").GetInt32());
            });
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }

        [Theory]
        [InlineData("date", "")]
        [InlineData("auto", "INSERT INTO series_episodes VALUES(1,2,'2026-10-27',NULL,NULL,'date');")]
        public async Task ConflictingSeriesOrEpisodeIdentificationStillBlocksAcceptance(string identification, string history)
        {
            using var f = new ApiFixture(); Seed(f, sql: "UPDATE series SET identified_by='" + identification + "' WHERE id=2;" + history);
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, Pair("Northern Harbor", "S01E07"));
            Assert.All(Decisions(result), d => Assert.Equal("undecided", d));
            Assert.Contains(identification == "auto" ? "legacy-episode-history-missing-incompatible-or-over-limit" : "legacy-series-identification-unsupported", result.GetRawText());
        }

        [Theory]
        [InlineData("1080p webdl h264", false, "rejected", "rejected")]
        [InlineData("720p webdl h264", true, "rejected", "accepted")]
        [InlineData("720p webdl h264", false, "rejected", "rejected")]
        public async Task HistoryAndUpgradePoliciesGateRanking(string quality, bool upgrade, string low, string high)
        {
            using var f = new ApiFixture(); Seed(f, "[{Wardens: {identified_by: ep, upgrade: " + upgrade.ToString().ToLowerInvariant() + "}}, Northern Harbor]", sql:
                $"INSERT INTO series_episodes VALUES(1,1,'S02E04',2,4,'ep'); INSERT INTO episode_releases VALUES(1,1,'{quality}',0,1)");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, Pair("Wardens", "S02E04")); Assert.Equal(new[] { low, high }, Decisions(result));
            Assert.All(result.GetProperty("entries").EnumerateArray(), e => Assert.Equal(1, e.GetProperty("downloadedReleases").GetInt32()));
        }
        [Theory]
        [InlineData("[{Wardens: {identified_by: ep, quality: '720p'}}, Northern Harbor]", "")]
        [InlineData("[Wardens, Northern Harbor]", ", quality: '720p'")]
        [InlineData("{settings: {shows: {quality: '720p', identified_by: ep}}, shows: [Wardens, Northern Harbor]}", "")]
        public async Task QualityRestrictionsPrecedeRanking(string series, string extras)
        {
            using var f = new ApiFixture(); Seed(f, series, extras); using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(new[] { "accepted", "rejected" }, Decisions(await Run(client, Pair("Wardens", "S02E04"))));
        }
        [Fact]
        public async Task AliasesMatchCanonicalHistoryAndUnknownTitlesDoNotBecomeSubscriptions()
        {
            using var f = new ApiFixture(); Seed(f, "[{Wardens: {identified_by: ep, alternate_name: 'Marshal Alias'}}, Northern Harbor]",
                sql: "INSERT INTO series_episodes VALUES(1,1,'S02E04',2,4,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p webdl h264',0,1)");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, ["Marshal Alias S02E04 1080p WEB-DL H264", "Unsubscribed Show S01E01 1080p WEB-DL H264"]);
            Assert.Equal(new[] { "rejected", "undecided" }, Decisions(result)); Assert.Equal("unmatched", result.GetProperty("entries")[1].GetProperty("subscription").GetString());
        }
        [Fact]
        public async Task ExplicitBeginBoundariesApplyBeforeProperAndUpgrade()
        {
            using var f = new ApiFixture(); Seed(f, "[{Wardens: {identified_by: ep, begin: S02E04, upgrade: true, quality: '720p'}}, Northern Harbor]");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, ["Wardens S02E03 2160p PROPER", "Wardens S02E04 720p", "Northern Harbor S01E07 720p"]);
            Assert.Equal(new[] { "rejected", "accepted", "accepted" }, Decisions(result)); Assert.Contains("EpisodeBeforeBegin", result.GetRawText());
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StoredBeginBoundaryIsReadWithoutBeingModified(bool unpadded)
        {
            using var f = new ApiFixture(); Seed(f, sql: $"INSERT INTO series_episodes VALUES(1,1,'{(unpadded ? "S2E4" : "S02E04")}',2,4,'ep'); UPDATE series SET begin_episode_id=1 WHERE id=1;");
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(new[] { "rejected", "accepted" }, Decisions(await Run(client, ["Wardens S02E03 1080p", "Wardens S02E04 1080p"])));
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }
        [Theory]
        [InlineData("unsupported")]
        [InlineData("history")]
        [InlineData("season-history")]
        [InlineData("exists")]
        public async Task MissingEvidenceAndOtherCriticalRulesStillBlockAcceptance(string kind)
        {
            using var f = new ApiFixture(); Seed(f, kind == "unsupported" ? "[{Wardens: {timeframe: '1 day'}}, Northern Harbor]" : Names,
                kind == "exists" ? ", exists_series: /synthetic/never-read" : "", kind == "history" ? "DROP TABLE episode_releases" : kind == "season-history" ? "INSERT INTO series_seasons VALUES(1,1)" : "");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.All(Decisions(await Run(client, Pair("Wardens", "S02E04"))), d => Assert.Equal("undecided", d));
        }
        [Fact]
        public async Task DefaultSeasonPacksAreRejectedAndExplicitEnablingRemainsUnsupported()
        {
            using var f = new ApiFixture(); Seed(f); using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(new[] { "rejected" }, Decisions(await Run(client, ["Wardens S02 1080p WEB-DL H264"])));
            File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("[Wardens, Northern Harbor]", "[{Wardens: {season_packs: true}}, Northern Harbor]"));
            Assert.Equal(new[] { "undecided" }, Decisions(await Run(client, ["Wardens S02 1080p WEB-DL H264"])));
        }
        [Fact]
        public async Task SeenHigherQualityDoesNotDisplaceAnEligibleLowerRelease()
        {
            using var f = new ApiFixture(); Seed(f, sql: "INSERT INTO seen_entry VALUES(1,'fixture_task','2026-01-01 12:00:00',0); INSERT INTO seen_field VALUES(1,1,'title','Wardens S02E04 1080p WEB-DL H264');");
            File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("seen: false", "seen: true"));
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(new[] { "accepted", "rejected" }, Decisions(await Run(client, Pair("Wardens", "S02E04"))));
        }
        [Theory]
        [InlineData("", "accepted")]
        [InlineData(", strict: false", "accepted")]
        [InlineData(", strict: true", "rejected")]
        public async Task MissingContentMetadataHonorsPythonStrictSetting(string strict, string expected)
        {
            using var f = new ApiFixture(); Seed(f, extras: ", content_filter: {reject: ['*.exe']" + strict + "}");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, Pair("Wardens", "S02E04"));
            Assert.Equal(expected, Decisions(result)[0]);
            Assert.DoesNotContain("captured-content-files-required", result.GetRawText());
            Assert.Contains(expected == "accepted" ? "skipped-missing-content-files" : "ContentMetadataMissing", result.GetRawText());
        }
        /// <summary>Quality decides only under an upgrade rule; otherwise the feed order does.</summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 3)]
        public async Task OnlyAnUpgradeRuleRanksTheResolutionLevels(bool upgrade, int selected)
        {
            using var f = new ApiFixture(); Seed(f, upgrade ? "[{Wardens: {identified_by: ep, upgrade: true}}, Northern Harbor]" : Names); using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var titles = new[] { "480p", "1080p", "720p", "2160p" }.Select(q => "Wardens S02E04 " + q + " WEB-DL H264").ToArray();
            Assert.Equal(Enumerable.Range(0, 4).Select(i => i == selected ? "accepted" : "rejected"), Decisions(await Run(client, titles)));
        }
        [Fact]
        public async Task CanonicalAndAliasReleasesCompeteWithinOneSubscription()
        {
            using var f = new ApiFixture(); Seed(f, "[{Wardens: {identified_by: ep, alternate_name: 'Marshal Alias'}}, Northern Harbor]");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(new[] { "accepted", "rejected" }, Decisions(await Run(client, ["Wardens S02E04 720p WEB-DL H264", "Marshal Alias S02E04 1080p WEB-DL H264"])));
        }
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task SeasonHistoryRequiresVerifiedAbsenceOfDownloadedPacks(int flag)
        {
            using var f = new ApiFixture(); Seed(f, sql: $"CREATE TABLE season_releases(season_id INTEGER, downloaded INTEGER); INSERT INTO series_seasons VALUES(1,1); INSERT INTO season_releases VALUES(1,{flag});");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(flag == 0 ? new[] { "accepted", "rejected" } : new[] { "undecided", "undecided" }, Decisions(await Run(client, Pair("Wardens", "S02E04"))));
        }
        [Fact]
        public async Task UnpaddedIdentifiersWithReleasesAreNotSilentlyMergedWithCanonicalEntities()
        {
            using var f = new ApiFixture(); Seed(f, sql: "INSERT INTO series_episodes VALUES(1,1,'S2E4',2,4,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p webdl h264',0,1)");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, Pair("Wardens", "S02E04")); Assert.All(Decisions(result), d => Assert.Equal("undecided", d));
            Assert.Contains("legacy-episode-history-missing-incompatible-or-over-limit", result.GetRawText());
        }
        [Fact]
        public async Task SameEpisodeAndQualityAcrossDifferentSeriesAreSeparateHistoryScopes()
        {
            using var f = new ApiFixture(); Seed(f, sql: "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'),(2,2,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p webdl h264',0,1),(2,2,'1080p webdl h264',0,1)");
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            Assert.Equal(new[] { "rejected", "rejected" }, Decisions(await Run(client, ["Wardens S01E01 1080p WEB-DL H264", "Northern Harbor S01E01 1080p WEB-DL H264"])));
        }
        [Fact]
        public async Task HundredEntriesWithBothEarlyHandlersFitBoundedPrivateAndOptedInReports()
        {
            using var f = new ApiFixture();
            var subscriptions = "[Wardens, Northern Harbor, " + string.Join(", ", Enumerable.Range(1, 71).Select(i => "Synthetic Subscription " + i)) + "]";
            Seed(f, subscriptions);
            File.WriteAllText(f.YamlPath, File.ReadAllText(f.YamlPath).Replace("seen: false", "seen: true").Replace("retry_failed: false", "retry_failed: true"));
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var titles = new[] { "Wardens", "Northern Harbor" }.SelectMany(name => Enumerable.Range(1, 25).SelectMany(e => Pair(name, $"S01E{e:00}"))).ToArray();
            foreach (bool visible in new[] { false, true })
            {
                var result = await Run(client, titles, visible); Assert.Equal(100, result.GetProperty("entries").GetArrayLength());
                Assert.Equal(50, result.GetProperty("summary").GetProperty("accepted").GetInt32());
                Assert.Equal(50, result.GetProperty("summary").GetProperty("rejected").GetInt32());
            }
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }
    }
}
