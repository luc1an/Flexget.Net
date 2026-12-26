using FlexGet.Api.Import;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The two shapes a real library showed: a proper downloaded after the original, and
    /// seasons left behind by a removed series. Every case checks the assessment and an
    /// import into a temporary store.
    /// </summary>
    public sealed partial class LegacyImportAssessmentTests
    {
        private const string Hd = "720p hdtv h264";

        // Alpha S01E01 is downloaded once; each case adds to it.
        private const string OneDownload = """
            INSERT INTO series VALUES(1,'Alpha','alpha','ep',NULL),(2,'Beta','beta','ep',NULL);
            INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1),(2,'S01E01',1,1,'ep',2);
            INSERT INTO episode_releases VALUES(1,1,'720p hdtv h264',0,1,'t',NULL),(2,2,'720p hdtv h264',0,1,'t',NULL);
            INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,2);
            INSERT INTO season_releases VALUES(1,1,'unknown',0,0,'t',NULL);
            """;

        private static (LegacyImportReport Report, NativeStateStore Store) ImportInto(Fixture fixture)
        {
            var store = fixture.Open();
            return (new LegacySeriesImporter(store).Import(Owner, fixture.LegacyPath), store);
        }

        private static (string, string, int, bool, string?)[] History(NativeStateStore store, string name) =>
            store.EpisodeHistory(Owner, store.ResolveSeries(Owner, name)!.Id)
                .Select(row => (row.Identifier, row.Quality, row.ProperCount, row.Downloaded, row.Provenance)).ToArray();

        /// <summary>What the unchanged acceptance evaluator makes of the stored history of a series.</summary>
        private static EpisodeAcceptanceResult Decide(NativeStateStore store, int properCount)
        {
            var parsed = OfflineSeriesParser.Parse("Alpha.S01E01.720p.HDTV.H264", "Alpha", new(ReferenceDate: new(2026, 11, 25))).Value!;
            var releases = store.EpisodeHistory(Owner, store.ResolveSeries(Owner, "Alpha")!.Id)
                .Select((row, index) => new EpisodeHistoryRecord("R" + (index + 1), row.Identifier,
                    LegacyHistory.StoredQuality(row.Quality)!, row.ProperCount, row.Downloaded));
            return EpisodeAcceptanceEvaluator.Evaluate([new("C1", parsed, LegacyHistory.StoredQuality(Hd)!, properCount)],
                new("Alpha", true, true, true, releases), new());
        }

        [Fact]
        public void AProperDownloadedAfterTheOriginalKeepsBothRecords()
        {
            using var fixture = new Fixture(OneDownload + "INSERT INTO episode_releases VALUES(3,1,'720p hdtv h264',1,1,'t',NULL);");

            var report = fixture.Assess();
            var (imported, store) = ImportInto(fixture);

            Assert.Equal((LegacyAssessmentVerdict.Ready, 2), (report.Readiness.Verdict, report.Readiness.Importable));
            var noted = Assert.Single(report.Diagnostics);
            Assert.Equal(("downloaded-proper-history", LegacyDiagnosticSeverity.Information, LegacyDiagnosticImpact.None, 1L, 3L, 1L),
                (noted.Code, noted.Severity, noted.Impact, noted.LegacySeriesId!.Value, noted.RowId!.Value, noted.Occurrences));
            Assert.Empty(report.RequiredChanges);
            Assert.Equal(LegacyImportOutcome.Completed, imported.Outcome);
            Assert.Equal([("S01E01", Hd, 0, true, "episode_releases:1"), ("S01E01", Hd, 1, true, "episode_releases:3")], History(store, "Alpha"));
            Assert.Empty(store.ImportConflicts(Owner, imported.RunId));
            // Both downloads are held: neither the original nor its proper is wanted again.
            Assert.Equal(StateReason.QualityDownloaded, Assert.Single(Decide(store, 0).Items).Reason);
            Assert.Equal(StateReason.QualityDownloaded, Assert.Single(Decide(store, 1).Items).Reason);
            fixture.AssertPredictionHolds(report);
        }

        [Fact]
        public void EveryProperCountKeepsItsDownloadedState()
        {
            using var fixture = new Fixture(OneDownload + """
                INSERT INTO episode_releases VALUES(3,1,'720p hdtv h264',1,1,'t',NULL),(4,1,'720p hdtv h264',2,1,'t',NULL),
                    (5,1,'720p hdtv h264',3,0,'t',NULL),(6,1,'unknown',0,0,'t',NULL);
                """);

            var report = fixture.Assess();
            var (_, store) = ImportInto(fixture);

            Assert.Equal(2L, report.Diagnostics.Single(item => item.Code == "downloaded-proper-history").Occurrences);
            Assert.Equal(
                [("S01E01", Hd, 0, true), ("S01E01", Hd, 1, true), ("S01E01", Hd, 2, true), ("S01E01", Hd, 3, false), ("S01E01", "unknown", 0, false)],
                History(store, "Alpha").Select(row => (row.Item1, row.Item2, row.Item3, row.Item4)));
            fixture.AssertPredictionHolds(report);
        }

        [Theory]
        [InlineData("720p hdtv h264")]
        [InlineData("720P HDTV H264")]
        public void RowsOfOneNativeKeyBecomeOneDownloadedRecord(string spelling)
        {
            // One row of the key is not downloaded: the record is downloaded when any row is.
            using var fixture = new Fixture(OneDownload +
                $"INSERT INTO episode_releases VALUES(3,1,'{spelling}',0,1,'t',NULL),(4,1,'{spelling}',0,0,'t',NULL);");

            var report = fixture.Assess();
            var (imported, store) = ImportInto(fixture);

            Assert.Equal(LegacyImportOutcome.Completed, imported.Outcome);
            var noted = Assert.Single(report.Diagnostics);
            Assert.Equal(("duplicate-downloaded-release", LegacyDiagnosticImpact.None, 1L), (noted.Code, noted.Impact, noted.Occurrences));
            Assert.Equal([("S01E01", Hd, 0, true, "episode_releases:1,3,4")], History(store, "Alpha"));
            Assert.Equal(1, report.Series[0].NativeReleaseRecords);
            // As Python FlexGet: that proper count is held, only a higher one is wanted.
            Assert.Equal(StateReason.QualityDownloaded, Assert.Single(Decide(store, 0).Items).Reason);
            Assert.Equal(StateReason.Proper, Assert.Single(Decide(store, 1).Items).Reason);
            fixture.AssertPredictionHolds(report);
        }

        [Fact]
        public void ReimportingDownloadedPropersChangesNothing()
        {
            using var fixture = new Fixture(OneDownload + "INSERT INTO episode_releases VALUES(3,1,'720p hdtv h264',1,1,'t',NULL),(4,1,'720p hdtv h264',1,1,'t',NULL);");
            var (_, store) = ImportInto(fixture);
            var first = History(store, "Alpha");

            var second = new LegacySeriesImporter(store).Import(Owner, fixture.LegacyPath);

            Assert.Equal((LegacyImportOutcome.Completed, 0), (second.Outcome, second.Counts.EpisodeRowsWritten));
            Assert.Equal(first, History(store, "Alpha"));
            Assert.Equal([("S01E01", Hd, 0, true, "episode_releases:1"), ("S01E01", Hd, 1, true, "episode_releases:3,4")], first);
        }

        [Theory]
        // Two episode rows claim one identifier: which one holds the history is not known.
        [InlineData("INSERT INTO series_episodes VALUES(9,'S01E01',1,1,'ep',1); INSERT INTO episode_releases VALUES(9,9,'720p hdtv h264',1,1,'t',NULL)",
            "duplicate-episode-identifier", "Conflicted")]
        // An identifier that disagrees with the numbers of its row.
        [InlineData("INSERT INTO series_episodes VALUES(9,'S01E01',1,2,'ep',1); INSERT INTO episode_releases VALUES(9,9,'720p hdtv h264',0,1,'t',NULL)",
            "malformed-episode", "Incomplete")]
        [InlineData("INSERT INTO episode_releases VALUES(9,1,'720p hdtv h264',1,2,'t',NULL)", "malformed-release", "Incomplete")]
        public void GenuineContradictionsAndUnusableDownloadsStillKeepTheSeriesBack(string sql, string code, string readiness)
        {
            using var fixture = new Fixture(OneDownload + sql);

            var report = fixture.Assess();
            var (_, store) = ImportInto(fixture);

            var alpha = report.Series[0];
            Assert.Equal(readiness, alpha.Readiness.ToString());
            Assert.Contains(code, alpha.Codes);
            Assert.Empty(History(store, "Alpha"));
            Assert.NotEmpty(History(store, "Beta"));
            fixture.AssertPredictionHolds(report);
        }

        private const string Orphan = "INSERT INTO series_seasons VALUES(9,'S09','season_pack',9,99);";

        [Theory]
        [InlineData("", "orphan-season-empty")]
        [InlineData("INSERT INTO season_releases VALUES(9,9,'unknown',0,0,'t',NULL),(10,9,'nonsense',0,0,'t',NULL)", "orphan-season-undownloaded")]
        // A link that is empty reaches no series either.
        [InlineData("UPDATE series_seasons SET series_id=NULL WHERE id=9", "orphan-season-empty")]
        public void AnOrphanSeasonWithoutADownloadIsExcludedAndStaysVisible(string sql, string code)
        {
            using var fixture = new Fixture(OneDownload + Orphan + sql);

            var report = fixture.Assess();
            var (imported, store) = ImportInto(fixture);

            Assert.Equal((LegacyAssessmentVerdict.Ready, true, 2), (report.Readiness.Verdict, report.Readiness.PassesPreflight, report.Readiness.Importable));
            var noted = Assert.Single(report.Diagnostics);
            Assert.Equal((code, LegacyDiagnosticImpact.None, null, 9L, 1L),
                (noted.Code, noted.Impact, noted.LegacySeriesId, noted.RowId!.Value, noted.Occurrences));
            var orphans = Assert.Single(report.Orphans);
            Assert.Equal((1L, 1L, 0L), (orphans.Rows, orphans.HarmlessRows, orphans.BlockingRows));
            Assert.Contains("orphan-seasons-excluded", report.Review);
            Assert.Empty(report.RequiredChanges);

            Assert.Equal(LegacyImportOutcome.Completed, imported.Outcome);
            Assert.Contains(imported.Issues, issue => issue.Code == code && issue.Kind == LegacyImportIssueKind.Information);
            // Only Beta's own season exists: nothing of the orphan was given to a series.
            Assert.Empty(store.SeasonHistory(Owner, store.ResolveSeries(Owner, "Alpha")!.Id));
            Assert.Equal([2], store.SeasonHistory(Owner, store.ResolveSeries(Owner, "Beta")!.Id).Select(season => season.Season));
            Assert.Equal([("S01E01", Hd, 0, true, "episode_releases:1")], History(store, "Alpha"));
            fixture.AssertPredictionHolds(report);
        }

        [Theory]
        [InlineData("INSERT INTO season_releases VALUES(9,9,'unknown',0,0,'t',NULL),(10,9,'unknown',0,1,'t',NULL)", "orphan-season-downloaded")]
        // A recorded download decides, whatever else is unreadable.
        [InlineData("INSERT INTO season_releases VALUES(9,9,'unknown',0,7,'t',NULL),(10,9,'unknown',0,1,'t',NULL)", "orphan-season-downloaded")]
        [InlineData("INSERT INTO season_releases VALUES(9,9,'unknown',0,7,'t',NULL)", "orphan-season-malformed")]
        [InlineData("INSERT INTO season_releases VALUES(9,9,'unknown',0,NULL,'t',NULL)", "orphan-season-malformed")]
        [InlineData("UPDATE series_seasons SET series_id='nonsense' WHERE id=9", "orphan-season")]
        [InlineData("INSERT INTO season_releases VALUES(9,77,'unknown',0,0,'t',NULL)", "orphan-season-release")]
        // The series row exists but cannot be read: the season is not an orphan to excuse.
        [InlineData("INSERT INTO series VALUES(99,NULL,NULL,NULL,NULL)", "orphan-season")]
        public void AnOrphanThatMightMatterStillBlocksTheSource(string sql, string code)
        {
            using var fixture = new Fixture(OneDownload + Orphan + sql);

            var report = fixture.Assess();
            var (imported, store) = ImportInto(fixture);

            Assert.Equal(LegacyAssessmentVerdict.Blocked, report.Readiness.Verdict);
            Assert.Contains(code, report.Readiness.GlobalBlockers);
            Assert.Contains(report.Diagnostics, item => item.Code == code && item.Impact == LegacyDiagnosticImpact.Source);
            Assert.Contains(report.RequiredChanges, change => change.Code == code);
            Assert.Equal(LegacyImportOutcome.SourceRejected, imported.Outcome);
            Assert.Empty(store.ListSeries(Owner));
        }

        [Fact]
        public void EveryOrphanSeasonIsCountedInItsOwnCategory()
        {
            using var fixture = new Fixture(OneDownload + """
                INSERT INTO series_seasons VALUES(5,'S01','season_pack',1,95),(6,'S02','season_pack',2,96),(7,'S03','season_pack',3,97),
                    (8,'S04','season_pack',4,98),(9,'S05','season_pack',5,98);
                INSERT INTO season_releases VALUES(5,6,'unknown',0,0,'t',NULL),(6,7,'unknown',0,1,'t',NULL),
                    (7,8,'unknown',0,0,'t',NULL),(8,9,'unknown',0,0,'t',NULL);
                """);

            var report = fixture.Assess();

            Assert.Equal(
                [("orphan-season-downloaded", 1L, 7L), ("orphan-season-empty", 1L, 5L), ("orphan-season-undownloaded", 3L, 6L)],
                report.Diagnostics.Select(item => (item.Code, item.Occurrences, item.RowId!.Value)));
            var orphans = Assert.Single(report.Orphans);
            Assert.Equal((5L, 4L, 1L), (orphans.Rows, orphans.HarmlessRows, orphans.BlockingRows));
            Assert.Equal(["orphan-season-downloaded"], report.Readiness.GlobalBlockers);
        }

        [Fact]
        public void OrphanSeasonsThatCouldNotBeJudgedStayBlocking()
        {
            using var fixture = new Fixture(OneDownload + Orphan + "INSERT INTO season_releases VALUES(9,9,'unknown',0,0,'t',NULL);");

            var report = fixture.Assess(new(fixture.LegacyPath, Limits: new() { SeasonReleaseRows = 1 }));

            Assert.Equal(LegacyAssessmentVerdict.Blocked, report.Readiness.Verdict);
            Assert.Contains("orphan-season", report.Readiness.GlobalBlockers);
            Assert.Contains("season-release-row-limit", report.Readiness.GlobalBlockers);
            Assert.Equal(1L, Assert.Single(report.Orphans).BlockingRows);
        }
    }
}
