using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A task shaped like the series task of the assessed configuration
    /// with synthetic names, feed and library.
    /// </summary>
    public sealed partial class ContentFallbackTests
    {
        private static string Name(int i) => "Serial " + (char)('A' + i / 26) + (char)('a' + i % 26);

        private static string Release(int series, string episode, string quality = "720p.HDTV.x264", string group = "AAA") =>
            Name(series).Replace(' ', '.') + $".{episode}.{quality}-{group}";

        [Fact]
        public async Task SeventyThreeBareSeriesWithMixedHistoriesAreDecidedEachOnItsOwn()
        {
            var all = Enumerable.Range(0, 73).ToArray();
            // 10 to 14 are not in the library.
            var listed = all.Where(i => i is < 10 or > 14).ToArray();
            var media = Directory.CreateTempSubdirectory("flexget-media-").FullName;
            File.WriteAllText(Path.Combine(media, Release(26, "S01E01") + ".mkv"), "never read");
            await using var h = await Harness.Start([.. listed.Select(Name)], seen: true, media: media);

            // The harness numbers the library rows in the order of the listed names.
            int Row(int series) => Array.IndexOf(listed, series) + 1;
            var sql = string.Concat(Enumerable.Range(0, 10).Select(i =>
                $"INSERT INTO series_episodes VALUES({100 + i},'S01E01',1,1,'ep',{Row(i)});" +
                $"INSERT INTO episode_releases VALUES({100 + i},{100 + i},'720p hdtv h264',0,1,'x','2020');"));
            sql += $"INSERT INTO series_seasons VALUES(1,'S01','ep',1,{Row(15)}); INSERT INTO season_releases VALUES(1,1,'720p hdtv',0,1,'x','2020');";
            sql += $"INSERT INTO series_episodes VALUES(200,'2020-01-01',NULL,NULL,'date',{Row(16)});";
            sql += $"INSERT INTO series_episodes VALUES(201,'S01E01',1,1,'ep',{Row(17)}); INSERT INTO episode_releases VALUES(201,201,x'00',0,1,'x','2020');";
            sql += $"INSERT INTO series VALUES(900,'{Name(18)}','{Name(18).ToLowerInvariant()}','ep',NULL);";
            sql += $"UPDATE series SET begin_episode_id=999 WHERE id={Row(19)};";
            Sql(h, sql);
            File.WriteAllText(h.Fixture.YamlPath, $$"""
                templates:
                  series-notify:
                    notify:
                      entries:
                        title: '{{"{{"}}task{{"}}"}}'
                        message: '{{"{{"}}series_name{{"}}"}} {{"{{"}}series_season{{"}}"}} {{"{{"}}series_episode{{"}}"}}'
                        via:
                          - email: {from: 'a@example.invalid', to: 'b@example.invalid', smtp_host: '127.0.0.1', smtp_port: 1}
                  series_defaults:
                    content_filter: {require: ['*.avi', '*.mkv']}
                    quality: ['720p hdtv+', '1080p hdtv|webdl|webrip']
                    series: [{{string.Join(", ", all.Select(Name))}}]
                    exists_series: /volume2/series/
                    retry_failed: {retry_time: 1 minutes, retry_time_multiplier: 1, max_retries: 99}
                    transmission: {host: 127.0.0.1, port: 9091, path: '/volume2/series/{{"{{"}}series_name{{"}}"}}/S{{"{{"}}series_season{{"}}"}}/'}
                tasks:
                  fixture_task: {template: [series-notify, series_defaults], rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'}
                """);

            var feed = new List<(string Title, string Kind, string Status)>();
            for (var i = 0; i < 5; i++) feed.Add((Release(i, "S01E01"), "magnet", "filtered-out"));
            for (var i = 0; i < 10; i++) feed.Add((Release(i, "S01E02"), "magnet", "submitted"));
            for (var i = 10; i < 15; i++) feed.Add((Release(i, "S01E01"), "magnet", "submitted"));
            for (var i = 15; i < 20; i++) feed.Add((Release(i, "S01E02"), "magnet", "blocked"));
            for (var i = 20; i < 23; i++)
            {
                feed.Add((Release(i, "S01E01E02"), "magnet", "blocked"));
                feed.Add((Release(i, "S01E03"), "magnet", "submitted"));
            }
            for (var i = 23; i < 26; i++) feed.Add((Release(i, "S01E01", "480p.WEB-DL.x264"), "magnet", "filtered-out"));
            feed.Add((Release(26, "S01E01"), "magnet", "filtered-out"));
            feed.Add((Release(27, "S01E01"), "exe", "filtered-out"));
            feed.Add((Release(27, "S01E01", group: "BBB"), "mkv", "submitted"));
            h.Feed.Entries = [.. feed.Select(e => (e.Title, e.Kind))];

            async Task<JsonElement[]> Simulate() => (await h.Post("/api/simulation/run",
                new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true, showTitles = true })).GetProperty("entries").EnumerateArray().ToArray();
            static (string?, string?) Decided(JsonElement e) => (e.GetProperty("decision").GetString(), e.GetProperty("reason").GetString());
            var mixed = await Simulate();
            // A healthy release of each kind decides as it does with nothing else in the feed:
            // held, next episode, new series, beside a multi-episode, wrong quality, on disk.
            foreach (var i in new[] { 0, 5, 15, 26, feed.FindIndex(e => e.Title == Release(23, "S01E01", "480p.WEB-DL.x264")), feed.FindIndex(e => e.Title == Release(26, "S01E01")) })
            {
                var entry = feed[i];
                h.Feed.Entries = [(entry.Title, entry.Kind)];
                Assert.Equal(Decided(Assert.Single(await Simulate())), Decided(mixed[i]));
            }

            h.Feed.Entries = [.. feed.Select(e => (e.Title, e.Kind))];
            var record = await h.Confirm(await h.Post("/api/execution/plan", new { task = "fixture_task" }));

            var outcomes = record.GetProperty("entries").EnumerateArray().Select(e => (e.GetProperty("title").GetString(), e.GetProperty("status").GetString())).ToArray();
            Assert.Equal(feed.Select(e => ((string?)e.Title, (string?)e.Status)), outcomes);
            Assert.Equal("partial", record.GetProperty("status").GetString());
            Assert.Equal(feed.Where(e => e.Status == "submitted").Select(e => e.Title), h.Sent());
            // The second run submits nothing again.
            await h.Run([.. feed.Select(e => (e.Title, e.Kind))]);
            Assert.Equal(feed.Count(e => e.Status == "submitted"), h.Daemon.Added.Count);
            Directory.Delete(media, recursive: true);
        }
    }
}
