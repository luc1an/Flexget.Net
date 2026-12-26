using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class SqliteFilesystemEvidenceTests
    {
        private static void Seed(ApiFixture f, string? quality, bool upgrade, string filesystem = "{path: '/synthetic-not-mounted/{{series_name}}', recursive: false}", bool brokenOther = false)
        {
            RssSimulationTests.Seed(f);
            using var db = new SqliteConnection($"Data Source={f.DatabasePath};Pooling=False"); db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE series SET name='Wardens',name_lower='wardens'; INSERT INTO series VALUES(2,'The Lamplighter','the lamplighter','ep',NULL);" +
                (quality is null ? "" : $"INSERT INTO series_episodes VALUES(1,1,'S02E04',2,4,'ep'),(2,2,'S02E02',2,2,'ep'); INSERT INTO episode_releases VALUES(1,1,'{quality}',0,1),(2,2,'{quality}',0,1);") +
                (brokenOther ? "INSERT INTO series VALUES(3,'Incomplete Show','incomplete show','date',NULL); INSERT INTO series_episodes VALUES(3,3,'2026-10-25',NULL,NULL,'date');" : "");
            command.ExecuteNonQuery();
            File.WriteAllText(f.YamlPath, "web_server: {port: 5050}\ntasks:\n  fixture_task:\n    rss: https://fixture.invalid/PRIVATE_FEED\n    seen: false\n    retry_failed: false\n    series:\n      - Wardens: {identified_by: ep, upgrade: " + upgrade.ToString().ToLowerInvariant() + "}\n      - The Lamplighter: {identified_by: ep, upgrade: " + upgrade.ToString().ToLowerInvariant() + "}\n" +
                (brokenOther ? "      - Incomplete Show: {identified_by: ep}\n" : "") +
                (filesystem == "absent" ? "" : "    exists_series: " + filesystem + "\n"));
        }

        private static async Task<JsonElement[]> Run(ApiFixture f, params string[] extra)
        {
            using var factory = f.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            string[] titles = ["Wardens S02E04 720p WEB-DL H264", "Wardens S02E04 1080p WEB-DL H264", "The Lamplighter S02E02 720p WEB-DL H264", "The Lamplighter S02E02 1080p WEB-DL H264", .. extra];
            string feed = "<rss version='2.0'><channel><title>Synthetic</title>" + string.Join("", titles.Select((t, i) => $"<item><title>{t}</title><link>https://fixture.invalid/{i}</link></item>")) + "</channel></rss>";
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = feed, simulationTime = "2026-10-26T12:00:00Z" });
            response.EnsureSuccessStatusCode(); var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("PRIVATE", text); Assert.DoesNotContain("synthetic-not-mounted", text);
            using var document = JsonDocument.Parse(text); return document.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.Clone()).ToArray();
        }

        [Theory]
        [InlineData(null, true, "undecided", "undecided", "none")]
        [InlineData("720p webdl h264", true, "rejected", "undecided", "equivalent-or-better")]
        [InlineData("720p webdl h264", false, "rejected", "rejected", "equivalent-or-better")]
        [InlineData("1080p webdl h264", true, "rejected", "rejected", "equivalent-or-better")]
        public async Task SqliteFactsSurviveMissingFilesystem(string? quality, bool upgrade, string low, string high, string comparison)
        {
            using var f = new ApiFixture(); Seed(f, quality, upgrade);
            var db = SHA256.HashData(File.ReadAllBytes(f.DatabasePath)); var yaml = File.ReadAllBytes(f.YamlPath);
            var entries = await Run(f);
            Assert.Equal(new[] { low, high, low, high }, entries.Select(e => e.GetProperty("decision").GetString()));
            Assert.All(entries, e => Assert.Equal("complete", e.GetProperty("sqliteHistoryStatus").GetString()));
            Assert.Equal(comparison, entries[0].GetProperty("downloadedQuality").GetString());
            Assert.All(entries, e => Assert.Equal(e.GetProperty("decision").GetString() == "rejected" ? "not-required-rejected" : "unavailable", e.GetProperty("filesystem").GetString()));
            if (quality is null) Assert.Equal(new[] { "inferior-eligible", "best-eligible", "inferior-eligible", "best-eligible" }, entries.Select(e => e.GetProperty("ranking").GetString()));
            Assert.Equal(db, SHA256.HashData(File.ReadAllBytes(f.DatabasePath))); Assert.Equal(yaml, File.ReadAllBytes(f.YamlPath));
        }

        [Fact]
        public async Task UnrelatedIncompleteScopeDoesNotEraseCompleteSqliteEvidenceOrVerifiedRejections()
        {
            using var f = new ApiFixture(); Seed(f, "1080p webdl h264", true, brokenOther: true);
            var entries = await Run(f, "Incomplete Show S01E01 1080p WEB-DL H264");
            Assert.All(entries.Take(4), e => { Assert.Equal("complete", e.GetProperty("sqliteHistoryStatus").GetString()); Assert.Equal("rejected", e.GetProperty("decision").GetString()); });
            Assert.Equal("incomplete", entries[4].GetProperty("sqliteHistoryStatus").GetString());
            Assert.Equal("undecided", entries[4].GetProperty("decision").GetString());
        }

        [Fact]
        public async Task CompleteScopeRankingIsObservableButCannotPromotePartialTaskAcceptance()
        {
            using var f = new ApiFixture(); Seed(f, null, true, brokenOther: true);
            var entries = await Run(f, "Incomplete Show S01E01 1080p WEB-DL H264");
            Assert.All(entries.Take(4), e => { Assert.Equal("complete", e.GetProperty("sqliteHistoryStatus").GetString()); Assert.Equal("undecided", e.GetProperty("decision").GetString()); });
            Assert.Equal("best-eligible", entries[1].GetProperty("ranking").GetString());
        }

        [Fact]
        public async Task MissingSqliteEvidenceIsDistinctFromNoDownloadedMatch()
        {
            using var f = new ApiFixture(); Seed(f, null, true);
            using (var db = new SqliteConnection($"Data Source={f.DatabasePath};Pooling=False"))
            { db.Open(); using var command = db.CreateCommand(); command.CommandText = "DROP TABLE episode_releases"; command.ExecuteNonQuery(); }
            Assert.All(await Run(f), e =>
            {
                Assert.Equal("incomplete", e.GetProperty("sqliteHistoryStatus").GetString());
                Assert.Equal("unknown", e.GetProperty("downloadedQuality").GetString());
                Assert.Equal("unknown", e.GetProperty("history").GetString());
                Assert.Equal("unavailable", e.GetProperty("filesystem").GetString());
                Assert.Equal("undecided", e.GetProperty("decision").GetString());
            });
        }

        [Fact]
        public async Task ProperReplacementStillNeedsExplicitFilesystemEvidence()
        {
            using var f = new ApiFixture(); Seed(f, "720p webdl h264", false);
            var entries = await Run(f, "Wardens S02E04 720p WEB-DL H264 PROPER");
            Assert.Equal("proper-replacement", entries[4].GetProperty("upgradeEligibility").GetString());
            Assert.Equal("undecided", entries[4].GetProperty("decision").GetString());
            Assert.Equal("unavailable", entries[4].GetProperty("filesystem").GetString());
        }

        [Theory]
        [InlineData("true", "unsupported-configuration")]
        [InlineData("{path: /synthetic, unknown_option: true}", "unsupported-configuration")]
        public async Task InvalidFilesystemConfigurationIsNeverBypassed(string options, string status)
        {
            using var f = new ApiFixture(); Seed(f, "1080p webdl h264", true, options);
            Assert.All(await Run(f), e => { Assert.Equal("undecided", e.GetProperty("decision").GetString()); Assert.Equal(status, e.GetProperty("filesystem").GetString()); });
        }

        [Fact]
        public async Task FilesystemIsNotRequiredWithoutExplicitPlugin()
        {
            using var f = new ApiFixture(); Seed(f, null, true, "absent");
            var entries = await Run(f);
            Assert.Equal(new[] { "rejected", "accepted", "rejected", "accepted" }, entries.Select(e => e.GetProperty("decision").GetString()));
            Assert.All(entries, e => Assert.Equal("not-configured", e.GetProperty("filesystem").GetString()));
        }

        [Theory]
        [InlineData("unknown_root: true\n")]
        [InlineData("templates: {unused: {}}\nunknown_root: {}\n")]
        public async Task UnknownRootStillBlocksNegativeConclusions(string root)
        {
            using var f = new ApiFixture(); Seed(f, "1080p webdl h264", true);
            File.AppendAllText(f.YamlPath, root);
            Assert.All(await Run(f), e => { Assert.Equal("complete", e.GetProperty("sqliteHistoryStatus").GetString()); Assert.Equal("undecided", e.GetProperty("decision").GetString()); });
        }
    }
}
