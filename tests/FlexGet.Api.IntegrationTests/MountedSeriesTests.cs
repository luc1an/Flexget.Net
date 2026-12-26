using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class MountedSeriesTests
    {
        [Theory]
        [InlineData("", "false", "accepted")]
        [InlineData("Show.S01E01.720p.mkv", "false", "rejected")]
        [InlineData("Show.S01E01.720p.mkv", "true", "accepted")]
        [InlineData("Show.S01E01.720p.mkv", "better", "accepted")]
        [InlineData("Show.S01E01.1080p.mkv", "better", "rejected")]
        [InlineData("Show.S01E02.1080p.mkv", "false", "accepted")]
        [InlineData("Other.Show.S01E01.1080p.mkv", "false", "accepted")]
        [InlineData("Show.S01E01.1080p.txt", "false", "accepted")]
        [InlineData("nested/Show.S01E01.1080p.mkv", "false", "accepted")]
        public async Task MountedInventoryGatesAcceptanceUsingExistingQualityPolicy(string filename, string policy, string expected)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            string media = Path.Combine(f.DirectoryPath, "media"); Directory.CreateDirectory(media);
            if (filename.Length > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(media, filename))!);
                File.WriteAllText(Path.Combine(media, filename), "fixture media contents are never read");
            }
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: {path: /configured/series, allow_different_qualities: " + policy + "}"));
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media })));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client);
            var rows = result.GetProperty("entries");
            Assert.True(expected == rows[0].GetProperty("decision").GetString(), result.GetRawText());
            Assert.Equal("checked", rows[0].GetProperty("filesystem").GetString());
            Assert.False(rows[0].GetProperty("provisional").GetBoolean());
            Assert.Equal("rejected", rows[1].GetProperty("decision").GetString());
            if (expected == "rejected") Assert.Equal("EpisodeExists", rows[0].GetProperty("reason").GetString());
            Assert.DoesNotContain("/configured/series", result.GetRawText()); Assert.DoesNotContain(media.Replace("\\", "\\\\"), result.GetRawText());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task MissingUnmappedAndRecursiveRootsNeverImplyEmptyHistory(bool mapped, bool recursive)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            string media = Path.Combine(f.DirectoryPath, "missing");
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: {path: /configured/series, recursive: " + recursive.ToString().ToLowerInvariant() + "}"));
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", mapped ? JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media }) : "{}"));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client);
            Assert.All(result.GetProperty("entries").EnumerateArray(), e =>
            {
                Assert.Equal("undecided", e.GetProperty("decision").GetString());
                Assert.Equal("unavailable", e.GetProperty("filesystem").GetString());
            });
        }

        [Fact]
        public async Task RecursiveMountedRootIsEvaluatedInsteadOfReportedUnavailable()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            string media = Path.Combine(f.DirectoryPath, "media"); Directory.CreateDirectory(media);
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: {path: /configured/series, recursive: true}"));
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media })));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client);
            var best = result.GetProperty("entries")[0];
            Assert.Equal("accepted", best.GetProperty("decision").GetString());
            Assert.Equal("checked", best.GetProperty("filesystem").GetString());
            Assert.False(best.GetProperty("provisional").GetBoolean());
        }

        [Theory]
        [InlineData(false, "accepted")]
        [InlineData(true, "rejected")]
        public async Task NestedEpisodeFilesAreVisibleOnlyWithRecursiveConfiguration(bool recursive, string expected)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            string media = Path.Combine(f.DirectoryPath, "media");
            string folder = Path.Combine(media, "Show", "Season 01");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Show.S01E01.1080p.mkv"), "fixture media contents are never read");
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: {path: /configured/series, recursive: " + recursive.ToString().ToLowerInvariant() + "}"));
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media })));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client);
            var best = result.GetProperty("entries")[0];
            Assert.Equal(expected, best.GetProperty("decision").GetString());
            Assert.Equal("checked", best.GetProperty("filesystem").GetString());
            if (expected == "rejected") Assert.Equal("EpisodeExists", best.GetProperty("reason").GetString());
            Assert.DoesNotContain("/configured/series", result.GetRawText());
            Assert.DoesNotContain(media.Replace("\\", "\\\\"), result.GetRawText());
            Assert.DoesNotContain("Season 01", result.GetRawText());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }

        [Fact]
        public async Task ChangedInventoryChangesReportIdentityAndProperReplacementUsesDiskComparator()
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            string media = Path.Combine(f.DirectoryPath, "media"); Directory.CreateDirectory(media);
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: /configured/series"));
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media })));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var empty = await Run(client);
            Assert.Equal("accepted", empty.GetProperty("entries")[0].GetProperty("decision").GetString());
            File.WriteAllText(Path.Combine(media, "Show.S01E01.1080p.mkv"), "fixture");
            var existing = await Run(client);
            Assert.Equal("rejected", existing.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.NotEqual(empty.GetProperty("simulationId").GetString(), existing.GetProperty("simulationId").GetString());
            var proper = await Run(client, proper: true);
            Assert.Equal("accepted", proper.GetProperty("entries")[0].GetProperty("decision").GetString());
        }

        [Theory]
        [InlineData("", "accepted")]
        [InlineData(", strict: false", "accepted")]
        [InlineData(", strict: true", "rejected")]
        public async Task ClearFilesystemAndNoDownloadsHonorsContentStrictSetting(string strict, string expected)
        {
            using var f = new ApiFixture(); RssSimulationTests.Seed(f);
            string media = Path.Combine(f.DirectoryPath, "media"); Directory.CreateDirectory(media);
            File.WriteAllText(f.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: /configured/series, content_filter: {reject: ['*.exe']" + strict + "}"));
            using var factory = f.CreateFactory().WithWebHostBuilder(b => b.UseSetting("FLEXGET_SERIES_MOUNTS", JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media })));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client);
            var best = result.GetProperty("entries")[0];
            Assert.Equal(expected, best.GetProperty("decision").GetString());
            Assert.Equal("complete", best.GetProperty("sqliteHistoryStatus").GetString());
            Assert.Equal("none", best.GetProperty("downloadedQuality").GetString());
            Assert.Equal(expected == "accepted" ? "checked" : "not-required-rejected", best.GetProperty("filesystem").GetString());
            Assert.DoesNotContain("captured-content-files-required", result.GetRawText());
            Assert.Contains(expected == "accepted" ? "skipped-missing-content-files" : "ContentMetadataMissing", result.GetRawText());
        }

        private static async Task<JsonElement> Run(HttpClient client, bool proper = false)
        {
            string xml = "<rss version='2.0'><channel><title>Fixture</title>" + string.Join("", new[] { "1080p", "720p" }.Select(q => $"<item><title>Show S01E01 {q}{(proper ? " PROPER" : "")}</title><link>https://fixture.invalid/{q}</link></item>")) + "</channel></rss>";
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, simulationTime = "2026-10-28T12:00:00Z" });
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }
    }
}
