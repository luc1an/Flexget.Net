using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A candidate whose own title the parser rejects is scoped to that candidate. It must
    /// not abort the run, it must never be accepted, and every other candidate must keep its
    /// own decision. A configured series the library was read for and does not hold starts with
    /// an empty history.
    /// </summary>
    public sealed class UnidentifiedCandidateTests
    {
        // A title whose name carries a character above U+007F. The parser refuses it, so it
        // identifies no series at all.
        private const string NonAsciiTitle =
            "Los.encantos.del.sinverg" + "ñ" + "enza.S01.1080p.AMZN.WEB-DL.DD+2.0.H.264-playWEB";
        private const string DownloadedTitle = "Show.S01E01.720p.WEB-DL";
        private const string NewTitle = "Show.S01E50.720p.WEB-DL";
        private const string MissingIdentityTitle = "Newlyweds.2026.S01E04.Back.in.Time.720p.AMZN.WEB-DL.DDP5.1.H264-NTb";

        /// <summary>
        /// Seeds a legacy library that holds "Show" as an episode-identified series with one
        /// downloaded release. When the second subscription is requested it is configured as a
        /// subscription but given no legacy series row, so its identity cannot be established.
        /// </summary>
        private static void Seed(ApiFixture fixture, bool withSecondSeries)
        {
            File.WriteAllText(fixture.YamlPath, "templates:\n  base:\n    seen: false\n    retry_failed: false\n" +
                "    series:\n      - Show\n" + (withSecondSeries ? "      - Newlyweds\n" : "") +
                "tasks:\n  fixture_task:\n    template: base\n    rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'\n");
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False");
            db.Open();
            using var c = db.CreateCommand();
            c.CommandText = """
                ALTER TABLE series ADD COLUMN identified_by TEXT;
                ALTER TABLE series ADD COLUMN begin_episode_id INTEGER;
                UPDATE series SET name='Show',name_lower='show',identified_by='ep';
                ALTER TABLE series_alternate_names ADD COLUMN alt_name_normalized TEXT;
                UPDATE series_alternate_names SET alt_name_normalized='fixture alias';
                CREATE TABLE series_episodes(id INTEGER NOT NULL,series_id INTEGER,identifier TEXT,season INTEGER,number INTEGER,identified_by TEXT);
                CREATE TABLE episode_releases(id INTEGER NOT NULL,episode_id INTEGER,quality TEXT,proper_count INTEGER,downloaded INTEGER);
                CREATE TABLE series_seasons(id INTEGER NOT NULL,series_id INTEGER);
                CREATE TABLE seen_entry(id INTEGER NOT NULL,feed TEXT,added TEXT,local INTEGER);
                CREATE TABLE seen_field(id INTEGER NOT NULL,seen_entry_id INTEGER,field TEXT,value TEXT);
                CREATE TABLE failed(id INTEGER NOT NULL,title TEXT,url TEXT,count INTEGER,retry_time TEXT);
                INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep');
                INSERT INTO episode_releases VALUES(1,1,'720p webdl h264 dd+5.1',0,1);
                """;
            c.ExecuteNonQuery();
        }

        private static string Feed(bool withNonAscii) =>
            "<rss version='2.0'><channel><title>PRIVATE_FEED_TITLE</title>" +
            (withNonAscii ? $"<item><title>{NonAsciiTitle}</title><link>https://fixture.invalid/nonascii</link></item>" : "") +
            $"<item><title>{DownloadedTitle}</title><link>https://fixture.invalid/downloaded</link></item>" +
            $"<item><title>{NewTitle}</title><link>https://fixture.invalid/new</link></item>" +
            $"<item><title>{MissingIdentityTitle}</title><link>https://fixture.invalid/missing</link></item>" +
            "</channel></rss>";

        private static async Task<JsonElement> Run(HttpClient client, bool withNonAscii)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run",
                new { task = "fixture_task", rssXml = Feed(withNonAscii), simulationTime = "2026-10-28T12:00:00Z", showTitles = true });
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        [Fact]
        public async Task AnUnidentifiableCandidateDoesNotAbortTheRunAndIsNeverAccepted()
        {
            using var f = new ApiFixture(); Seed(f, withSecondSeries: false);
            var before = SHA256.HashData(File.ReadAllBytes(f.DatabasePath));
            using var factory = f.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);

            var result = await Run(client, withNonAscii: true);
            var entries = result.GetProperty("entries").EnumerateArray().ToArray();

            // The unidentifiable candidate is present, reported and never accepted.
            var unidentified = entries.Single(e => e.GetProperty("title").GetString()!.Contains("sinverg"));
            Assert.Equal("undecided", unidentified.GetProperty("decision").GetString());
            Assert.Equal("series-unidentified", unidentified.GetProperty("reason").GetString());
            Assert.True(unidentified.GetProperty("provisional").GetBoolean());

            // The unrelated candidates keep their own decisions.
            var downloaded = entries.Single(e => e.GetProperty("title").GetString() == DownloadedTitle);
            Assert.Equal("rejected", downloaded.GetProperty("decision").GetString());
            Assert.Equal("EpisodeAlreadyDownloaded", downloaded.GetProperty("reason").GetString());

            var fresh = entries.Single(e => e.GetProperty("title").GetString() == NewTitle);
            Assert.Equal("accepted", fresh.GetProperty("decision").GetString());

            // The run as a whole completed: no candidate was reported as an unsupported subset.
            Assert.DoesNotContain("pipeline:offline-subset-unsupported", result.GetRawText());
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(f.DatabasePath)));
        }

        [Fact]
        public async Task TheSameFeedWithoutTheUnidentifiableCandidateKeepsEveryDecision()
        {
            using var f = new ApiFixture(); Seed(f, withSecondSeries: false);
            using var factory = f.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);

            var result = await Run(client, withNonAscii: false);
            var entries = result.GetProperty("entries").EnumerateArray().ToArray();

            // Removing the unidentifiable candidate must not change the other decisions.
            Assert.Equal("rejected", entries.Single(e => e.GetProperty("title").GetString() == DownloadedTitle).GetProperty("decision").GetString());
            Assert.Equal("accepted", entries.Single(e => e.GetProperty("title").GetString() == NewTitle).GetProperty("decision").GetString());
            Assert.DoesNotContain("series-unidentified", result.GetRawText());
        }

        [Fact]
        public async Task ASubscriptionTheLibraryDoesNotHoldIsDecidedAsANewSeries()
        {
            using var f = new ApiFixture(); Seed(f, withSecondSeries: true);
            using var factory = f.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);

            var result = await Run(client, withNonAscii: false);
            var entries = result.GetProperty("entries").EnumerateArray().ToArray();
            var added = entries.Single(e => e.GetProperty("title").GetString() == MissingIdentityTitle);

            Assert.Equal("accepted", added.GetProperty("decision").GetString());
            Assert.Contains("history:new-series-empty-baseline", added.GetProperty("trace").EnumerateArray().Select(line => line.GetString()));
            // Its neighbours decide as without it.
            Assert.Equal("rejected", entries.Single(e => e.GetProperty("title").GetString() == DownloadedTitle).GetProperty("decision").GetString());
            Assert.Equal("accepted", entries.Single(e => e.GetProperty("title").GetString() == NewTitle).GetProperty("decision").GetString());
        }
    }
}
