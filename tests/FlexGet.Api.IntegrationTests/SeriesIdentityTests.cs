using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using FlexGet.Api.Simulation;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The verified series identity of the imported library: a configured plain name, a legacy
    /// alternate name and an implicit identification.
    /// </summary>
    public sealed class SeriesIdentityTests
    {
        private const string Clock = "2026-10-26T12:00:00Z";

        private static void Seed(ApiFixture fixture, string series, string sql = "")
        {
            RssSimulationTests.Seed(fixture);
            if (sql.Length > 0)
            {
                using var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
            File.WriteAllText(fixture.YamlPath, "templates: {base: {seen: false, retry_failed: false, series: " + series +
                "}}\ntasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED'}}");
        }

        private static string Feed(params string[] titles) => "<rss version='2.0'><channel><title>Synthetic captured feed</title>" +
            string.Join("", titles.Select((title, index) => $"<item><title>{title}</title><link>https://fixture.invalid/PRIVATE_LINK_{index}</link></item>")) +
            "</channel></rss>";

        private static async Task<JsonElement> Run(HttpClient client, params string[] titles)
        {
            using var response = await client.PostAsJsonAsync("/api/simulation/run",
                new { task = "fixture_task", rssXml = Feed(titles), simulationTime = Clock });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        private static string Decision(JsonElement result) => result.GetProperty("entries")[0].GetProperty("decision").GetString()!;

        private static string Identification(JsonElement result) => result.GetProperty("entries")[0].GetProperty("seriesIdentification").GetString()!;

        [Fact]
        public async Task APlainSeriesNameReachesADecisionWithTheVerifiedIdentity()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "[Show]");
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("accepted", Decision(result));
            Assert.Equal("ep", Identification(result));
            Assert.Equal("matched", result.GetProperty("entries")[0].GetProperty("subscription").GetString());
            // The imported library stays byte identical.
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }

        [Fact]
        public async Task ALegacyAlternateNameResolvesToItsSeries()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Fixture Alias]",
                "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p webdl h264',0,1)");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Fixture Alias S01E01 1080p WEB-DL H264");
            // The history of the aliased series is found, so the episode is already downloaded.
            Assert.Equal("rejected", Decision(result));
            Assert.Equal("ep", Identification(result));
            Assert.DoesNotContain("alias-resolution-unsupported", result.GetRawText());
        }

        [Fact]
        public async Task ARenamedSeriesResolvesThroughItsLegacyAlternateName()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]",
                "UPDATE series SET name='Another',name_lower='another'; UPDATE series_alternate_names SET alt_name_normalized='show'");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            // The alternate name of the renamed series identifies it, so its history is read.
            Assert.Equal("accepted", Decision(result));
            Assert.Equal("ep", Identification(result));
            Assert.DoesNotContain("alias-resolution-unsupported", result.GetRawText());
        }

        [Fact]
        public async Task ALibraryWithoutAlternateNamesStillResolvesTheCanonicalName()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]", "DROP TABLE series_alternate_names");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            // The optional alias table does not invalidate canonical history.
            Assert.Equal("accepted", Decision(result));
            Assert.Equal("ep", Identification(result));
            Assert.DoesNotContain("alias-resolution-unsupported", result.GetRawText());
        }

        /// <summary>
        /// The library was read and does not have the series: its history is empty, and pinned
        /// FlexGet takes the first acceptable episode (isolation-cases.json).
        /// </summary>
        [Theory]
        [InlineData("[Unknown Series]")]
        [InlineData("[{Unknown Series: {identified_by: ep}}]")]
        public async Task ASeriesTheLibraryDoesNotHoldStartsEmpty(string series)
        {
            using var fixture = new ApiFixture(); Seed(fixture, series);
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Unknown Series S01E01 1080p WEB-DL H264");
            Assert.Equal("accepted", Decision(result));
            Assert.Contains("history:new-series-empty-baseline", result.GetRawText());
            Assert.DoesNotContain("legacy-series-identity", result.GetRawText());
            // No series is created in the library or anywhere else.
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }

        /// <summary>Not finding a series is not the same as the library not having it.</summary>
        [Theory]
        // A library without a single series is not told apart from the wrong file.
        [InlineData("[Unknown Series]", "DELETE FROM series; DELETE FROM series_alternate_names")]
        // The configured alternate name belongs to a series the library does have.
        [InlineData("[{Unknown Series: {alternate_name: Show}}]", "UPDATE series_alternate_names SET alt_name_normalized='unrelated'")]
        public async Task AnAbsenceThatIsNotEstablishedStaysUndecided(string series, string sql)
        {
            using var fixture = new ApiFixture(); Seed(fixture, series, sql);
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, "Unknown Series S01E01 1080p WEB-DL H264");
            Assert.Equal("undecided", Decision(result));
            Assert.Contains("series-identification", result.GetRawText().Replace("series-identity", "series-identification"));
        }

        private sealed class ChangingFeed(Action change) : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation)
            {
                change();
                return Encoding.UTF8.GetBytes(Feed("Show S01E01 1080p WEB-DL H264"));
            }
        }

        [Fact]
        public async Task ReplacingTheMountedDatabaseDuringFeedAcquisitionBlocksAcceptance()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "[Show]");
            var replacement = Path.Combine(fixture.DirectoryPath, "replacement.sqlite");
            File.Copy(fixture.DatabasePath, replacement);
            using (var db = new SqliteConnection($"Data Source={replacement};Pooling=False"))
            {
                db.Open(); using var command = db.CreateCommand();
                command.CommandText = "UPDATE series SET identified_by='date'"; command.ExecuteNonQuery();
            }
            using var factory = fixture.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IConfiguredRssFetcher>();
                services.AddSingleton<IConfiguredRssFetcher>(new ChangingFeed(() => File.Move(replacement, fixture.DatabasePath, overwrite: true)));
            }));
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true, simulationTime = Clock });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("undecided", Decision(result));
            Assert.Equal("ep", Identification(result)); // Both readers retain the captured version.
            Assert.Contains("mounted-history-changed-during-simulation", result.GetRawText());
        }

        [Fact]
        public async Task WalDatabasesCannotSupplyIdentityOrAcceptanceEvidence()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "[{Show: {identified_by: ep}}]");
            using var writer = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"); writer.Open();
            using var command = writer.CreateCommand(); command.CommandText = "PRAGMA journal_mode=WAL; UPDATE series SET identified_by='date'"; command.ExecuteNonQuery();
            command.Dispose(); writer.Close();
            Assert.Equal(2, File.ReadAllBytes(fixture.DatabasePath)[18]);
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("undecided", Decision(result));
            Assert.Contains("standalone-history-snapshot-required", result.GetRawText());
        }

        [Fact]
        public async Task AnAmbiguousNameSelectsNoSeries()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]", "INSERT INTO series(id,name,name_lower) VALUES(2,'Show','show')");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("undecided", Decision(result));
            Assert.Equal("ambiguous", Identification(result));
            Assert.Contains("legacy-series-identity-ambiguous", result.GetRawText());
        }

        [Fact]
        public async Task AnExplicitIdentificationWinsOverTheStoredOne()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[{Show: {identified_by: ep}}]", "UPDATE series SET identified_by='date'");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            // Explicit configuration wins when there is no incompatible episode history.
            Assert.Equal("ep", Identification(result));
            Assert.DoesNotContain("legacy-series-identification-unsupported", result.GetRawText());
            Assert.Equal("accepted", Decision(result));
        }

        [Fact]
        public async Task AnImplicitIdentificationFollowsTheStoredOne()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]", "UPDATE series SET identified_by='date'");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            // A series that is identified by date is never treated as identified by episode.
            Assert.Equal("date", Identification(result));
            Assert.Contains("legacy-series-identification-unsupported", result.GetRawText());
            Assert.Equal("undecided", Decision(result));
        }

        [Theory]
        [InlineData("WITH RECURSIVE n(x) AS (SELECT 2 UNION ALL SELECT x+1 FROM n WHERE x<4097) INSERT INTO series(id,name,name_lower) SELECT x,'Other '||x,'other '||x FROM n")]
        [InlineData("ALTER TABLE series_alternate_names DROP COLUMN alt_name")]
        public async Task ResolverFailuresBlockExplicitSubscriptionsInsteadOfInventingEmptyHistory(string failure)
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[{Show: {identified_by: ep}}]",
                "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'1080p webdl h264',0,1); " + failure);
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("undecided", Decision(result));
            Assert.Contains("legacy-series-identity-unavailable", result.GetRawText());
        }

        [Fact]
        public async Task ExplicitEpisodeModeStillRejectsIncompatibleHistoricalRows()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[{Show: {identified_by: ep}}]",
                "UPDATE series SET identified_by='date'; INSERT INTO series_episodes VALUES(1,1,'2026-10-25',NULL,NULL,'date')");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("undecided", Decision(result));
            Assert.Contains("legacy-episode-history-missing-incompatible-or-over-limit", result.GetRawText());
        }

        [Fact]
        public async Task StoredEpisodeIdentificationDoesNotAcceptADateRelease()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "[Show]");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show 2026-10-25 1080p WEB-DL H264");
            Assert.NotEqual("accepted", Decision(result));
        }

        [Theory]
        [InlineData("[Show]")]
        [InlineData("[{Show: {identified_by: ep}}]")]
        public async Task CanonicalAliasCollisionRemainsAmbiguousForEveryIdentification(string series)
        {
            using var fixture = new ApiFixture();
            Seed(fixture, series, "INSERT INTO series(id,name,name_lower,identified_by) VALUES(2,'Other','other','ep'); INSERT INTO series_alternate_names(series_id,alt_name,alt_name_normalized) VALUES(2,'Show','show')");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("undecided", Decision(result));
            Assert.Equal("ambiguous", Identification(result));
        }

        [Fact]
        public async Task AnUnknownStoredIdentificationIsReportedAsUnsupported()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]", "UPDATE series SET identified_by='weird-mode'");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("unsupported", Identification(result));
            Assert.Contains("legacy-series-identification-unsupported", result.GetRawText());
            Assert.Equal("undecided", Decision(result));
        }

        [Fact]
        public async Task AnAutomaticStoredIdentificationIsDerivedFromTheEpisodeHistory()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]",
                "UPDATE series SET identified_by='auto'; INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'),(2,1,'S01E02',1,2,'ep');");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E03 1080p WEB-DL H264");
            // Two known episodes lock the automatic identification in, exactly like Python FlexGet.
            Assert.Equal("ep", Identification(result));
            Assert.Equal("accepted", Decision(result));
        }

        [Fact]
        public async Task AnEmptyStoredIdentificationIsUnsetRatherThanUnsupported()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]", "UPDATE series SET identified_by=''");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("auto", Identification(result));
            Assert.DoesNotContain("legacy-series-identification-unsupported", result.GetRawText());
            Assert.Equal("accepted", Decision(result));
        }

        [Fact]
        public async Task AnAutomaticStoredIdentificationWithoutHistoryStaysAutomatic()
        {
            using var fixture = new ApiFixture();
            Seed(fixture, "[Show]", "UPDATE series SET identified_by='auto'");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("auto", Identification(result));
        }

        [Fact]
        public async Task AnExplicitSubscriptionKeepsItsVerifiedIdentification()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "[{Show: {identified_by: ep, upgrade: true}}]");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Show S01E01 1080p WEB-DL H264");
            Assert.Equal("accepted", Decision(result));
            Assert.Equal("ep", Identification(result));
        }

        [Fact]
        public async Task TheResolvedIdentityNeverLeaksALegacyIdentifier()
        {
            using var fixture = new ApiFixture(); Seed(fixture, "[Fixture Alias]");
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            await RssSimulationTests.Token(client);
            var result = await Run(client, "Fixture Alias S01E01 1080p WEB-DL H264");
            Assert.DoesNotContain("fixture show", result.GetRawText());
            Assert.DoesNotContain("\"seriesId\"", result.GetRawText());
        }
    }
}
