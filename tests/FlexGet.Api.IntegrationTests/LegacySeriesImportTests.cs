using System.Security.Cryptography;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The import of synthetic legacy databases into temporary native stores. Every test
    /// checks the stored state, not only the report.
    /// </summary>
    public sealed partial class LegacySeriesImportTests
    {
        private const string Owner = "owner-1";
        private const string Other = "owner-2";
        private const string Quality = "720p hdtv h264";

        // Alpha: S01E01 downloaded, with a second row of the same key; S01E02 not downloaded;
        // a proper of S01E01; a downloaded pack of season 2. Beta: one downloaded episode.
        private const string Library = """
            INSERT INTO series VALUES(1,'Alpha','alpha','ep',1),(2,'Beta','beta',NULL,NULL);
            INSERT INTO series_alternate_names VALUES(1,'Alpha Again','alpha again',1);
            INSERT INTO series_tasks VALUES(1,1,'tv'),(2,2,'tv');
            INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1),(2,'S01E02',1,2,'ep',1),(3,'S01E01',1,1,'ep',2);
            INSERT INTO episode_releases VALUES
                (1,1,'720p hdtv h264',0,0,'secret-title-a','2020'),
                (2,1,'720p hdtv h264',0,1,'secret-title-b','2020'),
                (3,1,'720p hdtv h264',1,0,'secret-title-c','2020'),
                (4,2,'unknown',0,0,'secret-title-d','2020'),
                (5,3,'720p hdtv h264',0,1,'secret-title-e','2020');
            INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1);
            INSERT INTO season_releases VALUES(1,1,'unknown',0,1,'secret-pack','2020');
            """;

        [Fact]
        public void AValidLibraryIsImportedAndCompleted()
        {
            using var fixture = new Fixture(Library);
            var before = SHA256.HashData(File.ReadAllBytes(fixture.LegacyPath));

            var report = fixture.Import();

            Assert.Equal((LegacyImportOutcome.Completed, "completed", 2), (report.Outcome, report.RunStatus, report.Completed));
            var alpha = fixture.Series("Alpha");
            Assert.Equal((NativeHistoryState.Complete, "ep", "S01E01", LegacySeriesImporter.Origin),
                (alpha.HistoryState, alpha.Identification, alpha.BeginIdentifier, alpha.Origin));
            Assert.Equal(alpha.Id, fixture.Store.ResolveSeries(Owner, "Alpha Again")!.Id);
            Assert.Equal(["tv"], fixture.Store.SeriesTasks(Owner, alpha.Id));
            Assert.Equal(
                [("S01E01", Quality, 0, NativeEpisodeState.Downloaded), ("S01E01", Quality, 1, NativeEpisodeState.Discovered),
                 ("S01E02", "unknown", 0, NativeEpisodeState.Discovered)],
                fixture.Episodes("Alpha"));
            var merged = fixture.Store.EpisodeHistory(Owner, alpha.Id)[0];
            Assert.Equal(("episode_releases:1,2", report.RunId, LegacySeriesImporter.Origin), (merged.Provenance, merged.ImportRun, merged.Origin));
            // The pack is season evidence only: season 2 has no episode.
            var pack = Assert.Single(fixture.Store.SeasonHistory(Owner, alpha.Id));
            Assert.Equal((2, true, report.RunId), (pack.Season, pack.PackDownloaded, pack.ImportRun));
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);

            var run = fixture.Store.GetImportRun(Owner, report.RunId)!;
            Assert.Equal((2, 2, 5, 4), (run.SeriesRead, run.SeriesWritten, run.EpisodesRead, run.EpisodesWritten));
            Assert.Equal("sha256:" + Convert.ToHexStringLower(before), run.SourceFingerprint);
            Assert.Equal(new LegacyImportCounts(2, 2, 5, 4, 1, 1, 0), report.Counts);
            Assert.DoesNotContain("secret", run.Report);
            Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(report.Series));
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.LegacyPath)));
        }

        [Fact]
        public void AVerifiedEmptyHistoryIsCompleted()
        {
            using var fixture = new Fixture("INSERT INTO series VALUES(1,'Alpha','alpha',NULL,NULL);");

            fixture.Import();

            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            Assert.Empty(fixture.Episodes("Alpha"));
        }

        [Fact]
        public void AnIdenticalImportChangesNoRecordAndKeepsTheIdentities()
        {
            using var fixture = new Fixture(Library);
            var first = fixture.Import();
            var rows = fixture.Dump();
            var alpha = fixture.Series("Alpha").Id;
            var revision = fixture.Store.ReadEvidenceRevision(Owner);

            var second = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, second.Outcome);
            Assert.NotEqual(first.RunId, second.RunId);
            Assert.Equal(first.SourceFingerprint, second.SourceFingerprint);
            Assert.Equal(rows, fixture.Dump());
            Assert.Equal(alpha, fixture.Series("Alpha").Id);
            Assert.Equal((0, 0), (second.Counts.EpisodeRowsWritten, second.Counts.SeasonRowsWritten));
            // Each series went through pending and back to complete, and nothing else changed.
            Assert.Equal(revision + 4, fixture.Store.ReadEvidenceRevision(Owner));
        }

        [Fact]
        public void ANewerSourceAddsHistoryAndAdvancesADownload()
        {
            using var fixture = new Fixture(Library);
            var first = fixture.Import();
            fixture.Legacy("""
                UPDATE episode_releases SET downloaded=1 WHERE id=4;
                INSERT INTO series_episodes VALUES(4,'S01E03',1,3,'ep',1);
                INSERT INTO episode_releases VALUES(6,4,'720p hdtv h264',0,1,'t','2021');
                INSERT INTO series_alternate_names VALUES(2,'Alpha Newer','alpha newer',1);
                INSERT INTO series_tasks VALUES(3,1,'tv-new');
                """);

            var second = fixture.Import();

            Assert.NotEqual(first.SourceFingerprint, second.SourceFingerprint);
            Assert.Equal(LegacyImportOutcome.Completed, second.Outcome);
            Assert.Contains(("S01E02", "unknown", 0, NativeEpisodeState.Downloaded), fixture.Episodes("Alpha"));
            Assert.Contains(("S01E03", Quality, 0, NativeEpisodeState.Downloaded), fixture.Episodes("Alpha"));
            Assert.Equal(4, fixture.Episodes("Alpha").Length);
            Assert.NotNull(fixture.Store.ResolveSeries(Owner, "Alpha Newer"));
            Assert.Equal(["tv", "tv-new"], fixture.Store.SeriesTasks(Owner, fixture.Series("Alpha").Id));
        }

        [Fact]
        public void RemovedAliasesTasksAndUndownloadedRowsAreKept()
        {
            using var fixture = new Fixture(Library);
            fixture.Import();
            fixture.Legacy("DELETE FROM series_alternate_names; DELETE FROM series_tasks WHERE series_id=1; DELETE FROM episode_releases WHERE id=3;");

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            var alpha = report.Series.Single(series => series.LegacyId == 1);
            Assert.Contains(alpha.Issues, issue => issue.Code == "retained-release");
            Assert.Contains(alpha.Issues, issue => issue.Code == "retained-name-or-task");
            Assert.Equal(3, fixture.Episodes("Alpha").Length);
            Assert.NotNull(fixture.Store.ResolveSeries(Owner, "Alpha Again"));
            Assert.Equal(["tv"], fixture.Store.SeriesTasks(Owner, fixture.Series("Alpha").Id));
        }

        [Theory]
        [InlineData("DELETE FROM episode_releases WHERE id=2", "downloaded-release-not-in-source")]
        [InlineData("UPDATE episode_releases SET downloaded=0 WHERE id=2", "downloaded-release-not-in-source")]
        [InlineData("UPDATE season_releases SET downloaded=0", "season-pack-not-in-source")]
        [InlineData("DELETE FROM season_releases; DELETE FROM series_seasons", "season-pack-not-in-source")]
        public void MissingDownloadEvidenceIsAConflictAndNothingIsRemoved(string change, string code)
        {
            using var fixture = new Fixture(Library);
            fixture.Import();
            var rows = fixture.Dump();
            fixture.Legacy(change);

            var report = fixture.Import();

            Assert.Equal((LegacyImportOutcome.Partial, "completed"), (report.Outcome, report.RunStatus));
            Assert.Equal(NativeHistoryState.Conflicted, fixture.Series("Alpha").HistoryState);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
            Assert.Equal(rows, fixture.Dump());
            Assert.Equal(code, Assert.Single(fixture.Store.ImportConflicts(Owner, report.RunId)).Kind);
        }

        [Fact]
        public void ASeriesThatDisappearsIsConflictedAndRecoversWhenItReturns()
        {
            using var fixture = new Fixture(Library);
            fixture.Import();
            var rows = fixture.Dump();
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("DELETE FROM series WHERE id=2; DELETE FROM series_tasks WHERE series_id=2; DELETE FROM series_episodes WHERE id=3; DELETE FROM episode_releases WHERE id=5;");

            var report = fixture.Import();

            Assert.Equal(NativeHistoryState.Conflicted, fixture.Series("Beta").HistoryState);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            Assert.Equal(rows, fixture.Dump());
            Assert.Equal("series-missing-from-source", Assert.Single(fixture.Store.ImportConflicts(Owner, report.RunId)).Kind);

            File.WriteAllBytes(fixture.LegacyPath, original);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
        }

        [Theory]
        [InlineData("UPDATE series SET identified_by='date' WHERE id=2; UPDATE series_episodes SET identified_by='date' WHERE id=3", "Incomplete")]
        [InlineData("UPDATE series SET identified_by='sequence' WHERE id=2", "Incomplete")]
        [InlineData("UPDATE episode_releases SET quality='nonsense' WHERE id=5", "Incomplete")]
        [InlineData("INSERT INTO series_episodes VALUES(9,'S01E01',1,1,'ep',2)", "Conflicted")]
        public void AnUnusableSeriesIsIsolatedFromTheOthers(string defect, string expected)
        {
            using var fixture = new Fixture(Library + defect);

            var report = fixture.Import();

            Assert.Equal((LegacyImportOutcome.Partial, "completed"), (report.Outcome, report.RunStatus));
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            Assert.Equal(expected, fixture.Series("Beta").HistoryState.ToString());
            // Evidence that is not complete is not written.
            Assert.Empty(fixture.Episodes("Beta"));
        }

        [Fact]
        public void AnUnsupportedNameIsSkipped()
        {
            using var fixture = new Fixture(Library + "UPDATE series SET name='Béta', name_lower='béta' WHERE id=2;");

            var report = fixture.Import();

            Assert.Equal(1, report.Skipped);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            Assert.Single(fixture.Store.ListSeries(Owner));
        }

        // ---------- Preflight: a rejected source changes no native state ----------

        // Each change also alters the readable history, so that a rejection which still
        // wrote or acquired anything would show.
        private const string NewerHistory = "UPDATE episode_releases SET downloaded=1 WHERE id=4; UPDATE series SET begin_episode_id=2 WHERE id=1; ";

        [Theory]
        [InlineData("INSERT INTO series_episodes VALUES(9,'S09E09',9,9,'ep',99)", "orphan-episode")]
        [InlineData("INSERT INTO episode_releases VALUES(9,99,'unknown',0,1,'t',NULL)", "orphan-release")]
        [InlineData("INSERT INTO series_seasons VALUES(9,'S09','season_pack',9,99); INSERT INTO season_releases VALUES(9,9,'unknown',0,1,'t',NULL)", "orphan-season-downloaded")]
        [InlineData("INSERT INTO season_releases VALUES(9,99,'unknown',0,1,'t',NULL)", "orphan-season-release")]
        [InlineData("INSERT INTO series_alternate_names VALUES(9,'Lost','lost',99)", "orphan-alias")]
        [InlineData("INSERT INTO series_tasks VALUES(9,99,'tv')", "orphan-task")]
        [InlineData("DROP TABLE episode_releases", "legacy-schema-missing-episode-releases")]
        [InlineData("DROP TABLE series_tasks", "legacy-schema-missing-series-tasks")]
        [InlineData("INSERT INTO series VALUES(9,NULL,NULL,NULL,NULL)", "malformed-series-identity")]
        public void ARejectedSourceChangesNoNativeState(string defect, string code)
        {
            using var fixture = Verified();
            fixture.Legacy(NewerHistory + defect);

            AssertRejected(fixture, code, () => fixture.Import());
        }

        [Fact]
        public void ACorruptedSourceChangesNoNativeState()
        {
            using var fixture = Verified();
            File.WriteAllBytes(fixture.LegacyPath, new byte[4096]);

            var report = AssertRejected(fixture, "standalone-history-snapshot-required", () => fixture.Import());

            Assert.Null(report.SourceFingerprint);
        }

        [Theory]
        [InlineData("series-limit")]
        [InlineData("release-row-limit")]
        [InlineData("season-row-limit")]
        public void ASourceOverABoundChangesNoNativeState(string code)
        {
            using var fixture = Verified();
            fixture.Legacy(NewerHistory + "INSERT INTO series_seasons VALUES(2,'S03','season_pack',3,1)");
            var limits = code switch
            {
                "series-limit" => new LegacyExtractionLimits { Series = 1 },
                "release-row-limit" => new() { ReleaseRows = 2 },
                _ => new() { SeasonRows = 1 }
            };

            AssertRejected(fixture, code, () => fixture.Importer.Import(Owner, fixture.LegacyPath, limits: limits));
        }

        [Fact]
        public void ARejectedSourceRegistersNothingInAnEmptyStore()
        {
            using var fixture = new Fixture(Library + "INSERT INTO series_tasks VALUES(9,99,'tv')");
            var before = fixture.NativeState();

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.SourceRejected, report.Outcome);
            Assert.Equal(before, fixture.NativeState());
        }

        [Fact]
        public void ACompleteSeriesKeepsItsAuthorityAfterARejection()
        {
            using var fixture = new Fixture(Library);
            var verified = fixture.Import().RunId;
            var alpha = fixture.Series("Alpha").Id;
            fixture.Legacy("INSERT INTO series_tasks VALUES(9,99,'tv')");

            fixture.Import();

            Assert.True(fixture.Store.HoldsAuthority(Owner, verified, alpha));
            Assert.Equal(NativeHistoryState.Complete, fixture.Store.MarkHistoryComplete(Owner, alpha, verified).HistoryState);
        }

        [Fact]
        public void ASourceChangedAfterPreflightLeavesAcquiredSeriesIncomplete()
        {
            using var fixture = Verified();

            var report = fixture.Import(observe: (stage, legacy) =>
            {
                if (stage == LegacyImportStage.SeriesAcquiring && legacy == 1) fixture.Legacy(NewerHistory);
            });

            Assert.Equal((LegacyImportOutcome.SourceRejected, "failed", 0), (report.Outcome, report.RunStatus, report.Completed));
            Assert.Contains(report.Issues, issue => issue.Code == "source-changed");
            // Unlike a preflight rejection, the series had already been acquired.
            Assert.NotEmpty(fixture.Store.ImportSeries(Owner, report.RunId));
            Assert.Equal(NativeHistoryState.Incomplete, fixture.Series("Alpha").HistoryState);
            Assert.Equal(NativeSeriesLifecycle.Identified, fixture.Series("Alpha").Lifecycle);
        }

        // ---------- Missing series: only those with a legacy association ----------

        [Fact]
        public void ANativeSeriesWithoutLegacyProvenanceIsNeverTouched()
        {
            using var fixture = new Fixture("");
            var complete = CompleteNatively(fixture, "Gamma");
            var history = fixture.Store.RegisterSeries(Owner, "Delta").Id;
            fixture.Store.RecordEpisode(Owner, history, "S01E01", Quality, 0, NativeEpisodeState.Downloaded, "native");
            fixture.Store.RecordSeason(Owner, history, 1, true, "native");
            var before = fixture.NativeState();

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.Empty(report.Series);
            Assert.Empty(fixture.Store.ImportConflicts(Owner, report.RunId));
            // Rows, lifecycle, completeness, authority and revision are all as they were.
            Assert.Equal(before, fixture.NativeState());
            Assert.True(fixture.Store.HoldsAuthority(Owner, complete.Run, complete.Series));
        }

        [Fact]
        public void UnrelatedSeriesStayAsTheyAreBesideAnImport()
        {
            using var fixture = new Fixture(Library);
            var complete = CompleteNatively(fixture, "Gamma");
            var before = fixture.Store.GetSeries(Owner, complete.Series);

            fixture.Import();
            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.Equal(before, fixture.Store.GetSeries(Owner, complete.Series));
            Assert.True(fixture.Store.HoldsAuthority(Owner, complete.Run, complete.Series));
            Assert.DoesNotContain(fixture.Store.ImportSeries(Owner, report.RunId), id => id == complete.Series);
            Assert.Empty(fixture.Store.ImportConflicts(Owner, report.RunId));
        }

        [Theory]
        [InlineData("history-written")]
        [InlineData("already-present")]
        [InlineData("verified-empty")]
        public void APreexistingSeriesThatWasImportedIsReportedWhenItDisappears(string situation)
        {
            using var fixture = new Fixture(situation == "verified-empty" ? "INSERT INTO series VALUES(1,'Alpha','alpha',NULL,NULL);" : Library);
            var native = fixture.Store.RegisterSeries(Owner, "Alpha").Id;
            if (situation == "already-present")
            {
                // The native rows equal the legacy ones, so the import writes none of them.
                foreach (var (identifier, quality, proper, state) in new[]
                    { ("S01E01", Quality, 0, NativeEpisodeState.Downloaded), ("S01E01", Quality, 1, NativeEpisodeState.Discovered), ("S01E02", "unknown", 0, NativeEpisodeState.Discovered) })
                    fixture.Store.RecordEpisode(Owner, native, identifier, quality, proper, state, "native");
                fixture.Store.RecordSeason(Owner, native, 2, true, "native");
            }
            fixture.Import();
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            fixture.Legacy("DELETE FROM series; DELETE FROM series_alternate_names; DELETE FROM series_tasks; DELETE FROM series_episodes; DELETE FROM episode_releases; DELETE FROM series_seasons; DELETE FROM season_releases;");

            var report = fixture.Import();

            Assert.Equal(NativeHistoryState.Conflicted, fixture.Store.ReadHistoryState(Owner, native));
            Assert.Contains(fixture.Store.ImportConflicts(Owner, report.RunId),
                conflict => conflict.SeriesId == native && conflict.Kind == "series-missing-from-source");
        }

        [Fact]
        public void ASeriesTheImportOnlyClashedWithIsNotReportedAsMissing()
        {
            using var fixture = new Fixture(Library);
            var native = fixture.Store.RegisterSeries(Owner, "Alpha", NativeIdentification.Date).Id;
            fixture.Import();
            fixture.Legacy("DELETE FROM series WHERE id=1; DELETE FROM series_alternate_names; DELETE FROM series_tasks WHERE series_id=1; DELETE FROM series_episodes WHERE series_id=1; DELETE FROM episode_releases WHERE id<5; DELETE FROM series_seasons; DELETE FROM season_releases;");
            var before = fixture.Store.GetSeries(Owner, native);

            var report = fixture.Import();

            Assert.Equal(before, fixture.Store.GetSeries(Owner, native));
            Assert.Empty(fixture.Store.ImportConflicts(Owner, report.RunId));
        }

        [Fact]
        public void MissingSeriesAreFoundPerOwner()
        {
            using var fixture = new Fixture(Library);
            var theirs = fixture.Store.RegisterSeries(Other, "Beta").Id;
            fixture.Store.RecordEpisode(Other, theirs, "S01E01", Quality, 0, NativeEpisodeState.Downloaded, "native");
            fixture.Import();
            var before = (fixture.Store.GetSeries(Other, theirs), fixture.Store.ReadEvidenceRevision(Other));
            fixture.Legacy("DELETE FROM series WHERE id=2; DELETE FROM series_tasks WHERE series_id=2; DELETE FROM series_episodes WHERE id=3; DELETE FROM episode_releases WHERE id=5;");

            var report = fixture.Import();

            Assert.Equal(NativeHistoryState.Conflicted, fixture.Series("Beta").HistoryState);
            Assert.Equal(before, (fixture.Store.GetSeries(Other, theirs), fixture.Store.ReadEvidenceRevision(Other)));
            Assert.DoesNotContain(report.Series, series => series.SeriesId == theirs);
            // The other owner imports the same source and has nothing missing.
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Importer.Import(Other, fixture.LegacyPath).Outcome);
        }

        /// <summary>A series completed by a run that is not an import of a legacy source.</summary>
        private static (string Series, string Run) CompleteNatively(Fixture fixture, string name)
        {
            var series = fixture.Store.RegisterSeries(Owner, name).Id;
            var run = fixture.Store.StartImportRun(Owner).Id;
            fixture.Store.VerifyImportSeries(Owner, run, series);
            fixture.Store.FinishImportRun(Owner, run, "completed");
            fixture.Store.MarkHistoryComplete(Owner, series, run);
            fixture.Store.SetSeriesLifecycle(Owner, series, NativeSeriesLifecycle.Tracked);
            return (series, run);
        }

        /// <summary>An imported library whose series are complete and tracked.</summary>
        private static Fixture Verified()
        {
            var fixture = new Fixture(Library);
            fixture.Import();
            foreach (var series in fixture.Store.ListSeries(Owner))
                fixture.Store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked);
            return fixture;
        }

        private static LegacyImportReport AssertRejected(Fixture fixture, string code, Func<LegacyImportReport> import)
        {
            var before = fixture.NativeState();

            var report = import();

            Assert.Equal((LegacyImportOutcome.SourceRejected, "failed"), (report.Outcome, report.RunStatus));
            Assert.Contains(report.Issues, issue => issue.Code == code);
            Assert.Empty(report.Series);
            Assert.Empty(fixture.Store.ImportSeries(Owner, report.RunId));
            Assert.Equal(before, fixture.NativeState());
            Assert.All(fixture.Store.ListSeries(Owner), series =>
                Assert.Equal((NativeHistoryState.Complete, NativeSeriesLifecycle.Tracked), (series.HistoryState, series.Lifecycle)));
            var run = fixture.Store.GetImportRun(Owner, report.RunId)!;
            Assert.Equal("failed", run.Status);
            Assert.Contains(code, run.Report);
            return report;
        }

        [Fact]
        public void ASourceThatChangesDuringTheImportCompletesNothing()
        {
            using var fixture = new Fixture(Library);

            var report = fixture.Import(observe: (stage, _) =>
            {
                if (stage == LegacyImportStage.Verifying) fixture.Legacy("UPDATE episode_releases SET downloaded=1 WHERE id=4");
            });

            Assert.Equal((LegacyImportOutcome.SourceRejected, "failed"), (report.Outcome, report.RunStatus));
            Assert.Contains(report.Issues, issue => issue.Code == "source-changed");
            Assert.All(fixture.Store.ListSeries(Owner), series => Assert.Equal(NativeHistoryState.Incomplete, series.HistoryState));
        }

        [Theory]
        [InlineData("RegisterOther", "alias-belongs-to-another-series")]
        [InlineData("AliasOfOther", "name-is-alias-of-another-series")]
        public void AClashWithANativeIdentityIsNeverMerged(string situation, string code)
        {
            using var fixture = new Fixture(Library);
            var native = fixture.Store.RegisterSeries(Owner, "Gamma").Id;
            if (situation == "RegisterOther") fixture.Legacy("INSERT INTO series_alternate_names VALUES(2,'Gamma','gamma',1)");
            else fixture.Store.AddSeriesAlias(Owner, native, "Alpha");

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Partial, report.Outcome);
            Assert.Contains(report.Series.Single(series => series.LegacyId == 1).Issues,
                issue => issue == new LegacyImportIssue(LegacyImportIssueKind.Identity, code));
            Assert.Equal(NativeHistoryState.Conflicted, fixture.Store.ReadHistoryState(Owner, native));
            Assert.Empty(fixture.Store.EpisodeHistory(Owner, native));
            // No second series was created for the clashing name.
            Assert.Equal(["Beta", "Gamma"], fixture.Store.ListSeries(Owner).Select(series => series.CanonicalName));
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
            Assert.Equal(code, Assert.Single(fixture.Store.ImportConflicts(Owner, report.RunId)).Kind);
        }

        [Fact]
        public void AmbiguousLegacyNamesCreateNoSeries()
        {
            using var fixture = new Fixture(Library + "INSERT INTO series_alternate_names VALUES(2,'Alpha','alpha',2);");

            var report = fixture.Import();

            Assert.Equal(2, report.Conflicted);
            Assert.Empty(fixture.Store.ListSeries(Owner));
            Assert.NotEmpty(fixture.Store.ImportConflicts(Owner, report.RunId));
        }

        [Fact]
        public void AnExistingNativeSeriesKeepsItsIdentityAndHistory()
        {
            using var fixture = new Fixture(Library);
            var native = fixture.Store.RegisterSeries(Owner, "ALPHA").Id;
            fixture.Store.RecordEpisode(Owner, native, "S03E01", Quality, 0, NativeEpisodeState.Submitted, "native");

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal(native, fixture.Series("Alpha").Id);
            Assert.Equal("ALPHA", fixture.Series("Alpha").CanonicalName);
            // A submission stays a submission.
            Assert.Contains(("S03E01", Quality, 0, NativeEpisodeState.Submitted), fixture.Episodes("Alpha"));
        }

        [Fact]
        public void AnIncompatibleNativeIdentificationIsAConflict()
        {
            using var fixture = new Fixture(Library);
            var native = fixture.Store.RegisterSeries(Owner, "Alpha", NativeIdentification.Date).Id;

            var report = fixture.Import();

            Assert.Equal(NativeHistoryState.Conflicted, fixture.Store.ReadHistoryState(Owner, native));
            Assert.Equal("date", fixture.Series("Alpha").Identification);
            Assert.Empty(fixture.Episodes("Alpha"));
            Assert.Equal("identification-mismatch", Assert.Single(fixture.Store.ImportConflicts(Owner, report.RunId)).Kind);
        }

        public static TheoryData<int, int> StopPoints => new()
        {
            // (what stops it, after how many written records)
            { 0, 1 }, { 0, 3 }, { 0, 5 }, { 1, 1 }, { 1, 3 }, { 1, 5 }
        };

        [Theory]
        [MemberData(nameof(StopPoints))]
        public void AStoppedImportCompletesNothingAndARetryRecovers(int cause, int after)
        {
            using var fixture = new Fixture(Library);
            using var cancellation = new CancellationTokenSource();
            var written = 0;

            var report = fixture.Import(cancellation: cancellation.Token, observe: (stage, _) =>
            {
                if (stage != LegacyImportStage.RecordWritten || ++written != after) return;
                if (cause == 0) cancellation.Cancel();
                else throw new IOException("private path");
            });

            Assert.Equal((cause == 0 ? LegacyImportOutcome.Cancelled : LegacyImportOutcome.PersistenceFailed, "failed", 0),
                (report.Outcome, report.RunStatus, report.Completed));
            Assert.All(fixture.Store.ListSeries(Owner), series => Assert.NotEqual(NativeHistoryState.Complete, series.HistoryState));
            Assert.Equal("failed", fixture.Store.GetImportRun(Owner, report.RunId)!.Status);
            Assert.DoesNotContain("private", fixture.Store.GetImportRun(Owner, report.RunId)!.Report);

            var retry = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, retry.Outcome);
            using var clean = new Fixture(Library);
            clean.Import();
            Assert.Equal(clean.Dump(), fixture.Dump());
        }

        [Fact]
        public void ARunLeftBehindByADeadProcessIsNeverResumed()
        {
            using var fixture = new Fixture(Library);
            var abandoned = fixture.Store.StartImportRun(Owner).Id;
            var series = fixture.Store.RegisterSeries(Owner, "Alpha", origin: LegacySeriesImporter.Origin).Id;
            fixture.Store.MarkHistoryPending(Owner, series, abandoned);
            fixture.Store.RecordEpisode(Owner, series, "S01E01", Quality, 0, NativeEpisodeState.Downloaded, LegacySeriesImporter.Origin, importRun: abandoned);

            var report = fixture.Reopen().Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.NotEqual(abandoned, report.RunId);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            Assert.Equal(3, fixture.Episodes("Alpha").Length);
            Assert.Equal("running", fixture.Store.GetImportRun(Owner, abandoned)!.Status);
            Assert.Throws<NativeSeriesConflictException>(() => fixture.Store.RecordEpisode(Owner, series, "S09E09", Quality, 0,
                NativeEpisodeState.Downloaded, LegacySeriesImporter.Origin, importRun: abandoned));
        }

        [Fact]
        public void ASupersededImporterStopsWritingAtOnce()
        {
            using var fixture = new Fixture(Library);
            string? newer = null;
            var written = 0;
            var rowsAtTakeover = Array.Empty<string>();

            var report = fixture.Import(observe: (stage, _) =>
            {
                if (stage != LegacyImportStage.RecordWritten || ++written != 1) return;
                newer = fixture.Store.StartImportRun(Owner).Id;
                fixture.Store.VerifyImportSeries(Owner, newer, fixture.Series("Alpha").Id);
                rowsAtTakeover = fixture.Dump();
            });

            Assert.Equal((LegacyImportOutcome.Superseded, "failed", 0), (report.Outcome, report.RunStatus, report.Completed));
            Assert.Equal(rowsAtTakeover, fixture.Dump());
            var alpha = fixture.Series("Alpha");
            Assert.Equal(NativeHistoryState.Pending, alpha.HistoryState);
            Assert.True(fixture.Store.HoldsAuthority(Owner, newer!, alpha.Id));
            // Beta was never reached.
            Assert.Single(fixture.Store.ListSeries(Owner));
        }

        [Fact]
        public void ASupersededImporterCannotChangeTheIdentity()
        {
            using var fixture = new Fixture(Library);
            var series = fixture.Store.RegisterSeries(Owner, "Alpha").Id;
            var older = fixture.Store.StartImportRun(Owner).Id;
            fixture.Store.VerifyImportSeries(Owner, older, series);
            fixture.Store.VerifyImportSeries(Owner, fixture.Store.StartImportRun(Owner).Id, series);
            var revision = fixture.Store.ReadEvidenceRevision(Owner);

            Assert.Throws<NativeSeriesConflictException>(() =>
                fixture.Store.ApplyImportIdentity(Owner, older, series, "ep", "S01E01", ["Other Name"], ["tv"]));

            Assert.Equal(revision, fixture.Store.ReadEvidenceRevision(Owner));
            Assert.Null(fixture.Store.GetSeries(Owner, series)!.BeginIdentifier);
            Assert.Empty(fixture.Store.SeriesAliases(Owner, series));
        }

        [Fact]
        public void ARefusedIdentityChangeIsRolledBackAsAWhole()
        {
            using var fixture = new Fixture(Library);
            var series = fixture.Store.RegisterSeries(Owner, "Alpha").Id;
            fixture.Store.RegisterSeries(Owner, "Taken");
            var run = fixture.Store.StartImportRun(Owner).Id;
            fixture.Store.VerifyImportSeries(Owner, run, series);

            Assert.Throws<NativeSeriesConflictException>(() =>
                fixture.Store.ApplyImportIdentity(Owner, run, series, "ep", "S01E01", ["Free Name", "Taken"], ["tv"]));

            Assert.Equal("auto", fixture.Store.GetSeries(Owner, series)!.Identification);
            Assert.Null(fixture.Store.GetSeries(Owner, series)!.BeginIdentifier);
            Assert.Empty(fixture.Store.SeriesAliases(Owner, series));
        }

        [Fact]
        public void ASeriesTakenOverAfterTheRunCompletedIsNotCompleted()
        {
            using var fixture = new Fixture(Library);

            var report = fixture.Import(observe: (stage, legacy) =>
            {
                if (stage == LegacyImportStage.Publishing && legacy == 1)
                    fixture.Store.VerifyImportSeries(Owner, fixture.Store.StartImportRun(Owner).Id, fixture.Series("Alpha").Id);
            });

            Assert.Equal((LegacyImportOutcome.Partial, 1), (report.Outcome, report.Completed));
            Assert.Equal(NativeHistoryState.Pending, fixture.Series("Alpha").HistoryState);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
        }

        [Fact]
        public void AFailureWhileCompletingLeavesTheSeriesPending()
        {
            using var fixture = new Fixture(Library);

            var report = fixture.Import(observe: (stage, legacy) =>
            {
                if (stage == LegacyImportStage.Publishing && legacy == 1) throw new IOException();
            });

            Assert.Equal(LegacyImportOutcome.PersistenceFailed, report.Outcome);
            Assert.Equal(NativeHistoryState.Pending, fixture.Series("Alpha").HistoryState);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
        }

        [Fact]
        public void OwnersAreImportedIndependently()
        {
            using var fixture = new Fixture(Library);
            fixture.Import();
            var mine = fixture.Dump();
            var revision = fixture.Store.ReadEvidenceRevision(Owner);

            var theirs = fixture.Importer.Import(Other, fixture.LegacyPath);

            Assert.Equal(LegacyImportOutcome.Completed, theirs.Outcome);
            Assert.Equal(mine, fixture.Dump());
            Assert.Equal(mine, fixture.Dump(Other));
            Assert.Equal(revision, fixture.Store.ReadEvidenceRevision(Owner));
            Assert.NotEqual(fixture.Series("Alpha").Id, fixture.Store.ResolveSeries(Other, "Alpha")!.Id);
            Assert.Null(fixture.Store.GetImportRun(Owner, theirs.RunId));
        }

        [Fact]
        public void AnExtractionBoundRejectsTheSource()
        {
            using var fixture = new Fixture(Library);

            var report = fixture.Importer.Import(Owner, fixture.LegacyPath, limits: new() { ReleaseRows = 2 });

            Assert.Equal((LegacyImportOutcome.SourceRejected, 0), (report.Outcome, report.Completed));
            // The rejection happens before anything is registered or written.
            Assert.Empty(fixture.Store.ListSeries(Owner));

            var none = fixture.Importer.Import(Other, fixture.LegacyPath, limits: new() { Series = 1 });
            Assert.Equal(LegacyImportOutcome.SourceRejected, none.Outcome);
            Assert.Empty(fixture.Store.ListSeries(Other));
        }

        [Fact]
        public void ANativeHistoryThatWouldOverflowIsNotWritten()
        {
            using var fixture = new Fixture(Library);
            var series = fixture.Store.RegisterSeries(Owner, "Alpha").Id;
            fixture.Native($"""
                WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < {NativeStateStore.MaximumEpisodeHistory - 1})
                INSERT INTO native_episode_history(id,owner,series_id,identifier,quality,proper_count,episode_state,downloaded,origin,recorded)
                SELECT 'F'||x,'{Owner}','{series}','S50E'||printf('%02d',x),'unknown',0,'discovered',0,'native','2026-01-01T00:00:00.0000000Z' FROM n
                """);

            var report = fixture.Import();

            Assert.Contains(report.Series.Single(item => item.LegacyId == 1).Issues, issue => issue.Code == "native-history-limit");
            Assert.Equal(NativeHistoryState.Incomplete, fixture.Store.ReadHistoryState(Owner, series));
            Assert.Equal(NativeStateStore.MaximumEpisodeHistory - 1, fixture.Store.EpisodeHistory(Owner, series).Count);
        }

        [Fact]
        public async Task ImportsOfOneOwnerTakeTurns()
        {
            using var fixture = new Fixture(Library);
            Task<LegacyImportReport>? second = null;
            var overtook = false;

            var first = fixture.Import(observe: (stage, legacy) =>
            {
                if (stage != LegacyImportStage.SeriesAcquiring || legacy != 1) return;
                fixture.Legacy("UPDATE series SET begin_episode_id=2 WHERE id=1");
                second = Task.Run(() => fixture.Import());
                overtook = second.Wait(TimeSpan.FromMilliseconds(500));
            });
            var later = await second!;

            Assert.False(overtook);
            // The first run saw its source change; the one that waited read the new source.
            Assert.Equal(LegacyImportOutcome.SourceRejected, first.Outcome);
            Assert.Equal(LegacyImportOutcome.Completed, later.Outcome);
            Assert.Equal("S01E02", fixture.Series("Alpha").BeginIdentifier);
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
        }

        [Fact]
        public void MoreSeriesThanOneRunMayCoverCompletesNothing()
        {
            using var fixture = new Fixture(Library);
            fixture.Native($"""
                WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < {NativeStateStore.MaximumImportSeries})
                INSERT INTO native_series(id,owner,canonical_name,normalized_name,identification,lifecycle,history_state,origin,created,updated)
                SELECT 'S'||x,'{Owner}','old'||x,'old'||x,'auto','discovered','none','{LegacySeriesImporter.Origin}','2026-01-01T00:00:00.0000000Z','2026-01-01T00:00:00.0000000Z' FROM n
                """);

            var report = fixture.Import();

            Assert.Equal((LegacyImportOutcome.PersistenceFailed, "failed", 0), (report.Outcome, report.RunStatus, report.Completed));
            Assert.Contains(report.Issues, issue => issue.Code == "native-limit");
            Assert.NotEqual(NativeHistoryState.Complete, fixture.Series("Alpha").HistoryState);
            Assert.NotEqual(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
        }

        private sealed class Fixture : IDisposable
        {
            private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-legacy-import-" + Guid.NewGuid().ToString("N"));
            public string LegacyPath => Path.Combine(folder, "legacy.sqlite");
            private string StatePath => Path.Combine(folder, "state.sqlite");
            public NativeStateStore Store { get; private set; }
            public LegacySeriesImporter Importer => new(Store);

            public Fixture(string rows)
            {
                Directory.CreateDirectory(folder);
                Legacy("""
                    CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR, identified_by VARCHAR, begin_episode_id INTEGER);
                    CREATE TABLE series_alternate_names(id INTEGER PRIMARY KEY, alt_name VARCHAR, alt_name_normalized VARCHAR, series_id INTEGER);
                    CREATE TABLE series_tasks(id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                    CREATE TABLE series_episodes(id INTEGER PRIMARY KEY, identifier VARCHAR, season INTEGER, number INTEGER, identified_by VARCHAR, series_id INTEGER);
                    CREATE TABLE episode_releases(id INTEGER PRIMARY KEY, episode_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    CREATE TABLE series_seasons(id INTEGER PRIMARY KEY, identifier VARCHAR, identified_by VARCHAR, season INTEGER, series_id INTEGER);
                    CREATE TABLE season_releases(id INTEGER PRIMARY KEY, season_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                    """ + rows);
                Store = Open();
            }

            private NativeStateStore Open() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_STATE_DB"] = StatePath,
                ["FLEXGET_AUTH_DB"] = Path.Combine(folder, "auth.sqlite"),
                ["FLEXGET_LEGACY_DB"] = LegacyPath
            }).Build(), TimeProvider.System);

            public Fixture Reopen() { Store = Open(); return this; }

            private static void Execute(string path, string sql)
            {
                using var db = new SqliteConnection($"Data Source={path};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            public void Legacy(string sql) => Execute(LegacyPath, sql);
            public void Native(string sql) => Execute(StatePath, sql);

            public LegacyImportReport Import(CancellationToken cancellation = default, Action<LegacyImportStage, long?>? observe = null) =>
                Importer.Import(Owner, LegacyPath, cancellation, observe: observe);

            public NativeSeriesRecord Series(string name) => Store.ResolveSeries(Owner, name)!;

            public (string, string, int, NativeEpisodeState)[] Episodes(string name) => Store.EpisodeHistory(Owner, Series(name).Id)
                .Select(row => (row.Identifier, row.Quality, row.ProperCount, row.State)).ToArray();

            /// <summary>Every stored record of an owner, without identities, runs or times.</summary>
            public string[] Dump(string owner = Owner) => Store.ListSeries(owner).SelectMany(series =>
                new[] { $"{series.NormalizedName}|{series.Identification}|{series.BeginIdentifier}" }
                    .Concat(Store.SeriesAliases(owner, series.Id).Select(alias => "alias " + alias.Normalized))
                    .Concat(Store.SeriesTasks(owner, series.Id).Select(task => "task " + task))
                    .Concat(Store.EpisodeHistory(owner, series.Id).Select(row => $"{row.Identifier}|{row.Quality}|{row.ProperCount}|{row.State}|{row.Provenance}"))
                    .Concat(Store.SeasonHistory(owner, series.Id).Select(row => $"season {row.Season} {row.PackDownloaded}"))).ToArray();

            /// <summary>
            /// Every column of every native table of every owner, except the import runs and
            /// conflicts, which are the audit record of an attempt.
            /// </summary>
            public string[] NativeState()
            {
                using var db = new SqliteConnection($"Data Source={StatePath};Pooling=False");
                db.Open();
                var result = new List<string>();
                foreach (var table in new[] { "native_series", "native_series_alias", "native_series_task", "native_episode_history",
                    "native_season_history", "native_series_authority", "native_import_series", "native_evidence_revision" })
                {
                    using var command = db.CreateCommand();
                    command.CommandText = "SELECT * FROM " + table;
                    using var row = command.ExecuteReader();
                    var rows = new List<string>();
                    while (row.Read())
                        rows.Add(table + "|" + string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
                    result.AddRange(rows.Order(StringComparer.Ordinal));
                }
                return [.. result];
            }

            public void Dispose()
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
            }
        }
    }
}
