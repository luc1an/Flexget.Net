using System.Security.Cryptography;
using FlexGet.Api.Import;
using FlexGet.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The read-only extraction of legacy series history, against synthetic databases in the
    /// layout of the FlexGet 3.22.6 series models.
    /// </summary>
    public sealed class LegacySeriesExtractionTests
    {
        // Show: S01E01 downloaded in 720p with an undownloaded proper, S01E02 not downloaded.
        private const string Library = """
            INSERT INTO series VALUES(1,'The Show','the show','ep',NULL);
            INSERT INTO series_alternate_names VALUES(2,'Zeta Title','zeta title',1),(1,'Alpha Title','alpha title',1);
            INSERT INTO series_tasks VALUES(1,1,'tv-b'),(2,1,'tv-a');
            INSERT INTO series_episodes VALUES(2,'S01E02',1,2,'ep',1),(1,'S01E01',1,1,'ep',1);
            INSERT INTO episode_releases VALUES
                (2,1,'720p hdtv h264',0,1,'The.Show.S01E01.PROPER.private-title','2020-01-01'),
                (1,1,'720p hdtv h264',1,0,'The.Show.S01E01.private-title','2020-01-01'),
                (3,2,'unknown',0,0,'The.Show.S01E02.private-title','2020-01-01');
            INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1),(2,'S03','season_pack',3,1);
            INSERT INTO season_releases VALUES(1,1,'720p hdtv h264',0,1,'pack','2020-01-01'),(2,2,'unknown',0,0,'pack','2020-01-01');
            """;

        [Fact]
        public void AValidLibraryIsExtractedCompletelyAndDeterministically()
        {
            using var fixture = new Fixture(Library + "UPDATE series SET begin_episode_id=2;");

            var result = fixture.Extract();

            Assert.Equal(LegacyExtractionStatus.Complete, result.Status);
            Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fixture.Path))), result.SourceFingerprint);
            Assert.Empty(result.Diagnostics);
            var series = Assert.Single(result.Series);
            Assert.Equal((1L, "The Show", "the show", "ep", "ep", "S01E02"),
                (series.SourceId, series.Name, series.NormalizedName, series.StoredIdentification, series.Identification, series.BeginIdentifier));
            Assert.Equal(["alpha title", "zeta title"], series.Aliases.Select(alias => alias.Normalized));
            Assert.Equal(["tv-a", "tv-b"], series.Tasks);
            Assert.Equal(["S01E01", "S01E02"], series.Episodes.Select(episode => episode.Identifier));
            Assert.Equal([new LegacyRelease(1, "720p hdtv h264", 1, false), new LegacyRelease(2, "720p hdtv h264", 0, true)],
                series.Episodes[0].Releases);
            Assert.Equal([new LegacyRelease(3, "unknown", 0, false)], series.Episodes[1].Releases);
            Assert.Equal([(2, true), (3, false)], series.Seasons.Select(season => (season.Season, season.PackDownloaded)));
            Assert.Equal(new LegacyEvidenceCounts(2, 2, 2, 3, 1, 2, 1, 0), series.Counts);
            Assert.Equal(LegacyDiagnosticKind.Information, Assert.Single(series.Diagnostics, d => d.Code == "downloaded-season-pack").Kind);
            Assert.False(series.IsVerifiedEmpty);
            Assert.DoesNotContain("private-title", System.Text.Json.JsonSerializer.Serialize(series.Episodes));
        }

        [Fact]
        public void AnEmptyHistoryIsVerifiedOnlyWhenEverythingCouldBeRead()
        {
            using var fixture = new Fixture("INSERT INTO series VALUES(1,'New','new',NULL,NULL);");

            var series = Assert.Single(fixture.Extract().Series);

            Assert.True(series.IsVerifiedEmpty);
            Assert.Equal("auto", series.Identification);
        }

        [Theory]
        [InlineData("series", false)]
        [InlineData("series_tasks", false)]
        [InlineData("series_alternate_names", false)]
        [InlineData("series_episodes", true)]
        [InlineData("episode_releases", true)]
        [InlineData("series_seasons", true)]
        [InlineData("season_releases", true)]
        public void AMissingTableIsNeverAnEmptyTable(string table, bool identitiesRemain)
        {
            using var fixture = new Fixture(Library + $"DROP TABLE {table};");

            var result = fixture.Extract();

            Assert.Equal(LegacyExtractionStatus.Incomplete, result.Status);
            Assert.Contains(result.Diagnostics, d => d.Code == "legacy-schema-missing-" + table.Replace('_', '-'));
            Assert.Equal(identitiesRemain ? 1 : 0, result.SeriesCount);
            Assert.All(result.Series, series =>
            {
                Assert.Equal(LegacyExtractionStatus.Incomplete, series.Status);
                Assert.False(series.IsVerifiedEmpty);
                Assert.Empty(series.Episodes);
            });
        }

        [Theory]
        [InlineData("UPDATE episode_releases SET quality='not a quality' WHERE id=1", "malformed-release")]
        [InlineData("UPDATE episode_releases SET quality=NULL WHERE id=1", "malformed-release")]
        [InlineData("UPDATE episode_releases SET proper_count=101 WHERE id=1", "malformed-release")]
        [InlineData("UPDATE episode_releases SET downloaded=2 WHERE id=1", "malformed-release")]
        [InlineData("UPDATE episode_releases SET downloaded=NULL WHERE id=1", "malformed-release")]
        [InlineData("UPDATE series_episodes SET identifier='S09E09' WHERE id=1", "malformed-episode")]
        [InlineData("UPDATE series_episodes SET season=NULL WHERE id=1", "malformed-episode")]
        [InlineData("UPDATE series_episodes SET identified_by=NULL WHERE id=1", "untyped-episode")]
        [InlineData("UPDATE series_episodes SET identified_by='special' WHERE id=1", "special-episode-unsupported")]
        [InlineData("UPDATE series SET identified_by='date'", "unsupported-series-identification")]
        [InlineData("UPDATE series SET name='Shöw', name_lower='shöw'", "unsupported-series-name")]
        [InlineData("UPDATE series_tasks SET name=NULL WHERE id=1", "malformed-task")]
        [InlineData("UPDATE series_alternate_names SET alt_name=NULL WHERE id=1", "malformed-alias")]
        [InlineData("UPDATE series_seasons SET season=NULL WHERE id=1", "malformed-season")]
        [InlineData("UPDATE season_releases SET downloaded=7 WHERE id=1", "malformed-season-release")]
        public void AMalformedOrUnsupportedRecordLeavesTheSeriesIncomplete(string sql, string code)
        {
            using var fixture = new Fixture(Library + sql);

            var series = Assert.Single(fixture.Extract().Series);

            Assert.Equal(LegacyExtractionStatus.Incomplete, series.Status);
            Assert.Contains(series.Diagnostics, d => d.Code == code && d.Kind == LegacyDiagnosticKind.Incomplete);
        }

        [Theory]
        [InlineData("INSERT INTO series_episodes VALUES(9,'S09E09',9,9,'ep',99)", "orphan-episode")]
        [InlineData("INSERT INTO episode_releases VALUES(9,99,'unknown',0,1,'t',NULL)", "orphan-release")]
        [InlineData("INSERT INTO episode_releases VALUES(9,NULL,'unknown',0,1,'t',NULL)", "orphan-release")]
        [InlineData("INSERT INTO series VALUES(9,NULL,NULL,NULL,NULL)", "malformed-series-identity")]
        [InlineData("INSERT INTO series_seasons VALUES(9,'S09','season_pack',9,99); INSERT INTO season_releases VALUES(9,9,'unknown',0,1,'t',NULL)", "orphan-season-downloaded")]
        [InlineData("INSERT INTO season_releases VALUES(9,99,'unknown',0,1,'t',NULL)", "orphan-season-release")]
        [InlineData("DELETE FROM series_seasons", "orphan-season-release")]
        [InlineData("INSERT INTO series_alternate_names VALUES(9,'Lost','lost',99)", "orphan-alias")]
        [InlineData("INSERT INTO series_tasks VALUES(9,NULL,'tv')", "orphan-task")]
        public void AnUnattributableRecordLeavesEverySeriesIncomplete(string sql, string code)
        {
            using var fixture = new Fixture(Library + "INSERT INTO series VALUES(2,'Other','other',NULL,NULL);" + sql);

            var result = fixture.Extract();

            Assert.Contains(result.Diagnostics, d => d.Code == code);
            Assert.All(result.Series, series => Assert.NotEqual(LegacyExtractionStatus.Complete, series.Status));
            Assert.DoesNotContain(result.Series, series => series.IsVerifiedEmpty);
        }

        [Theory]
        [InlineData("INSERT INTO series VALUES(2,'The  Show','the show',NULL,NULL)", "ambiguous-series-name", 2)]
        [InlineData("INSERT INTO series VALUES(2,'Other','other',NULL,NULL); INSERT INTO series_alternate_names VALUES(9,'The Show','the show',2)", "ambiguous-series-name", 2)]
        [InlineData("INSERT INTO series VALUES(2,'Other','other',NULL,NULL); INSERT INTO series_alternate_names VALUES(9,'Alpha Title','alpha title',2)", "ambiguous-series-name", 2)]
        [InlineData("UPDATE series SET name_lower='something else'", "series-name-normalization-mismatch", 1)]
        [InlineData("UPDATE series_episodes SET identified_by='date' WHERE id=2", "identification-contradicts-history", 1)]
        [InlineData("INSERT INTO series_episodes VALUES(3,'S01E01',1,1,'ep',1)", "duplicate-episode-identifier", 1)]
        [InlineData("UPDATE series SET begin_episode_id=99", "invalid-begin-episode", 1)]
        public void AContradictionIsReportedAsAConflict(string sql, string code, int affected)
        {
            using var fixture = new Fixture(Library + sql);

            var result = fixture.Extract();

            Assert.Equal(LegacyExtractionStatus.Conflicted, result.Status);
            var conflicted = result.Series.Where(series => series.Diagnostics.Any(d => d.Code == code && d.Kind == LegacyDiagnosticKind.Conflict)).ToArray();
            Assert.Equal(affected, conflicted.Length);
            Assert.All(conflicted, series => Assert.Equal(LegacyExtractionStatus.Conflicted, series.Status));
            // Evidence that could be read is kept; an unusable row is counted, not hidden.
            Assert.Contains(result.Series, series => series.Counts.Releases >= 2);
            if (code == "identification-contradicts-history") Assert.Equal(1, Assert.Single(result.Series).Counts.SkippedRows);
        }

        [Fact]
        public void ThePlaceholderOfABeginIsNotHistory()
        {
            using var fixture = new Fixture("""
                INSERT INTO series VALUES(1,'Show','show','ep',1);
                INSERT INTO series_episodes VALUES(1,'S2E01',2,1,'ep',1);
                """);

            var series = Assert.Single(fixture.Extract().Series);

            Assert.Equal(LegacyExtractionStatus.Complete, series.Status);
            Assert.Equal("S02E01", series.BeginIdentifier);
            Assert.Empty(series.Episodes);
            Assert.True(series.IsVerifiedEmpty);
        }

        [Fact]
        public void ALibraryAtItsBoundsIsComplete()
        {
            using var fixture = new Fixture(Library);

            var result = fixture.Extract(new()
            {
                Series = 1, Aliases = 2, TaskRows = 2, TasksPerSeries = 2, EpisodeRows = 2, ReleaseRows = 3,
                SeasonRows = 2, SeasonReleaseRows = 2, EpisodesPerSeries = 2, ReleasesPerSeries = 3,
                ReleasesPerEpisode = 2, SeasonsPerSeries = 2
            });

            Assert.Equal(LegacyExtractionStatus.Complete, result.Status);
        }

        public static TheoryData<string> Bounds => new()
        {
            "series-limit", "alias-limit", "task-limit", "series-task-limit", "episode-row-limit", "release-row-limit",
            "season-row-limit", "season-release-row-limit", "series-episode-limit", "series-release-limit",
            "episode-release-limit", "series-season-limit"
        };

        [Theory]
        [MemberData(nameof(Bounds))]
        public void AnExceededBoundIsReportedAndNeverYieldsAPartialHistory(string code)
        {
            using var fixture = new Fixture(Library);
            var limits = code switch
            {
                "series-limit" => new LegacyExtractionLimits { Series = 0 },
                "alias-limit" => new() { Aliases = 1 },
                "task-limit" => new() { TaskRows = 1 },
                "series-task-limit" => new() { TasksPerSeries = 1 },
                "episode-row-limit" => new() { EpisodeRows = 1 },
                "release-row-limit" => new() { ReleaseRows = 2 },
                "season-row-limit" => new() { SeasonRows = 1 },
                "season-release-row-limit" => new() { SeasonReleaseRows = 1 },
                "series-episode-limit" => new() { EpisodesPerSeries = 1 },
                "series-release-limit" => new() { ReleasesPerSeries = 2 },
                "episode-release-limit" => new() { ReleasesPerEpisode = 1 },
                _ => new() { SeasonsPerSeries = 1 }
            };

            var result = fixture.Extract(limits);

            Assert.Equal(LegacyExtractionStatus.Incomplete, result.Status);
            Assert.Contains(result.Diagnostics.Concat(result.Series.SelectMany(series => series.Diagnostics)), d => d.Code == code);
            Assert.All(result.Series, series => Assert.NotEqual(LegacyExtractionStatus.Complete, series.Status));
            if (code is "series-limit" or "alias-limit" or "task-limit") Assert.Empty(result.Series);
            else if (code != "series-task-limit")
                Assert.All(result.Series, series => Assert.Equal((0, 0), (series.Episodes.Count, series.Seasons.Count)));
        }

        [Fact]
        public void CancellationStopsTheExtraction()
        {
            using var fixture = new Fixture(Library);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            using var during = new CancellationTokenSource();

            Assert.ThrowsAny<OperationCanceledException>(() => LegacySeriesExtractor.Extract(fixture.Path, cancelled.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => LegacySeriesExtractor.Extract(fixture.Path, during.Token, beforeVerify: during.Cancel));
        }

        [Fact]
        public void TheSourceIsNeverModified()
        {
            using var fixture = new Fixture(Library);
            var before = SHA256.HashData(File.ReadAllBytes(fixture.Path));
            var written = File.GetLastWriteTimeUtc(fixture.Path);

            fixture.Extract();

            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.Path)));
            Assert.Equal(written, File.GetLastWriteTimeUtc(fixture.Path));
            Assert.Equal([fixture.Path], Directory.GetFiles(System.IO.Path.GetDirectoryName(fixture.Path)!));
            using var db = ReadOnlyDatabase.Open(fixture.Path);
            using var command = db.CreateCommand();
            command.CommandText = "DELETE FROM series";
            Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
        }

        [Fact]
        public void ASourceThatChangesDuringTheExtractionIsNotComplete()
        {
            using var fixture = new Fixture(Library);

            var result = LegacySeriesExtractor.Extract(fixture.Path,
                beforeVerify: () => fixture.Execute("UPDATE episode_releases SET downloaded=1 WHERE id=3"));

            Assert.Equal(LegacyExtractionStatus.Incomplete, result.Status);
            Assert.Contains(result.Diagnostics, d => d.Code == "mounted-history-changed-during-simulation");
            Assert.All(result.Series, series => Assert.Equal(LegacyExtractionStatus.Incomplete, series.Status));
        }

        [Theory]
        [InlineData("missing", "legacy-history-unavailable")]
        [InlineData("not-sqlite", "standalone-history-snapshot-required")]
        [InlineData("journal", "standalone-history-snapshot-required")]
        public void AnUnusableSourceYieldsNoSeries(string situation, string code)
        {
            using var fixture = new Fixture(Library);
            if (situation == "missing") File.Delete(fixture.Path);
            if (situation == "not-sqlite") File.WriteAllBytes(fixture.Path, new byte[4096]);
            if (situation == "journal") File.WriteAllText(fixture.Path + "-journal", "pending");

            var result = fixture.Extract();

            Assert.Equal(LegacyExtractionStatus.Incomplete, result.Status);
            Assert.Null(result.SourceFingerprint);
            Assert.Empty(result.Series);
            Assert.Equal(code, Assert.Single(result.Diagnostics).Code);
        }

        private sealed class Fixture : IDisposable
        {
            private readonly string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flexget-legacy-extraction-" + Guid.NewGuid().ToString("N"));
            public string Path => System.IO.Path.Combine(folder, "legacy.sqlite");

            public Fixture(string rows)
            {
                Directory.CreateDirectory(folder);
                // The columns of the FlexGet 3.22.6 models, in declaration order where the
                // inserts rely on it.
                Execute("""
                    CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR, identified_by VARCHAR, begin_episode_id INTEGER);
                    CREATE TABLE series_alternate_names(id INTEGER PRIMARY KEY, alt_name VARCHAR, alt_name_normalized VARCHAR, series_id INTEGER);
                    CREATE TABLE series_tasks(id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                    CREATE TABLE series_episodes(id INTEGER PRIMARY KEY, identifier VARCHAR, season INTEGER, number INTEGER, identified_by VARCHAR, series_id INTEGER);
                    CREATE TABLE episode_releases(id INTEGER PRIMARY KEY, episode_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    CREATE TABLE series_seasons(id INTEGER PRIMARY KEY, identifier VARCHAR, identified_by VARCHAR, season INTEGER, series_id INTEGER);
                    CREATE TABLE season_releases(id INTEGER PRIMARY KEY, season_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    """ + rows);
            }

            public void Execute(string sql)
            {
                using var db = new SqliteConnection($"Data Source={Path};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            public LegacyExtraction Extract(LegacyExtractionLimits? limits = null) => LegacySeriesExtractor.Extract(Path, limits: limits);

            public void Dispose()
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
            }
        }
    }
}
