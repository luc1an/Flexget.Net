using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The read-only assessment of synthetic legacy databases. Predictions are checked
    /// against what an import into an empty temporary store actually does.
    /// </summary>
    public sealed partial class LegacyImportAssessmentTests
    {
        private const string Owner = "owner-1";

        // Alpha: two episodes, a proper, an alias, a task and a downloaded pack of season 2.
        // Beta: one downloaded episode.
        private const string Library = """
            INSERT INTO series VALUES(1,'Alpha','alpha','ep',1),(2,'Beta','beta',NULL,NULL);
            INSERT INTO series_alternate_names VALUES(1,'Alpha Again','alpha again',1);
            INSERT INTO series_tasks VALUES(1,1,'tv'),(2,2,'tv');
            INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1),(2,'S01E02',1,2,'ep',1),(3,'S01E01',1,1,'ep',2);
            INSERT INTO episode_releases VALUES
                (1,1,'720p hdtv h264',0,0,'secret-title-a','http://secret-url'),
                (2,1,'720p hdtv h264',0,1,'secret-title-b','2020'),
                (3,1,'720p hdtv h264',1,0,'secret-title-c','2020'),
                (4,2,'unknown',0,0,'secret-title-d','2020'),
                (5,3,'720p hdtv h264',0,1,'secret-title-e','2020');
            INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1);
            INSERT INTO season_releases VALUES(1,1,'unknown',0,1,'secret-pack','2020');
            """;

        [Fact]
        public void AValidLibraryIsReadyAndItsStatisticsAreReported()
        {
            using var fixture = new Fixture(Library);

            var report = fixture.Assess();

            Assert.Equal((LegacyImportAssessment.ReportVersion, LegacyAssessmentVerdict.Ready),
                (report.ReportVersion, report.Readiness.Verdict));
            Assert.Equal(("captured", "consistent", "ok", "compatible", true),
                (report.Source.Snapshot, report.Source.Consistency, report.Source.Integrity, report.Source.Schema, report.Source.Readable));
            Assert.Equal(new FileInfo(fixture.LegacyPath).Length, report.Source.SizeBytes);
            Assert.Equal(new LegacyAssessmentLibrary(2, 1, 2, 3, 5, 2, 1, 1), report.Library);
            Assert.Equal((2, 2, 0, true, true), (report.Readiness.TotalSeries, report.Readiness.Importable, report.Readiness.Blocked,
                report.Readiness.PassesPreflight, report.Readiness.HistoryAssessed));
            var alpha = report.Series[0];
            Assert.Equal((1L, LegacySeriesReadiness.Ready, (LegacyImportSeriesStatus?)LegacyImportSeriesStatus.Completed, 4, 1, 3),
                (alpha.LegacySeriesId, alpha.Readiness, alpha.ExpectedImportStatus, alpha.Releases, alpha.DownloadedSeasonPacks, alpha.NativeReleaseRecords));
            Assert.Empty(report.Orphans);
            Assert.Empty(report.UnsupportedFeatures);
            Assert.Empty(report.RequiredChanges);
            Assert.Equal(("downloaded-season-pack", LegacyDiagnosticImpact.None),
                (Assert.Single(report.Diagnostics).Code, report.Diagnostics[0].Impact));
        }

        [Fact]
        public void AnEmptyLibraryIsReportedAsEmptyAndNotAsReady()
        {
            using var fixture = new Fixture("");

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.Empty, true, 0, "compatible"),
                (report.Readiness.Verdict, report.Readiness.PassesPreflight, report.Readiness.TotalSeries, report.Source.Schema));
            Assert.Contains("source-is-empty", report.Review);
            Assert.Contains("source-identity-unverified", report.Review);
        }

        [Fact]
        public void SeriesWithoutAnyReleaseAreReportedAsHoldingNoHistory()
        {
            using var fixture = new Fixture("INSERT INTO series VALUES(1,'Alpha','alpha',NULL,NULL);");

            var report = fixture.Assess();

            Assert.Equal(LegacyAssessmentVerdict.Ready, report.Readiness.Verdict);
            Assert.Contains("source-holds-no-history", report.Review);
        }

        [Fact]
        public void AForeignSchemaIsBlockedAndTheMissingPartsAreNamed()
        {
            using var fixture = new Fixture(null);
            fixture.Legacy("CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR); CREATE TABLE unrelated(id INTEGER);");

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.Blocked, "incompatible", "ok", true),
                (report.Readiness.Verdict, report.Source.Schema, report.Source.Integrity, report.Source.Readable));
            Assert.Contains("series.name_lower", report.Source.MissingSchema);
            Assert.Contains("episode_releases", report.Source.MissingSchema);
            Assert.Contains("legacy-schema-missing-series", report.Readiness.GlobalBlockers);
            Assert.Null(report.Library!.Episodes);
            Assert.Empty(report.Series);
            Assert.Contains(report.RequiredChanges, change => change.Code == "legacy-schema-missing-series");
        }

        [Theory]
        [InlineData("text", "source-not-sqlite")]
        [InlineData("missing", "source-not-found")]
        [InlineData("wal", "source-wal-mode")]
        public void AnUncapturableSourceSaysWhy(string kind, string code)
        {
            using var fixture = new Fixture(Library);
            if (kind == "text") File.WriteAllText(fixture.LegacyPath, new string('x', 4096));
            if (kind == "missing") File.Delete(fixture.LegacyPath);
            if (kind == "wal") fixture.Legacy("PRAGMA journal_mode=WAL; UPDATE series SET name=name;");

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.Blocked, "not-captured", "not-verified", false),
                (report.Readiness.Verdict, report.Source.Snapshot, report.Source.Consistency, report.Source.Readable));
            Assert.Null(report.Source.Fingerprint);
            Assert.Null(report.Library);
            Assert.Contains(code, report.Readiness.GlobalBlockers);
            Assert.Equal(kind != "missing", File.Exists(fixture.LegacyPath));
        }

        [Fact]
        public void ACorruptedDatabaseIsBlockedWithoutStatistics()
        {
            using var fixture = new Fixture(Library);
            var bytes = File.ReadAllBytes(fixture.LegacyPath);
            // Everything behind the first page, which holds the header and the schema.
            Array.Fill(bytes, (byte)0xA5, 4096, bytes.Length - 4096);
            File.WriteAllBytes(fixture.LegacyPath, bytes);

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.Blocked, "failed", false), (report.Readiness.Verdict, report.Source.Integrity, report.Source.Readable));
            Assert.Null(report.Library);
            Assert.NotEmpty(report.Readiness.GlobalBlockers);
            Assert.Equal(bytes, File.ReadAllBytes(fixture.LegacyPath));
        }

        [Fact]
        public void TheFingerprintIsTheHashOfTheSourceAndCanBeCompared()
        {
            using var fixture = new Fixture(Library);
            var expected = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fixture.LegacyPath)));

            var first = fixture.Assess();
            var again = fixture.Assess(new(fixture.LegacyPath, PreviousFingerprint: first.Source.Fingerprint));
            fixture.Legacy("UPDATE episode_releases SET downloaded=1 WHERE id=4");
            var changed = fixture.Assess(new(fixture.LegacyPath, PreviousFingerprint: first.Source.Fingerprint));

            Assert.Equal(expected, first.Source.Fingerprint);
            Assert.Null(first.Identity.SameAsPreviousAssessment);
            Assert.True(again.Identity.SameAsPreviousAssessment);
            Assert.False(changed.Identity.SameAsPreviousAssessment);
            Assert.Contains("source-differs-from-previous-assessment", changed.Review);
        }

        [Theory]
        [InlineData("INSERT INTO series_episodes VALUES(9,'S09E09',9,9,'ep',99)", "episodes-without-series", "orphan-episode", 99)]
        [InlineData("INSERT INTO episode_releases VALUES(9,98,'unknown',0,1,'t',NULL)", "episode-releases-without-episode", "orphan-release", 98)]
        [InlineData("INSERT INTO series_seasons VALUES(9,'S09','season_pack',9,97); INSERT INTO season_releases VALUES(9,9,'unknown',0,1,'t',NULL)", "seasons-without-series", "orphan-season-downloaded", 97)]
        [InlineData("INSERT INTO season_releases VALUES(9,96,'unknown',0,1,'t',NULL)", "season-releases-without-season", "orphan-season-release", 96)]
        [InlineData("INSERT INTO series_alternate_names VALUES(9,'Lost','lost',95)", "aliases-without-series", "orphan-alias", 95)]
        [InlineData("INSERT INTO series_tasks VALUES(9,94,'tv')", "task-associations-without-series", "orphan-task", 94)]
        public void EveryOrphanCategoryBlocksTheSourceAndIsCounted(string sql, string category, string code, long parent)
        {
            using var fixture = new Fixture(Library + sql);

            var report = fixture.Assess();

            var orphans = Assert.Single(report.Orphans);
            Assert.Equal((category, 1L, 0L, 0L, 1L, 9L), (orphans.Category, orphans.Rows, orphans.NullParentRows,
                orphans.ViaOrphanedParent, orphans.MissingParents, orphans.FirstRowId!.Value));
            Assert.Equal([parent], orphans.FirstMissingParentIds);
            Assert.Equal(LegacyAssessmentVerdict.Blocked, report.Readiness.Verdict);
            Assert.Equal([code], report.Readiness.GlobalBlockers);
            var diagnostic = Assert.Single(report.Diagnostics, item => item.Code == code);
            Assert.Equal((LegacyDiagnosticImpact.Source, null, 1L), (diagnostic.Impact, diagnostic.LegacySeriesId, diagnostic.Occurrences));
            // The series themselves are fine, but nothing can be imported while the source is.
            Assert.Equal((2, 2, 0, 2), (report.Readiness.TotalSeries, report.Readiness.Ready, report.Readiness.Importable, report.Readiness.Blocked));
            Assert.All(report.Series, series => Assert.Null(series.ExpectedImportStatus));
        }

        [Fact]
        public void ReleasesBehindAnOrphanedEpisodeAndRowsWithoutAParentAreDistinguished()
        {
            using var fixture = new Fixture(Library + """
                INSERT INTO series_episodes VALUES(9,'S09E09',9,9,'ep',99);
                INSERT INTO episode_releases VALUES(9,9,'unknown',0,1,'t',NULL),(10,NULL,'unknown',0,1,'t',NULL),(11,50,'unknown',0,1,'t',NULL);
                """);

            var report = fixture.Assess();

            var releases = report.Orphans.Single(item => item.Category == "episode-releases-without-episode");
            Assert.Equal((3L, 1L, 1L, 1L), (releases.Rows, releases.NullParentRows, releases.ViaOrphanedParent, releases.MissingParents));
            Assert.Equal([50L], releases.FirstMissingParentIds);
            Assert.Equal(releases.Rows, report.Diagnostics.Single(item => item.Code == "orphan-release").Occurrences);
        }

        [Theory]
        [InlineData("UPDATE series SET identified_by='date' WHERE id=2; UPDATE series_episodes SET identified_by='date' WHERE id=3", "date-identification", "Unsupported")]
        [InlineData("UPDATE series SET identified_by='sequence' WHERE id=2", "sequence-identification", "Unsupported")]
        [InlineData("UPDATE series SET identified_by='id' WHERE id=2", "other-identification", "Unsupported")]
        [InlineData("UPDATE series_episodes SET identified_by='special' WHERE id=3", "specials", "Unsupported")]
        [InlineData("UPDATE series_episodes SET identified_by='date' WHERE id=3", "mixed-episode-identification", "Conflicted")]
        [InlineData("UPDATE series SET name='Bêta', name_lower='bêta' WHERE id=2", "non-ascii-names", "Unsupported")]
        [InlineData("UPDATE series_episodes SET identifier='S09E09' WHERE id=3", "unsupported-identifier-formats", "Incomplete")]
        [InlineData("UPDATE episode_releases SET quality='nonsense' WHERE id=5", "unsupported-release-quality", "Incomplete")]
        [InlineData("UPDATE series SET begin_episode_id=1 WHERE id=2", "invalid-begin", "Conflicted")]
        public void ALimitationIsMeasuredAndKeepsOnlyItsSeriesBack(string sql, string category, string readiness)
        {
            // The stored mode of Beta is set where the case needs the episodes to disagree.
            var mode = category == "mixed-episode-identification" ? "UPDATE series SET identified_by='ep' WHERE id=2;" : "";
            using var fixture = new Fixture(Library + mode + sql);

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.Partial, 1, 1),
                (report.Readiness.Verdict, report.Readiness.Importable, report.Readiness.Blocked));
            Assert.Equal(readiness, report.Series.Single(series => series.LegacySeriesId == 2).Readiness.ToString());
            Assert.Equal(LegacySeriesReadiness.Ready, report.Series.Single(series => series.LegacySeriesId == 1).Readiness);
            Assert.Equal(1, report.UnsupportedFeatures.Single(feature => feature.Category == category).Series);
            Assert.All(report.Diagnostics.Where(item => item.LegacySeriesId == 2),
                item => Assert.Equal(LegacyDiagnosticImpact.Series, item.Impact));
            Assert.NotEmpty(report.RequiredChanges);
            fixture.AssertPredictionHolds(report);
        }

        [Theory]
        [InlineData("INSERT INTO series_alternate_names VALUES(5,'Beta','beta',1)")]
        [InlineData("INSERT INTO series_alternate_names VALUES(5,'Alpha Again','alpha again',2)")]
        public void AnAmbiguousNameConflictsEverySeriesClaimingIt(string sql)
        {
            using var fixture = new Fixture(Library + sql);

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.NoneImportable, 2, 0), (report.Readiness.Verdict, report.Readiness.Conflicted, report.Readiness.Importable));
            Assert.Equal(2, report.UnsupportedFeatures.Single(feature => feature.Category == "ambiguous-identity").Series);
            Assert.All(report.Series, series => Assert.Contains("ambiguous-series-name", series.Codes));
            fixture.AssertPredictionHolds(report);
        }

        [Fact]
        public void AMixedLibraryIsPredictedExactlyAsTheImporterBehaves()
        {
            using var fixture = new Fixture(Library + """
                INSERT INTO series VALUES(3,'Gämma','gämma',NULL,NULL),(4,'Delta','delta','date',NULL),(5,'Eta','eta',NULL,NULL),
                    (6,'Theta','theta',NULL,NULL),(7,'Iota','iota',NULL,NULL),(8,'Kappa','wrong',NULL,NULL);
                INSERT INTO series_episodes VALUES(5,'S01E01',1,1,'ep',5),(6,'S01E01',1,1,'ep',6),(7,'S01E01',1,1,'ep',6);
                INSERT INTO episode_releases VALUES(6,5,'nonsense',0,1,'t',NULL);
                """);

            var report = fixture.Assess();

            Assert.Equal(8, report.Readiness.TotalSeries);
            Assert.Equal((3, 1, 2, 2), (report.Readiness.Ready, report.Readiness.Incomplete, report.Readiness.Conflicted, report.Readiness.Unsupported));
            fixture.AssertPredictionHolds(report);
        }

        [Fact]
        public void AnExceededSeriesBoundKeepsThatSeriesBack()
        {
            using var fixture = new Fixture(Library);

            var report = fixture.Assess(new(fixture.LegacyPath, Limits: new() { EpisodesPerSeries = 1 }));

            var alpha = report.Series.Single(series => series.LegacySeriesId == 1);
            Assert.Equal((true, LegacySeriesReadiness.Incomplete, 0), (alpha.ExceedsLimits, alpha.Readiness, alpha.Releases));
            Assert.Equal((1, 1, LegacyAssessmentVerdict.Partial), (report.Readiness.ExceedingLimits, report.Readiness.Importable, report.Readiness.Verdict));
            Assert.Equal(1, report.Limits.EpisodesPerSeries);
            // The raw statistics are not cut by the bound.
            Assert.Equal(5, report.Library!.EpisodeReleases);
        }

        [Theory]
        [InlineData("series-limit")]
        [InlineData("release-row-limit")]
        public void AnExceededSourceBoundBlocksTheSourceAndSaysSo(string code)
        {
            using var fixture = new Fixture(Library);
            var limits = code == "series-limit" ? new LegacyExtractionLimits { Series = 1 } : new() { ReleaseRows = 2 };

            var report = fixture.Assess(new(fixture.LegacyPath, Limits: limits));

            Assert.Equal((LegacyAssessmentVerdict.Blocked, false), (report.Readiness.Verdict, report.Readiness.HistoryAssessed));
            Assert.Contains(code, report.Readiness.GlobalBlockers);
            Assert.All(report.Series, series => Assert.Equal(LegacySeriesReadiness.Unknown, series.Readiness));
            Assert.Equal((2L, 5L), (report.Library!.Series!.Value, report.Library.EpisodeReleases!.Value));
        }

        [Fact]
        public void CancellationLeavesNoReport()
        {
            using var fixture = new Fixture(Library);
            using var before = new CancellationTokenSource();
            before.Cancel();
            using var during = new CancellationTokenSource();

            Assert.ThrowsAny<OperationCanceledException>(() => LegacyImportAssessment.Assess(new(fixture.LegacyPath), before.Token));
            Assert.ThrowsAny<OperationCanceledException>(() =>
                LegacyImportAssessment.Assess(new(fixture.LegacyPath), during.Token, during.Cancel));
        }

        [Fact]
        public void ASourceChangedDuringTheAssessmentIsBlocked()
        {
            using var fixture = new Fixture(Library);
            var original = fixture.Assess().Source.Fingerprint;

            var report = LegacyImportAssessment.Assess(new(fixture.LegacyPath),
                beforeVerify: () => fixture.Legacy("UPDATE episode_releases SET downloaded=1 WHERE id=4"));

            Assert.Equal(("changed", LegacyAssessmentVerdict.Blocked), (report.Source.Consistency, report.Readiness.Verdict));
            Assert.Equal(original, report.Source.Fingerprint);
            Assert.Contains("mounted-history-changed-during-simulation", report.Readiness.GlobalBlockers);
            // The statistics describe the captured bytes, not the changed file.
            Assert.Equal(2, report.Library!.DownloadedReleases);
        }

        [Fact]
        public void ReportsAreDeterministicAndSerializeToTheDocumentedShape()
        {
            using var fixture = new Fixture(Library + """
                INSERT INTO series VALUES(3,'Gämma','gämma',NULL,NULL);
                INSERT INTO series_tasks VALUES(9,94,'secret-task');
                UPDATE episode_releases SET quality='nonsense' WHERE id=5;
                """);

            var first = LegacyAssessmentCommand.Serialize(fixture.Assess() with { Execution = new(0) });
            var second = LegacyAssessmentCommand.Serialize(fixture.Assess() with { Execution = new(0) });

            Assert.Equal(first, second);
            foreach (var secret in new[] { "secret", "Alpha", "Beta", "Gämma", "G\\u00E4mma", "alpha", "legacy.sqlite", "nonsense" })
                Assert.DoesNotContain(secret, first);
            using var json = JsonDocument.Parse(first);
            var root = json.RootElement;
            Assert.Equal(
                ["reportVersion", "source", "library", "orphans", "readiness", "identity", "review", "requiredChanges",
                 "unsupportedFeatures", "series", "diagnostics", "limits", "execution"],
                root.EnumerateObject().Select(property => property.Name));
            Assert.Equal("blocked", root.GetProperty("readiness").GetProperty("verdict").GetString());
            Assert.Equal("series", root.GetProperty("diagnostics").EnumerateArray().Last().GetProperty("impact").GetString());
            Assert.False(root.GetProperty("identity").GetProperty("verified").GetBoolean());
            // Source findings first, then series findings by id.
            var ids = root.GetProperty("diagnostics").EnumerateArray()
                .Select(item => item.GetProperty("legacySeriesId") is { ValueKind: JsonValueKind.Number } id ? id.GetInt64() : -1).ToArray();
            Assert.Equal(ids.Order(), ids);
        }

        [Fact]
        public void NothingIsWrittenToTheSourceOrTheNativeState()
        {
            using var fixture = new Fixture(Library);
            fixture.Import();
            var legacy = File.ReadAllBytes(fixture.LegacyPath);
            var state = File.ReadAllBytes(fixture.StatePath);
            var written = File.GetLastWriteTimeUtc(fixture.LegacyPath);
            var files = fixture.Files();

            var report = fixture.Assess(new(fixture.LegacyPath, fixture.StatePath, Owner));

            Assert.Equal("consulted", report.Identity.ImportHistory);
            Assert.Equal(legacy, File.ReadAllBytes(fixture.LegacyPath));
            Assert.Equal(written, File.GetLastWriteTimeUtc(fixture.LegacyPath));
            Assert.Equal(state, File.ReadAllBytes(fixture.StatePath));
            Assert.Equal(files, fixture.Files());
        }

        [Fact]
        public void TheSourceIsInspectedThroughAPrivateReadOnlyCopyThatIsRemoved()
        {
            using var fixture = new Fixture(Library);
            string? copy = null;

            LegacySeriesExtractor.Extract(fixture.LegacyPath, inspect: db =>
            {
                copy = db.DataSource;
                using var write = db.CreateCommand();
                write.CommandText = "DELETE FROM series";
                Assert.Throws<SqliteException>(() => write.ExecuteNonQuery());
            });

            Assert.NotEqual(Path.GetFullPath(fixture.LegacyPath), Path.GetFullPath(copy!));
            Assert.False(File.Exists(copy));
        }

        [Theory]
        [InlineData("DELETE FROM native_schema_meta")]
        [InlineData("UPDATE native_schema_meta SET version=2")]
        [InlineData("PRAGMA journal_mode=WAL")]
        public void AnUnusableStateDatabaseIsReportedAndLeftAlone(string damage)
        {
            using var fixture = new Fixture(Library);
            fixture.Open();
            using (var db = new SqliteConnection($"Data Source={fixture.StatePath};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = damage;
                command.ExecuteNonQuery();
            }
            var state = File.ReadAllBytes(fixture.StatePath);
            var files = fixture.Files();

            var report = fixture.Assess(new(fixture.LegacyPath, fixture.StatePath, Owner));

            Assert.Equal(("unavailable", "not-checked", LegacyAssessmentVerdict.Ready),
                (report.Identity.ImportHistory, report.Identity.Status, report.Readiness.Verdict));
            Assert.Contains("native-history-unavailable", report.Review);
            Assert.Equal(state, File.ReadAllBytes(fixture.StatePath));
            Assert.Equal(files, fixture.Files());
        }

        [Fact]
        public void WithoutAStateDatabaseTheImportHistoryIsNotConsultedAndNoneIsCreated()
        {
            using var fixture = new Fixture(Library);
            var files = fixture.Files();

            var report = fixture.Assess();

            Assert.Equal(("not-consulted", "not-checked", false), (report.Identity.ImportHistory, report.Identity.Status, report.Identity.Verified));
            Assert.Contains("native-history-not-consulted", report.Review);
            Assert.Equal(files, fixture.Files());

            var absent = fixture.Assess(new(fixture.LegacyPath, fixture.StatePath, Owner));
            Assert.Equal("unavailable", absent.Identity.ImportHistory);
            Assert.Equal(files, fixture.Files());
        }

        [Fact]
        public void AStateWithoutImportsReportsNoPreviousImport()
        {
            using var fixture = new Fixture(Library);
            fixture.Open();

            var report = fixture.Assess(new(fixture.LegacyPath, fixture.StatePath, Owner));

            Assert.Equal(("consulted", "no-previous-import", 0, 0, 0), (report.Identity.ImportHistory, report.Identity.Status,
                report.Identity.PreviousRuns!.Value, report.Identity.ImportedSeries!.Value, report.Identity.ImportedSeriesAbsentFromSource!.Value));
        }

        [Fact]
        public void EarlierImportsIdentifyTheSnapshotWithoutMakingItTrusted()
        {
            using var fixture = new Fixture(Library);
            var run = fixture.Import();
            var request = new LegacyAssessmentRequest(fixture.LegacyPath, fixture.StatePath, Owner);

            var same = fixture.Assess(request);
            var other = fixture.Assess(request with { Owner = "owner-2" });
            // A different but structurally valid library, as a wrong source would be.
            fixture.Legacy("""
                DELETE FROM series; DELETE FROM series_alternate_names; DELETE FROM series_tasks; DELETE FROM series_episodes;
                DELETE FROM episode_releases; DELETE FROM series_seasons; DELETE FROM season_releases;
                INSERT INTO series VALUES(1,'Alpha Again','alpha again',NULL,NULL);
                """);
            var wrong = fixture.Assess(request);

            Assert.Equal(run.SourceFingerprint, same.Identity.LatestCompletedFingerprint);
            Assert.Equal(("same-as-latest-completed-import", 1, 1, 2, 0, false), (same.Identity.Status, same.Identity.RunsWithSameFingerprint!.Value,
                same.Identity.CompletedRunsWithSameFingerprint!.Value, same.Identity.ImportedSeries!.Value,
                same.Identity.ImportedSeriesAbsentFromSource!.Value, same.Identity.Verified));
            Assert.Contains("source-identity-unverified", same.Review);
            Assert.Equal(("no-previous-import", 0), (other.Identity.Status, other.Identity.ImportedSeries!.Value));
            // Alpha is still reached through its alias; Beta is gone.
            Assert.Equal(("differs-from-previous-runs", 1), (wrong.Identity.Status, wrong.Identity.ImportedSeriesAbsentFromSource!.Value));
            Assert.Contains("imported-series-absent-from-source", wrong.Review);
            var actual = fixture.Import();
            Assert.Equal(1, actual.Series.Count(series => series.Issues.Any(issue => issue.Code == "series-missing-from-source")));
        }

        [Fact]
        public void ALibraryOfSeveralThousandRecordsIsAssessed()
        {
            using var fixture = new Fixture("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<200)
                INSERT INTO series SELECT i,'Show '||i,'show '||i,'ep',NULL FROM n;
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<9999)
                INSERT INTO series_episodes SELECT i+1,printf('S01E%02d',i/200+1),1,i/200+1,'ep',i%200+1 FROM n;
                INSERT INTO episode_releases SELECT id,id,'720p hdtv h264',0,1,'t',NULL FROM series_episodes;
                """);

            var report = fixture.Assess();

            Assert.Equal((LegacyAssessmentVerdict.Ready, 200, 200), (report.Readiness.Verdict, report.Readiness.TotalSeries, report.Readiness.Importable));
            Assert.Equal((10_000L, 10_000L, 10_000L), (report.Library!.Episodes!.Value, report.Library.EpisodeReleases!.Value, report.Library.DownloadedReleases!.Value));
            Assert.All(report.Series, series => Assert.Equal(50, series.NativeReleaseRecords));
        }

        [Fact]
        public void TheCommandWritesOnlyANewReportAndReturnsTheVerdict()
        {
            using var fixture = new Fixture(Library);
            var source = File.ReadAllBytes(fixture.LegacyPath);
            var first = Path.Combine(fixture.Folder, "first.json");
            using var output = new StringWriter();
            using var error = new StringWriter();
            int Run(params string[] args) => LegacyAssessmentCommand.Run(args, output, error);

            Assert.Equal(LegacyAssessmentCommand.Ready, Run("--database", fixture.LegacyPath, "--report", first));
            Assert.Contains("Verdict: Ready", output.ToString());
            Assert.Contains("\"verdict\": \"ready\"", File.ReadAllText(first));
            // Never over an existing file, the source least of all.
            Assert.Equal(LegacyAssessmentCommand.Failed, Run("--database", fixture.LegacyPath, "--report", first));
            Assert.Equal(LegacyAssessmentCommand.Failed, Run("--database", fixture.LegacyPath, "--report", fixture.LegacyPath));
            Assert.Equal(source, File.ReadAllBytes(fixture.LegacyPath));

            output.GetStringBuilder().Clear();
            Assert.Equal(LegacyAssessmentCommand.Ready, Run("--database", fixture.LegacyPath, "--compare", first, "--report", "-"));
            using (var json = JsonDocument.Parse(output.ToString()))
                Assert.True(json.RootElement.GetProperty("identity").GetProperty("sameAsPreviousAssessment").GetBoolean());

            fixture.Legacy("UPDATE episode_releases SET quality='nonsense' WHERE id=5");
            Assert.Equal(LegacyAssessmentCommand.ReviewNeeded, Run("--database", fixture.LegacyPath));
            fixture.Legacy("INSERT INTO series_tasks VALUES(9,94,'tv')");
            Assert.Equal(LegacyAssessmentCommand.Blocked, Run("--database", fixture.LegacyPath));
            Assert.Equal(LegacyAssessmentCommand.Failed, Run("--database", fixture.LegacyPath, "--state", fixture.StatePath));
            Assert.Equal(LegacyAssessmentCommand.Failed, Run());
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Equal(LegacyAssessmentCommand.Cancelled,
                LegacyAssessmentCommand.Run(["--database", fixture.LegacyPath], output, error, cancelled.Token));
            Assert.False(File.Exists(fixture.StatePath));
        }

        [Fact]
        public void TheCommandAcceptsPathsThatClimbOutOfAFolder()
        {
            using var fixture = new Fixture(Library);
            Directory.CreateDirectory(Path.Combine(fixture.Folder, "work"));
            var climbing = Path.Combine(fixture.Folder, "work", "..");
            using var output = new StringWriter();
            using var error = new StringWriter();

            var code = LegacyAssessmentCommand.Run(["--database", Path.Combine(climbing, "legacy.sqlite"),
                "--report", Path.Combine(climbing, "report.json")], output, error);

            Assert.Equal((LegacyAssessmentCommand.Ready, ""), (code, error.ToString()));
            Assert.True(File.Exists(Path.Combine(fixture.Folder, "report.json")));
        }

        private sealed class Fixture : IDisposable
        {
            public string Folder { get; } = Path.Combine(Path.GetTempPath(), "flexget-legacy-assessment-" + Guid.NewGuid().ToString("N"));
            public string LegacyPath => Path.Combine(Folder, "legacy.sqlite");
            public string StatePath => Path.Combine(Folder, "state.sqlite");

            /// <param name="rows">The rows of the series schema, or null for no schema at all.</param>
            public Fixture(string? rows)
            {
                Directory.CreateDirectory(Folder);
                if (rows is null) return;
                Legacy("""
                    CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR, identified_by VARCHAR, begin_episode_id INTEGER);
                    CREATE TABLE series_alternate_names(id INTEGER PRIMARY KEY, alt_name VARCHAR, alt_name_normalized VARCHAR, series_id INTEGER);
                    CREATE TABLE series_tasks(id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                    CREATE TABLE series_episodes(id INTEGER PRIMARY KEY, identifier VARCHAR, season INTEGER, number INTEGER, identified_by VARCHAR, series_id INTEGER);
                    CREATE TABLE episode_releases(id INTEGER PRIMARY KEY, episode_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    CREATE TABLE series_seasons(id INTEGER PRIMARY KEY, identifier VARCHAR, identified_by VARCHAR, season INTEGER, series_id INTEGER);
                    CREATE TABLE season_releases(id INTEGER PRIMARY KEY, season_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    """ + rows);
            }

            public void Legacy(string sql)
            {
                using var db = new SqliteConnection($"Data Source={LegacyPath};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            public NativeStateStore Open(string? statePath = null) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_STATE_DB"] = statePath ?? StatePath,
                ["FLEXGET_AUTH_DB"] = Path.Combine(Folder, "auth.sqlite")
            }).Build(), TimeProvider.System);

            public LegacyImportReport Import() => new LegacySeriesImporter(Open()).Import(Owner, LegacyPath);

            public LegacyAssessmentReport Assess(LegacyAssessmentRequest? request = null) =>
                LegacyImportAssessment.Assess(request ?? new(LegacyPath));

            /// <summary>An import into an empty store reports every series as predicted.</summary>
            public void AssertPredictionHolds(LegacyAssessmentReport report)
            {
                var actual = new LegacySeriesImporter(Open(Path.Combine(Folder, "prediction.sqlite"))).Import(Owner, LegacyPath);
                Assert.Equal(report.Series.Select(series => (series.LegacySeriesId, series.ExpectedImportStatus!.Value)),
                    actual.Series.Select(series => (series.LegacyId!.Value, series.Status)));
                Assert.Equal(report.Readiness.Importable, actual.Completed);
            }

            public string[] Files() => Directory.GetFiles(Folder).Order(StringComparer.Ordinal).ToArray();

            public void Dispose()
            {
                try { Directory.Delete(Folder, recursive: true); } catch (IOException) { }
            }
        }
    }
}
