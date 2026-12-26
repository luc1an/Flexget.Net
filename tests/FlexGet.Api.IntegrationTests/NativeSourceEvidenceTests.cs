using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// Source evidence: title digests, the source generation, continuity and the series
    /// digest, over disposable legacy and native databases. The title identity expectations
    /// are pinned observations of FlexGet 3.22.6: exactly the
    /// identical title reuses a release row of FlexGet 3.22.6.
    /// </summary>
    public sealed class NativeSourceEvidenceTests
    {
        private const string Owner = "owner-1";
        private const string Quality = "720p hdtv h264";
        private const string Original = "Show.S01E01.720p.HDTV.x264-AAA";

        // Alpha: release 1 downloaded, 2 its proper, not downloaded, 3 another episode.
        // Beta: release 4, downloaded.
        private const string Library = """
            INSERT INTO series VALUES(1,'Alpha','alpha','ep',NULL),(2,'Beta','beta','ep',NULL);
            INSERT INTO series_alternate_names VALUES(1,'Alpha Again','alpha again',1),(2,'Alpha More','alpha more',1);
            INSERT INTO series_tasks VALUES(1,1,'tv'),(2,2,'tv');
            INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1),(2,'S01E02',1,2,'ep',1),(3,'S01E01',1,1,'ep',2);
            INSERT INTO episode_releases VALUES
                (1,1,'720p hdtv h264',0,1,'Alpha.S01E01.720p-secret','2020'),
                (2,1,'720p hdtv h264',1,0,'Alpha.S01E01.PROPER.720p-secret','2020'),
                (3,2,'720p hdtv h264',0,1,'Alpha.S01E02.720p-secret','2020'),
                (4,3,'720p hdtv h264',0,1,'Beta.S01E01.720p-secret','2020');
            """;

        private static readonly string[] VersionFourTables = ["native_series", "native_series_alias", "native_series_task",
            "native_episode_history", "native_season_history", "native_import_runs", "native_import_conflicts",
            "native_import_series", "native_series_authority", "native_evidence_revision", "native_release_occurrence",
            "native_history_ordering"];
        private static readonly string[] SourceTables = ["native_source_generation", "native_release_title", "native_series_source"];
        private const string DowngradeToFour =
            "DROP TABLE native_generation_retirement; DROP TABLE native_archived_row; DROP TABLE native_release_event; DROP TABLE native_event_checkpoint; DROP TABLE native_source_generation; DROP TABLE native_release_title; DROP TABLE native_series_source;" +
            "UPDATE native_schema_meta SET version=4";

        private static string Sha(string title) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(title)));

        private static Fixture Imported(string rows = Library)
        {
            var fixture = new Fixture(rows);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            return fixture;
        }

        private static void Available(Fixture fixture, string name = "Alpha")
        {
            var evidence = fixture.Evidence(name);
            Assert.Null(evidence.Refusal);
            Assert.Equal((NativeSourceContinuity.Established, true, 1), (evidence.Continuity, evidence.TitlesComplete, evidence.DigestFormat));
            Assert.Equal(fixture.SourceDigest(name), evidence.Digest);
        }

        private static void Refused(Fixture fixture, string refusal, string name = "Alpha")
        {
            var evidence = fixture.Evidence(name);
            Assert.Equal(refusal, evidence.Refusal);
            Assert.False(evidence.Available);
            Assert.Null(evidence.Digest);
            Assert.Null(evidence.DigestFormat);
        }

        // ---------- Migration ----------

        [Fact]
        public void AFreshStoreHasTheCurrentSchemaVersionAndNoEvidence()
        {
            using var fixture = new Fixture(Library);

            Assert.Equal(12, NativeStateSchema.CurrentVersion);
            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.All(SourceTables, table => Assert.Empty(fixture.Table(table)));
            Assert.Null(fixture.Store.SourceGeneration(Owner));
        }

        [Theory]
        [InlineData(false, "adopted-same-source")]
        [InlineData(true, "adopted-changed-source")]
        public void AVersionFourStoreKeepsEverythingAndHasNoSourceEvidenceUntilAReimport(bool sourceChanged, string basis)
        {
            using var fixture = Imported();
            fixture.State(DowngradeToFour);
            var before = VersionFourTables.SelectMany(fixture.Table).ToArray();

            fixture.Reopen();
            fixture.Reopen();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(before, VersionFourTables.SelectMany(fixture.Table));
            Assert.All(SourceTables, table => Assert.Empty(fixture.Table(table)));
            var series = fixture.Series("Alpha");
            Assert.Equal(NativeHistoryState.Complete, series.HistoryState);
            Assert.Equal(NativeOrderingStatus.Ordered, fixture.Store.OrderedHistory(Owner, series.Id).Status);
            Refused(fixture, "source-evidence-unknown");
            var unknown = fixture.Evidence("Alpha");
            Assert.Equal((NativeSourceContinuity.Unknown, false, (string?)null), (unknown.Continuity, unknown.TitlesComplete, unknown.GenerationId));

            if (sourceChanged) fixture.Legacy("UPDATE series_tasks SET name='other' WHERE id=2");
            var occurrences = fixture.Table("native_release_occurrence");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            if (sourceChanged) Refused(fixture, "source-adoption-unverified");
            else Available(fixture);
            Assert.Equal(basis, fixture.Evidence("Alpha").GenerationBasis);
            Assert.Equal(occurrences, fixture.Table("native_release_occurrence"));
        }

        /// <summary>A release that left the source after a version 4 import can never be given a title.</summary>
        [Fact]
        public void AMigratedReleaseThatLeftTheSourceKeepsTheTitleEvidenceUnknown()
        {
            using var fixture = Imported();
            fixture.Legacy("DELETE FROM episode_releases WHERE id=2");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            fixture.State(DowngradeToFour);
            fixture.Reopen();

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Refused(fixture, "release-title-unknown");
            var evidence = fixture.Evidence("Alpha");
            Assert.Equal((3, 2, false), (evidence.Releases, evidence.TitledReleases, evidence.TitlesComplete));
            Assert.False(fixture.Titles("Alpha").ContainsKey(2));
            Available(fixture, "Beta");
        }

        [Fact]
        public void ANewerSchemaVersionIsRefused()
        {
            using var fixture = Imported();
            fixture.State($"UPDATE native_schema_meta SET version={NativeStateSchema.CurrentVersion + 1}");

            Assert.Throws<InvalidOperationException>(() => fixture.Reopen());
            Assert.Equal(NativeStateSchema.CurrentVersion + 1, fixture.SchemaVersion());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void AnInterruptedMigrationLeavesVersionFourIntact(int statement)
        {
            using var fixture = Imported();
            fixture.State(DowngradeToFour);
            var before = VersionFourTables.SelectMany(fixture.Table).ToArray();
            Assert.Equal(4, NativeStateSchema.Steps.Single(step => step.Version == 5).Statements.Length);

            using (var db = fixture.OpenState())
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UnixEpoch, index =>
                {
                    if (index == statement) throw new IOException("interrupted");
                }));

            Assert.Equal(4, fixture.SchemaVersion());
            Assert.All(SourceTables, table => Assert.False(fixture.HasTable(table)));
            Assert.Equal(before, VersionFourTables.SelectMany(fixture.Table));
            fixture.Reopen();
            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(before, VersionFourTables.SelectMany(fixture.Table));
        }

        // ---------- Release identity ----------

        [Theory]
        [InlineData(Original, true)]
        [InlineData("Show S01E01 720p HDTV x264-AAA", false)]
        [InlineData("SHOW.S01E01.720P.HDTV.X264-AAA", false)]
        [InlineData("Show_S01E01_720p_HDTV_x264-AAA", false)]
        [InlineData("Show S01E01  720p HDTV x264-AAA", false)]
        [InlineData("  Show.S01E01.720p.HDTV.x264-AAA  ", false)]
        [InlineData("Show.S01E01.720p.HDTV.x264-BBB", false)]
        [InlineData("Show.S01E01.1080p.HDTV.x264-AAA", false)]
        [InlineData("Show.S01E01.PROPER.720p.HDTV.x264-AAA", false)]
        [InlineData("Show.S01E01.720p.HDTV.x264-AAA​", false)]
        public void OnlyTheExactTitleIsTheSameRelease(string observed, bool same)
        {
            using var fixture = Imported(One(Original));
            Assert.Equal((Sha(Original), ReleaseIdentity.Digest(Original)), (fixture.Titles("Show")[1], fixture.Titles("Show")[1]));
            var stored = fixture.Table("native_release_title");

            fixture.Legacy($"UPDATE episode_releases SET title='{observed}' WHERE id=1");
            var report = fixture.Import();

            Assert.Equal(same ? LegacyImportOutcome.Completed : LegacyImportOutcome.Partial, report.Outcome);
            Assert.Equal(stored, fixture.Table("native_release_title"));
            if (same) { Available(fixture, "Show"); return; }
            Assert.Contains(Assert.Single(report.Series).Issues, issue => issue.Code == "release-title-changed");
            Assert.Contains(report.Issues, issue => issue.Code == "source-release-id-reused");
            var evidence = fixture.Evidence("Show");
            Assert.Equal((NativeSourceContinuity.Conflicted, "release-title-changed"), (evidence.Continuity, evidence.ContinuityReason));
            Refused(fixture, "history-not-complete", "Show");
        }

        /// <summary>Composed and decomposed forms of one character are two titles.</summary>
        [Fact]
        public void UnicodeNormalizationDistinguishesTitles()
        {
            var composed = Original + "-é";
            var decomposed = Original + "-é";
            using var fixture = Imported(One(composed));
            Assert.Equal(Sha(composed), fixture.Titles("Show")[1]);
            Assert.NotEqual(Sha(composed), Sha(decomposed));

            fixture.Legacy($"UPDATE episode_releases SET title='{decomposed}' WHERE id=1");

            Assert.Contains(Assert.Single(fixture.Import().Series).Issues, issue => issue.Code == "release-title-changed");
        }

        [Theory]
        [InlineData("")]
        [InlineData("Show éè 日本 \U0001F600")]
        [InlineData("a\0b")]
        public void TheStoredDigestIsTheSubmissionIntentDigestOfTheSameString(string title)
        {
            using var fixture = new Fixture(One("placeholder"));
            fixture.Legacy("UPDATE episode_releases SET title=@value", title);

            fixture.Import();

            Assert.Equal(Sha(title), fixture.Titles("Show")[1]);
            Assert.Equal(ReleaseIdentity.Digest(title), fixture.Titles("Show")[1]);
        }

        [Fact]
        public void RowsOfOneEpisodeQualityAndProperKeepTheirOwnTitles()
        {
            using var fixture = Imported(One(Original) +
                "INSERT INTO episode_releases VALUES(2,1,'720p hdtv h264',0,1,'Show.S01E01.720p.HDTV.x264-BBB','2020');");

            var titles = fixture.Titles("Show");

            Assert.Equal([1L, 2L], titles.Keys.Order());
            Assert.NotEqual(titles[1], titles[2]);
            Assert.Single(fixture.Store.EpisodeHistory(Owner, fixture.Series("Show").Id));
            Assert.Equal(2, fixture.Store.ReleaseOccurrences(Owner, fixture.Series("Show").Id).Count);
        }

        /// <summary>A release seen again keeps its row in the source, so its id and digest here.</summary>
        [Fact]
        public void AReleaseDownloadedLaterKeepsItsSourceId()
        {
            using var fixture = Imported();
            var title = fixture.Titles("Alpha")[2];
            var rows = fixture.Table("native_release_title");

            fixture.Legacy("UPDATE episode_releases SET downloaded=1, first_seen='2030' WHERE id=2");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal(title, fixture.Titles("Alpha")[2]);
            Assert.Equal(rows, fixture.Table("native_release_title"));
            Assert.Equal([1L, 2L, 3L], fixture.Store.ReleaseOccurrences(Owner, fixture.Series("Alpha").Id).Select(row => row.SourceReleaseId));
        }

        [Fact]
        public void NoTitleReachesTheStoreTheReportsOrTheConflicts()
        {
            using var fixture = Imported();
            fixture.Legacy("UPDATE episode_releases SET title='Alpha.renamed-secret' WHERE id=1");
            var report = fixture.Import();

            Assert.DoesNotContain("secret", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.StatePath)));
            Assert.DoesNotContain("secret", JsonSerializer.Serialize(report));
            Assert.DoesNotContain("secret", string.Join('\n', fixture.Store.ImportConflicts(Owner, report.RunId).Select(c => c.Detail)));
            Assert.DoesNotContain("secret", JsonSerializer.Serialize(LegacySeriesExtractor.Extract(fixture.LegacyPath)));
            Assert.DoesNotContain("secret", fixture.Evidence("Alpha").ToString());
        }

        [Theory]
        [InlineData("UPDATE episode_releases SET title=NULL WHERE id=1")]
        [InlineData("UPDATE episode_releases SET title=X'616263' WHERE id=1")]
        [InlineData("UPDATE episode_releases SET title=CAST(X'ff41' AS TEXT) WHERE id=1")]
        [InlineData("UPDATE episode_releases SET title=hex(zeroblob(40000)) WHERE id=1")]
        [InlineData("ALTER TABLE episode_releases DROP COLUMN title")]
        public void AnUnknownTitleLeavesTheHistoryCompleteAndTheEvidenceUnavailable(string damage)
        {
            using var fixture = new Fixture(Library);
            fixture.Legacy(damage);

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.Contains(report.Series[0].Issues, issue => issue.Code == "unknown-release-title");
            var series = fixture.Series("Alpha");
            Assert.Equal(NativeOrderingStatus.Ordered, fixture.Store.OrderedHistory(Owner, series.Id).Status);
            Refused(fixture, "release-title-unknown");
            Assert.False(fixture.Evidence("Alpha").TitlesComplete);
            Assert.False(fixture.Titles("Alpha").ContainsKey(1));
            Assert.Null(fixture.SourceDigest("Alpha"));
        }

        [Fact]
        public void ATitleThatBecomesUnreadableKeepsTheStoredDigestAndClaimsNothing()
        {
            using var fixture = Imported();
            var rows = fixture.Table("native_release_title");
            fixture.Legacy("UPDATE episode_releases SET title=NULL WHERE id=1");

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal(rows, fixture.Table("native_release_title"));
            Refused(fixture, "release-title-unknown");
        }

        // ---------- Generation continuity ----------

        [Fact]
        public void AnUnchangedReimportKeepsTheGenerationTheTitlesAndTheDigest()
        {
            using var fixture = Imported();
            var evidence = fixture.Evidence("Alpha");
            var titles = fixture.Table("native_release_title");
            var generation = fixture.Table("native_source_generation");

            for (var i = 0; i < 3; i++) Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal(evidence, fixture.Evidence("Alpha"));
            Assert.Equal(titles, fixture.Table("native_release_title"));
            Assert.Equal(generation, fixture.Table("native_source_generation"));
            Assert.Equal(2, fixture.Table("native_series_source").Length);
            Assert.Equal("initial", evidence.GenerationBasis);
            Assert.StartsWith("sha256:", evidence.SourceFingerprint);
        }

        [Theory]
        [InlineData("INSERT INTO episode_releases VALUES(5,2,'720p hdtv h264',1,1,'Alpha.S01E02.PROPER','2020')")]
        [InlineData("UPDATE episode_releases SET downloaded=1 WHERE id=2")]
        [InlineData("INSERT INTO series_alternate_names VALUES(9,'Alpha Once','alpha once',1)")]
        public void ALegitimateUpdateKeepsTheGenerationAndChangesTheDigest(string change)
        {
            using var fixture = Imported();
            var before = fixture.Evidence("Alpha");
            var beta = fixture.Evidence("Beta").Digest;

            fixture.Legacy(change);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Available(fixture);
            var after = fixture.Evidence("Alpha");
            Assert.Equal(before.GenerationId, after.GenerationId);
            Assert.NotEqual(before.Digest, after.Digest);
            Assert.NotEqual(before.SourceFingerprint, after.SourceFingerprint);
            Assert.Equal(beta, fixture.Evidence("Beta").Digest);
        }

        [Fact]
        public void ARemovedUndownloadedReleaseIsRetainedAndTheEvidenceIsNotComplete()
        {
            using var fixture = Imported();
            fixture.Legacy("DELETE FROM episode_releases WHERE id=2");

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.Contains(report.Series[0].Issues, issue => issue.Code == "retained-occurrence");
            // The digest would be of the source alone, which no longer holds the retained row.
            Refused(fixture, "retained-occurrence-not-in-source");
            var evidence = fixture.Evidence("Alpha");
            Assert.Equal((NativeSourceContinuity.Established, "retained-occurrence-not-in-source"),
                (evidence.Continuity, evidence.ContinuityReason));
            Assert.Equal((3, 3, true), (evidence.Releases, evidence.TitledReleases, evidence.TitlesComplete));
            Assert.True(fixture.Titles("Alpha").ContainsKey(2));
            Available(fixture, "Beta");
        }

        [Theory]
        [InlineData("DELETE FROM episode_releases WHERE id=1", "downloaded-release-not-in-source|downloaded-occurrence-not-in-source")]
        [InlineData("UPDATE episode_releases SET downloaded=0 WHERE id=3", "downloaded-release-not-in-source")]
        [InlineData("UPDATE episode_releases SET quality='1080p' WHERE id=2", "release-occurrence-changed")]
        public void AContradictedSeriesIsConflictedAndItsEvidenceRecoversWithTheSource(string change, string codes)
        {
            using var fixture = Imported();
            var titles = fixture.Table("native_release_title");
            var original = File.ReadAllBytes(fixture.LegacyPath);
            var digest = fixture.Evidence("Alpha").Digest;

            fixture.Legacy(change);
            var report = fixture.Import();

            var evidence = fixture.Evidence("Alpha");
            Assert.Equal((NativeSourceContinuity.Conflicted, false), (evidence.Continuity, evidence.TitlesComplete));
            Assert.Contains(evidence.ContinuityReason, codes.Split('|'));
            Refused(fixture, "history-not-complete");
            Assert.Equal(titles, fixture.Table("native_release_title"));
            Assert.NotEmpty(fixture.Store.ImportConflicts(Owner, report.RunId));

            File.WriteAllBytes(fixture.LegacyPath, original);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Available(fixture);
            Available(fixture, "Beta");
            Assert.Equal(digest, fixture.Evidence("Alpha").Digest);
        }

        /// <summary>A removal says nothing about whether the other ids can still be compared.</summary>
        [Fact]
        public void ARemovedDownloadDoesNotContradictTheGeneration()
        {
            using var fixture = Imported();
            fixture.Legacy("DELETE FROM episode_releases WHERE id=1");

            fixture.Import();

            Assert.Null(fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Available(fixture, "Beta");
        }

        [Fact]
        public void AReusedReleaseIdContradictsTheGenerationForEverySeries()
        {
            using var fixture = Imported();
            var generation = fixture.Store.SourceGeneration(Owner)!.Id;
            fixture.Legacy("DELETE FROM episode_releases WHERE id=2; " +
                "INSERT INTO episode_releases VALUES(2,1,'720p hdtv h264',1,0,'Alpha.something.else','2021')");

            var report = fixture.Import();

            Assert.Contains(report.Series[0].Issues, issue => issue.Code == "release-title-changed");
            Assert.Equal((generation, "source-release-id-reused"),
                (fixture.Store.SourceGeneration(Owner)!.Id, fixture.Store.SourceGeneration(Owner)!.Contradiction));
            // Beta did not change and completed, but the ids of this source cannot be compared.
            Assert.Equal(NativeHistoryState.Complete, fixture.Series("Beta").HistoryState);
            Refused(fixture, "source-generation-contradicted", "Beta");
            Assert.Equal("source-release-id-reused", fixture.Evidence("Beta").ContinuityReason);

            // It stays until a run that compares everything finds nothing.
            fixture.Import();
            Refused(fixture, "source-generation-contradicted", "Beta");
        }

        [Fact]
        public void AReleaseIdThatMovesToAnotherSeriesIsAConflict()
        {
            using var fixture = Imported();
            // The same episode, quality, proper and title, under Beta.
            fixture.Legacy("UPDATE episode_releases SET episode_id=3 WHERE id=2");

            var report = fixture.Import();

            Assert.Contains(report.Series[1].Issues, issue => issue.Code == "source-release-id-reused");
            Assert.Equal(NativeHistoryState.Conflicted, fixture.Series("Beta").HistoryState);
            Assert.False(fixture.Titles("Beta").ContainsKey(2));
            Assert.True(fixture.Titles("Alpha").ContainsKey(2));
            Refused(fixture, "source-generation-contradicted");
        }

        [Fact]
        public void ARestoredOlderDatabaseIsAConflictUntilTheNewerStateReturns()
        {
            using var fixture = Imported();
            var older = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("INSERT INTO episode_releases VALUES(5,2,'720p hdtv h264',1,1,'Alpha.S01E02.PROPER','2021')");
            fixture.Import();
            var newer = File.ReadAllBytes(fixture.LegacyPath);

            File.WriteAllBytes(fixture.LegacyPath, older);
            fixture.Import();

            Assert.Equal(NativeSourceContinuity.Conflicted, fixture.Evidence("Alpha").Continuity);
            Assert.Equal(4, fixture.Store.ReleaseOccurrences(Owner, fixture.Series("Alpha").Id).Count);
            File.WriteAllBytes(fixture.LegacyPath, newer);
            fixture.Import();
            Available(fixture);
        }

        [Fact]
        public void ADifferentDatabaseWithTheSameIdsNeverBecomesEvidence()
        {
            using var fixture = Imported();
            var generation = fixture.Store.SourceGeneration(Owner)!;
            var titles = fixture.Table("native_release_title");
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("UPDATE episode_releases SET title='other.' || id;" +
                "INSERT INTO series VALUES(3,'Gamma','gamma','ep',NULL); INSERT INTO series_episodes VALUES(4,'S01E01',1,1,'ep',3);" +
                "INSERT INTO episode_releases VALUES(9,4,'720p hdtv h264',0,1,'Gamma.S01E01','2021')");

            fixture.Import();

            Assert.Equal(generation.Id, fixture.Store.SourceGeneration(Owner)!.Id);
            Assert.All(titles, row => Assert.Contains(row, fixture.Table("native_release_title")));
            Refused(fixture, "history-not-complete");
            Refused(fixture, "history-not-complete", "Beta");
            // A series the stored releases say nothing about is not evidence either.
            Refused(fixture, "source-generation-contradicted", "Gamma");

            // The original database does not know Gamma, whose releases stay unaccounted for,
            // so the contradiction is not withdrawn.
            File.WriteAllBytes(fixture.LegacyPath, original);
            fixture.Import();
            Refused(fixture, "history-not-complete", "Gamma");
            Refused(fixture, "source-generation-contradicted");
        }

        [Fact]
        public void ADifferentDatabaseWithOtherIdsIsAReplacedSource()
        {
            using var fixture = Imported();
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("UPDATE episode_releases SET id=id+100");

            var report = fixture.Import();

            Assert.Contains(report.Issues, issue => issue.Code == "source-replaced");
            Assert.Equal("source-replaced", fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Refused(fixture, "history-not-complete");

            File.WriteAllBytes(fixture.LegacyPath, original);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Assert.Null(fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Available(fixture);
            Available(fixture, "Beta");
        }

        [Fact]
        public void AContradictionIsNotWithdrawnWhileASeriesCannotBeCompared()
        {
            using var fixture = Imported();
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("UPDATE episode_releases SET title='other' WHERE id=4");
            fixture.Import();

            File.WriteAllBytes(fixture.LegacyPath, original);
            // Beta cannot be read in full, so nothing shows its ids are the stored ones.
            fixture.Legacy("UPDATE episode_releases SET quality='nonsense' WHERE id=4");
            fixture.Import();

            Assert.Equal("source-release-id-reused", fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Refused(fixture, "source-generation-contradicted");
        }

        [Fact]
        public void ASeriesNoneOfWhoseStoredReleasesSurvivesStaysUnestablished()
        {
            using var fixture = Imported(Library.Replace("(4,3,'720p hdtv h264',0,1,", "(4,3,'720p hdtv h264',0,0,"));
            fixture.Legacy("DELETE FROM episode_releases WHERE id=4;" +
                "INSERT INTO episode_releases VALUES(8,3,'720p hdtv h264',0,0,'Beta.new','2021')");

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Refused(fixture, "source-continuity-unestablished", "Beta");
            Assert.Equal("no-surviving-occurrence", fixture.Evidence("Beta").ContinuityReason);
            Assert.Null(fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Available(fixture);
            // Repeating the same import does not turn the new rows into proof.
            fixture.Import();
            Refused(fixture, "source-continuity-unestablished", "Beta");

            // One of them still missing is not enough either; every stored release is.
            fixture.Legacy("DELETE FROM episode_releases WHERE id=8;" +
                "INSERT INTO episode_releases VALUES(4,3,'720p hdtv h264',0,0,'Beta.S01E01.720p-secret','2020')");
            fixture.Import();
            Refused(fixture, "source-continuity-unestablished", "Beta");
            fixture.Legacy("INSERT INTO episode_releases VALUES(8,3,'720p hdtv h264',0,0,'Beta.new','2021')");
            fixture.Import();
            Available(fixture, "Beta");
        }

        /// <summary>Importing a replaced source a second time must not make it the original.</summary>
        [Fact]
        public void AReplacedSourceStaysContradictedWhenImportedAgain()
        {
            using var fixture = Imported(Library.Replace("0,1,'", "0,0,'"));
            fixture.Legacy("UPDATE episode_releases SET id=id+100, title='other.' || id");

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
                Assert.Equal("source-replaced", fixture.Store.SourceGeneration(Owner)!.Contradiction);
                Refused(fixture, "source-generation-contradicted");
            }
        }

        [Fact]
        public void AConflictDoesNotEraseThatASeriesWasNotShownToContinue()
        {
            using var fixture = Imported(Library.Replace("(4,3,'720p hdtv h264',0,1,", "(4,3,'720p hdtv h264',0,0,"));
            fixture.Legacy("DELETE FROM episode_releases WHERE id=4;" +
                "INSERT INTO episode_releases VALUES(8,3,'720p hdtv h264',0,0,'Beta.new','2021')");
            fixture.Import();
            fixture.Legacy("UPDATE episode_releases SET title='Beta.changed' WHERE id=8");
            fixture.Import();
            fixture.Legacy("UPDATE episode_releases SET title='Beta.new' WHERE id=8");

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal("no-surviving-occurrence", fixture.Evidence("Beta").ContinuityReason);
            Assert.False(fixture.Evidence("Beta").Available);
        }

        [Fact]
        public void ASeriesMissingFromTheSourceIsConflicted()
        {
            using var fixture = Imported();
            fixture.Legacy("DELETE FROM series WHERE id=2; DELETE FROM series_tasks WHERE series_id=2;" +
                "DELETE FROM series_episodes WHERE series_id=2; DELETE FROM episode_releases WHERE id=4");

            fixture.Import();

            var evidence = fixture.Evidence("Beta");
            Assert.Equal((NativeSourceContinuity.Conflicted, "series-missing-from-source"), (evidence.Continuity, evidence.ContinuityReason));
            Available(fixture);
        }

        [Theory]
        [InlineData("OccurrenceWritten", false)]
        [InlineData("OccurrenceWritten", true)]
        [InlineData("Verifying", false)]
        [InlineData("Verifying", true)]
        public void AnInterruptedImportLeavesNoEvidenceAndARetryEstablishesIt(string stage, bool afterAnEarlierImport)
        {
            using var fixture = new Fixture(Library);
            if (afterAnEarlierImport) fixture.Import();
            fixture.Legacy("INSERT INTO episode_releases VALUES(5,2,'720p hdtv h264',1,1,'Alpha.S01E02.PROPER','2021')");
            var titles = afterAnEarlierImport ? fixture.Table("native_release_title") : null;
            using var cancellation = new CancellationTokenSource();

            var report = fixture.Import(cancellation.Token, (observed, _) =>
            {
                if (observed.ToString() == stage) cancellation.Cancel();
            });

            Assert.Equal(LegacyImportOutcome.Cancelled, report.Outcome);
            Refused(fixture, "history-not-complete");
            var interrupted = fixture.Evidence("Alpha");
            Assert.Equal((NativeSourceContinuity.Unknown, false), (interrupted.Continuity, interrupted.TitlesComplete));
            // Inside the transaction of the first series nothing of it was kept.
            if (stage == "OccurrenceWritten")
                Assert.Equal(titles ?? [], fixture.Table("native_release_title"));

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Available(fixture);
        }

        [Fact]
        public void AFailedImportDoesNotLeaveEarlierEvidenceCurrent()
        {
            using var fixture = Imported();
            fixture.Legacy("INSERT INTO episode_releases VALUES(5,2,'720p hdtv h264',1,1,'Alpha.S01E02.PROPER','2021')");

            var report = fixture.Import(observe: (stage, _) =>
            {
                if (stage == LegacyImportStage.OccurrenceWritten) throw new IOException("disk");
            });

            Assert.Equal(LegacyImportOutcome.PersistenceFailed, report.Outcome);
            Refused(fixture, "history-not-complete");
        }

        [Fact]
        public void ARejectedSourceTouchesNoEvidence()
        {
            using var fixture = Imported();
            var before = SourceTables.SelectMany(fixture.Table).ToArray();
            fixture.Legacy("INSERT INTO series_alternate_names VALUES(9,'x','x',99)");

            Assert.Equal(LegacyImportOutcome.SourceRejected, fixture.Import().Outcome);

            Assert.Equal(before, SourceTables.SelectMany(fixture.Table));
        }

        [Fact]
        public void GenerationsAndEvidenceAreOwnerScoped()
        {
            using var fixture = Imported();
            var series = fixture.Series("Alpha").Id;

            Assert.Equal("series-unknown", fixture.Store.SourceEvidence("owner-2", series).Refusal);
            Assert.Null(fixture.Store.SourceGeneration("owner-2"));
            new LegacySeriesImporter(fixture.Store).Import("owner-2", fixture.LegacyPath);

            Assert.NotEqual(fixture.Store.SourceGeneration(Owner)!.Id, fixture.Store.SourceGeneration("owner-2")!.Id);
            var other = fixture.Store.ResolveSeries("owner-2", "Alpha")!.Id;
            Assert.Equal(fixture.Evidence("Alpha").Digest, fixture.Store.SourceEvidence("owner-2", other).Digest);
        }

        [Fact]
        public void ReadingEvidenceWritesNothingAndCanBeCancelled()
        {
            using var fixture = Imported();
            var tables = VersionFourTables.Concat(SourceTables).SelectMany(fixture.Table).ToArray();

            fixture.Evidence("Alpha");
            Assert.ThrowsAny<OperationCanceledException>(() =>
                fixture.Store.SourceEvidence(Owner, fixture.Series("Alpha").Id, new CancellationToken(true)));

            Assert.Equal(tables, VersionFourTables.Concat(SourceTables).SelectMany(fixture.Table));
        }

        // ---------- Adopted history ----------

        /// <summary>The basis of the generation is permanent: no later import verifies it.</summary>
        [Fact]
        public void HistoryAdoptedFromAChangedSourceNeverBecomesEvidence()
        {
            using var fixture = Imported();
            fixture.State(DowngradeToFour);
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("UPDATE series_tasks SET name='other' WHERE id=2");
            fixture.Reopen();
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            var generation = fixture.Table("native_source_generation");
            var occurrences = fixture.Table("native_release_occurrence");
            var ordered = fixture.Ordered("Alpha");

            void StillUnverified()
            {
                foreach (var name in new[] { "Alpha", "Beta" })
                {
                    Refused(fixture, "source-adoption-unverified", name);
                    Assert.Equal("adopted-changed-source", fixture.Evidence(name).GenerationBasis);
                    Assert.Equal(NativeOrderingStatus.Ordered, fixture.Store.OrderedHistory(Owner, fixture.Series(name).Id).Status);
                }
                Assert.Equal(generation, fixture.Table("native_source_generation"));
            }

            StillUnverified();
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            StillUnverified();
            Assert.Equal(occurrences, fixture.Table("native_release_occurrence"));
            Assert.Equal(ordered, fixture.Ordered("Alpha"));
            // Going back to the very file of the version 4 import proves nothing either.
            File.WriteAllBytes(fixture.LegacyPath, original);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            fixture.Reopen();
            StillUnverified();
            // The scope is the generation, so a series first seen afterwards is refused too.
            fixture.Legacy("INSERT INTO series VALUES(3,'Gamma','gamma','ep',NULL); INSERT INTO series_episodes VALUES(4,'S01E01',1,1,'ep',3);" +
                "INSERT INTO episode_releases VALUES(9,4,'720p hdtv h264',0,1,'Gamma.S01E01','2021')");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Refused(fixture, "source-adoption-unverified", "Gamma");
        }

        /// <summary>
        /// The generation is stored before any title. An adoption of the same file that stops
        /// early must not take the missing titles from another file and still call it the same.
        /// </summary>
        [Theory]
        [InlineData(1L, true)]
        [InlineData(2L, true)]
        [InlineData(1L, false)]
        public void AnInterruptedAdoptionFinishedFromAnotherFileIsAChangedSourceAdoption(long stopAt, bool sourceChanges)
        {
            using var fixture = Imported();
            fixture.State(DowngradeToFour);
            fixture.Reopen();
            using var cancellation = new CancellationTokenSource();
            var report = fixture.Import(cancellation.Token, (stage, id) =>
            {
                if (stage == LegacyImportStage.SeriesAcquiring && id == stopAt) cancellation.Cancel();
            });
            Assert.Equal(LegacyImportOutcome.Cancelled, report.Outcome);
            var generation = fixture.Store.SourceGeneration(Owner)!;
            Assert.Equal("adopted-same-source", generation.Basis);

            if (sourceChanges) fixture.Legacy("UPDATE episode_releases SET title='Beta.retitled' WHERE id=4");
            fixture.Reopen();
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            fixture.Reopen();
            fixture.Import();

            Assert.Equal(generation.Id, fixture.Store.SourceGeneration(Owner)!.Id);
            if (!sourceChanges)
            {
                Available(fixture);
                Available(fixture, "Beta");
                return;
            }
            Assert.Equal("adopted-changed-source", fixture.Store.SourceGeneration(Owner)!.Basis);
            Refused(fixture, "source-adoption-unverified");
            Refused(fixture, "source-adoption-unverified", "Beta");
        }

        [Fact]
        public void AFinishedSameFileAdoptionStaysEvidenceWhenTheSourceMovesOn()
        {
            using var fixture = Imported();
            fixture.State(DowngradeToFour);
            fixture.Reopen();
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            fixture.Legacy("INSERT INTO episode_releases VALUES(5,2,'720p hdtv h264',1,1,'Alpha.S01E02.PROPER','2021')");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Available(fixture);
            Available(fixture, "Beta");
            Assert.Equal("adopted-same-source", fixture.Evidence("Alpha").GenerationBasis);
        }

        // ---------- Retained occurrences ----------

        [Fact]
        public void ARetainedOccurrenceWithholdsEvidenceUntilTheOriginalReturns()
        {
            using var fixture = Imported();
            var original = File.ReadAllBytes(fixture.LegacyPath);
            var digest = fixture.Evidence("Alpha").Digest;
            var occurrences = fixture.Table("native_release_occurrence");
            var titles = fixture.Table("native_release_title");
            var ordered = fixture.Ordered("Alpha");
            fixture.Legacy("DELETE FROM episode_releases WHERE id=2");

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
                fixture.Reopen();
                Refused(fixture, "retained-occurrence-not-in-source");
                Assert.Equal(occurrences, fixture.Table("native_release_occurrence"));
                Assert.Equal(titles, fixture.Table("native_release_title"));
                Assert.Equal(ordered, fixture.Ordered("Alpha"));
                Assert.Null(fixture.Store.SourceGeneration(Owner)!.Contradiction);
            }

            File.WriteAllBytes(fixture.LegacyPath, original);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Available(fixture);
            Assert.Equal(digest, fixture.Evidence("Alpha").Digest);
            Assert.Null(fixture.Evidence("Alpha").ContinuityReason);
        }

        // ---------- Contradiction recovery ----------

        [Theory]
        [InlineData("UPDATE episode_releases SET title='Alpha.other' WHERE id=2", "DELETE FROM episode_releases WHERE id=2")]
        [InlineData("UPDATE episode_releases SET title='Alpha.other' WHERE id=2", "UPDATE episode_releases SET title=NULL WHERE id=2")]
        [InlineData("UPDATE episode_releases SET quality='1080p' WHERE id=2", "DELETE FROM episode_releases WHERE id=2")]
        [InlineData("UPDATE episode_releases SET episode_id=3 WHERE id=2", "DELETE FROM episode_releases WHERE id=2")]
        public void AContradictionOutlivesTheDisappearanceOfTheConflictingRelease(string conflict, string disappearance)
        {
            using var fixture = Imported();
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy(conflict);
            fixture.Import();
            var contradicted = fixture.Table("native_source_generation");
            Assert.Equal("source-release-id-reused", fixture.Store.SourceGeneration(Owner)!.Contradiction);

            File.WriteAllBytes(fixture.LegacyPath, original);
            fixture.Legacy(disappearance);
            for (var i = 0; i < 2; i++)
            {
                // Nothing in this source conflicts and every series completes.
                Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
                fixture.Reopen();
                Assert.Equal(contradicted, fixture.Table("native_source_generation"));
                Refused(fixture, "source-generation-contradicted");
                Refused(fixture, "source-generation-contradicted", "Beta");
                Assert.Equal(NativeOrderingStatus.Ordered, fixture.Store.OrderedHistory(Owner, fixture.Series("Alpha").Id).Status);
            }

            // Every stored release is observed again as it was stored.
            File.WriteAllBytes(fixture.LegacyPath, original);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            fixture.Reopen();
            Assert.Null(fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Available(fixture);
            Available(fixture, "Beta");
        }

        [Fact]
        public void AnInterruptedRecoveryLeavesTheContradiction()
        {
            using var fixture = Imported();
            var original = File.ReadAllBytes(fixture.LegacyPath);
            fixture.Legacy("UPDATE episode_releases SET title='Alpha.other' WHERE id=2");
            fixture.Import();
            File.WriteAllBytes(fixture.LegacyPath, original);
            using var cancellation = new CancellationTokenSource();

            fixture.Import(cancellation.Token, (stage, _) =>
            {
                if (stage == LegacyImportStage.Verifying) cancellation.Cancel();
            });
            fixture.Reopen();

            Assert.Equal("source-release-id-reused", fixture.Store.SourceGeneration(Owner)!.Contradiction);
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Available(fixture);
        }

        // ---------- Writers outside an import ----------

        [Theory]
        [InlineData("alias-added", "source-evidence-stale")]
        [InlineData("alias-removed", "source-evidence-stale")]
        [InlineData("begin", "source-evidence-stale")]
        [InlineData("identification", "source-evidence-stale")]
        [InlineData("season", "source-evidence-stale")]
        [InlineData("record", "ordering-unavailable")]
        [InlineData("another-run", "ordering-unavailable")]
        [InlineData("invalidated", "history-not-complete")]
        public void AChangeOutsideTheImportWithdrawsTheEvidence(string change, string refusal)
        {
            using var fixture = Imported();
            var series = fixture.Series("Alpha").Id;
            switch (change)
            {
                case "alias-added": fixture.Store.AddSeriesAlias(Owner, series, "Alpha Native"); break;
                case "alias-removed": fixture.Store.RemoveSeriesAlias(Owner, series, "Alpha Again"); break;
                case "begin": fixture.Store.SetSeriesBegin(Owner, series, "S01E02"); break;
                case "identification": fixture.Store.SetSeriesIdentification(Owner, series, "date"); break;
                case "season": fixture.Store.RecordSeason(Owner, series, 3, true, "native"); break;
                case "record": fixture.Store.RecordEpisode(Owner, series, "S01E09", Quality, 0, NativeEpisodeState.Downloaded, "native"); break;
                case "another-run":
                    var run = fixture.Store.StartImportRun(Owner).Id;
                    fixture.Store.VerifyImportSeries(Owner, run, series);
                    fixture.Store.FinishImportRun(Owner, run, NativeStateStore.ImportStatusCompleted);
                    fixture.Store.MarkHistoryComplete(Owner, series, run);
                    break;
                case "invalidated": fixture.Store.MarkHistoryIncomplete(Owner, series); break;
            }

            Assert.Equal(refusal, fixture.Store.SourceEvidence(Owner, series).Refusal);
            Assert.Null(fixture.Store.SourceEvidence(Owner, series).Digest);
            Available(fixture, "Beta");
        }

        [Fact]
        public void TheStoreNeverChangesAStoredTitle()
        {
            using var fixture = Imported();
            var series = fixture.Series("Alpha").Id;
            var tables = fixture.Table("native_release_title").Concat(fixture.Table("native_release_occurrence"))
                .Concat(fixture.Table("native_series_source")).ToArray();
            var run = fixture.Store.StartImportRun(Owner).Id;
            fixture.Store.VerifyImportSeries(Owner, run, series);
            var generation = fixture.Store.SourceGeneration(Owner)!.Id;
            var input = new NativeSeriesSourceInput(generation, NativeSourceContinuity.Established, null, 1, 1, null, 1);

            Assert.Throws<NativeSeriesConflictException>(() => fixture.Store.RecordImportOccurrences(Owner, run, series,
                [new(9, "S01E09", Quality, 0, true, Sha("new")), new(1, "S01E01", Quality, 0, true, Sha("changed"))], source: input));
            Assert.Throws<NativeSeriesConflictException>(() => fixture.Store.RecordImportOccurrences(Owner, run, series, [],
                source: input with { GenerationId = "N0" }));

            Assert.Equal(tables, fixture.Table("native_release_title").Concat(fixture.Table("native_release_occurrence"))
                .Concat(fixture.Table("native_series_source")));
            // One reference, (generation, source release id), names one release of one series.
            Assert.Throws<SqliteException>(() => fixture.State(
                $"INSERT INTO native_release_title SELECT owner,'S0',source_release_id,generation_id,title_digest,import_run,recorded FROM native_release_title WHERE source_release_id=1"));
        }

        // ---------- Series digest ----------

        private static string? Digest(string change, string name = "Alpha", string rows = Library)
        {
            using var fixture = new Fixture(rows);
            if (change.Length > 0) fixture.Legacy(change);
            return fixture.SourceDigest(name);
        }

        private const string WithPack = "INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1);" +
            "INSERT INTO season_releases VALUES(1,1,'720p hdtv h264',0,1,'pack','2020')";

        /// <summary>Format 1, written out. A change here is a new format number.</summary>
        [Fact]
        public void FormatOneIsPinned()
        {
            var text = string.Concat(new[]
            {
                "flexget.net/series-evidence/1", "show", "ep", "ep", null,
                "0", "1", "S01E01",
                "1", "1", "S01E01", "720p hdtv h264", "0", "1", Sha(Original),
                "0"
            }.Select(value => value is null ? "~" : Encoding.UTF8.GetByteCount(value) + ":" + value));

            Assert.Equal(Sha(text), Digest("", "Show", One(Original)));
        }

        [Fact]
        public void TheSameEvidenceHasTheSameDigestWhateverOrderItIsStoredIn()
        {
            const string reordered = """
                INSERT INTO series VALUES(2,'Beta','beta','ep',NULL),(1,'Alpha','alpha','ep',NULL);
                INSERT INTO series_alternate_names VALUES(7,'Alpha More','alpha more',1),(8,'Alpha Again','alpha again',1);
                INSERT INTO series_tasks VALUES(5,2,'tv'),(6,1,'different');
                INSERT INTO series_episodes VALUES(9,'S01E02',1,2,'ep',1),(3,'S01E01',1,1,'ep',2),(12,'S01E01',1,1,'ep',1);
                INSERT INTO episode_releases VALUES
                    (4,3,'720p hdtv h264',0,1,'Beta.S01E01.720p-secret','1999'),
                    (3,9,'720p hdtv h264',0,1,'Alpha.S01E02.720p-secret','1999'),
                    (2,12,'720p hdtv h264',1,0,'Alpha.S01E01.PROPER.720p-secret','1999'),
                    (1,12,'720p hdtv h264',0,1,'Alpha.S01E01.720p-secret','1999');
                """;

            Assert.Equal(Digest(""), Digest("", rows: reordered));
            Assert.Equal(Digest(""), Digest("UPDATE episode_releases SET quality='720p HDTV h264' WHERE id=1"));
        }

        [Theory]
        [InlineData("UPDATE episode_releases SET downloaded=1 WHERE id=2")]
        [InlineData("UPDATE episode_releases SET title='Alpha.S01E01.720p-secret ' WHERE id=1")]
        [InlineData("UPDATE episode_releases SET proper_count=2 WHERE id=2")]
        [InlineData("UPDATE episode_releases SET quality='1080p' WHERE id=2")]
        [InlineData("UPDATE series_alternate_names SET alt_name='Alpha Anew', alt_name_normalized='alpha anew' WHERE id=1")]
        [InlineData("UPDATE series SET begin_episode_id=2 WHERE id=1")]
        [InlineData("UPDATE series SET identified_by=NULL WHERE id=1")]
        // The same two releases in the other order.
        [InlineData("UPDATE episode_releases SET id=id+10 WHERE id=1; UPDATE episode_releases SET id=1 WHERE id=2; UPDATE episode_releases SET id=2 WHERE id=11")]
        [InlineData("UPDATE episode_releases SET id=40 WHERE id=3")]
        [InlineData("INSERT INTO series_episodes VALUES(9,'S01E03',1,3,'ep',1)")]
        [InlineData(WithPack)]
        public void AnyEvidenceAcceptanceDependsOnChangesTheDigest(string change)
        {
            var changed = Digest(change);

            Assert.NotNull(changed);
            Assert.NotEqual(Digest(""), changed);
        }

        [Fact]
        public void ADownloadedSeasonReleaseChangesTheDigestAndAnUndownloadedSeasonDoesNot()
        {
            var pack = Digest(WithPack);

            Assert.NotEqual(pack, Digest(WithPack + "; INSERT INTO season_releases VALUES(2,1,'1080p',0,1,'pack2','2020')"));
            Assert.Equal(pack, Digest(WithPack + "; INSERT INTO season_releases VALUES(2,1,'1080p',0,0,'pack2','2020')"));
            Assert.Equal(Digest(""), Digest(WithPack + "; UPDATE season_releases SET downloaded=0"));
        }

        [Theory]
        [InlineData("UPDATE episode_releases SET title='x' WHERE id=4")]
        [InlineData("UPDATE series SET begin_episode_id=3 WHERE id=2")]
        [InlineData("UPDATE series_tasks SET name='other'; UPDATE episode_releases SET first_seen='2031'")]
        public void WhatDoesNotConcernTheSeriesLeavesItsDigest(string change) => Assert.Equal(Digest(""), Digest(change));

        [Theory]
        [InlineData("UPDATE episode_releases SET title=NULL WHERE id=3")]
        [InlineData("UPDATE episode_releases SET quality='nonsense' WHERE id=3")]
        [InlineData("UPDATE series SET identified_by='date' WHERE id=1")]
        [InlineData("INSERT INTO series_episodes VALUES(9,'special',1,3,'special',1)")]
        [InlineData("DROP TABLE season_releases; INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1)")]
        public void UnknownOrIncompleteEvidenceHasNoDigest(string change) => Assert.Null(Digest(change));

        [Fact]
        public void ADownloadedPackIsPartOfAvailableEvidence()
        {
            using var fixture = Imported(Library + WithPack);

            Available(fixture);
        }

        /// <summary>One series, Show, with one downloaded release.</summary>
        private static string One(string title) =>
            "INSERT INTO series VALUES(1,'Show','show','ep',NULL); INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1);" +
            $"INSERT INTO episode_releases VALUES(1,1,'{Quality}',0,1,'{title}','2020');";

        private sealed class Fixture : IDisposable
        {
            private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-source-evidence-" + Guid.NewGuid().ToString("N"));
            public string LegacyPath => Path.Combine(folder, "legacy.sqlite");
            public string StatePath => Path.Combine(folder, "state.sqlite");
            public NativeStateStore Store { get; private set; }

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

            public void Reopen() => Store = Open();

            private static void Execute(string path, string sql, string? value = null)
            {
                using var db = new SqliteConnection($"Data Source={path};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                if (value is not null) command.Parameters.AddWithValue("@value", value);
                command.ExecuteNonQuery();
            }

            public void Legacy(string sql, string? value = null) => Execute(LegacyPath, sql, value);
            public void State(string sql) => Execute(StatePath, sql);

            public SqliteConnection OpenState()
            {
                var db = new SqliteConnection($"Data Source={StatePath};Pooling=False");
                db.Open();
                return db;
            }

            public string[] Table(string table)
            {
                using var db = OpenState();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT * FROM " + table;
                using var row = command.ExecuteReader();
                var rows = new List<string>();
                while (row.Read())
                    rows.Add(table + "|" + string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
                return [.. rows.Order(StringComparer.Ordinal)];
            }

            public bool HasTable(string table)
            {
                using var db = OpenState();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name";
                command.Parameters.AddWithValue("@name", table);
                return command.ExecuteScalar() is not null;
            }

            public long SchemaVersion()
            {
                using var db = OpenState();
                return NativeStateMigrator.ReadVersion(db);
            }

            public LegacyImportReport Import(CancellationToken cancellation = default, Action<LegacyImportStage, long?>? observe = null) =>
                new LegacySeriesImporter(Store).Import(Owner, LegacyPath, cancellation, observe: observe);

            public NativeSeriesRecord Series(string name) => Store.ResolveSeries(Owner, name)!;
            /// <summary>The ordered releases of a series, as text so that two reads compare.</summary>
            public string Ordered(string name)
            {
                var history = Store.OrderedHistory(Owner, Series(name).Id);
                return JsonSerializer.Serialize(new { history.Status, history.Releases, history.DownloadedSeasonPack });
            }
            public NativeSourceEvidence Evidence(string name) => Store.SourceEvidence(Owner, Series(name).Id);
            public IReadOnlyDictionary<long, string> Titles(string name) => Store.ReleaseTitleDigests(Owner, Series(name).Id);

            /// <summary>The digest computed from the source as it is now.</summary>
            public string? SourceDigest(string name) => SeriesEvidenceDigest.Compute(
                LegacySeriesExtractor.Extract(LegacyPath).Series.Single(series => series.Name == name));

            public void Dispose()
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
            }
        }
    }
}
