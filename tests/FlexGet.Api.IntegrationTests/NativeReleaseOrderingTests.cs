using FlexGet.Api.Import;
using FlexGet.Api.State;
using FlexGet.StatefulCompatibility;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The persisted release order: what an import stores, how a later import may change it,
    /// when the ordered projection refuses, and the upgrade of a version 3 store. Every
    /// decision comparison uses the pinned Python expectations of the history it names.
    /// </summary>
    public sealed partial class NativeAcceptanceCompatibilityTests
    {
        private const string Origin = LegacySeriesImporter.Origin;

        /// <summary>The stored occurrences as (source id, identifier, proper, downloaded).</summary>
        private static (long, string, int, bool)[] Order(Fixture fixture, string name = "Show") =>
            fixture.Ordered(name).Releases.Select(r => (r.SourceReleaseId, r.Identifier, r.ProperCount, r.Downloaded)).ToArray();

        private static Fixture Imported(string history)
        {
            var fixture = new Fixture(("Show", HistoryOf(history)));
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            return fixture;
        }

        [Theory, MemberData(nameof(Histories))]
        public void EverySourceRowIsStoredInTheOrderOfItsLegacyId(string history)
        {
            var releases = HistoryOf(history);
            if (releases.Length == 0) return;
            using var fixture = Imported(history);

            Assert.Equal(releases.Select((r, i) => ((long)i + 1, r.Identifier, r.Proper, r.Downloaded)), Order(fixture));
        }

        [Fact]
        public void RowsOfOneKeyStayApartAndTheLastOneIsLast()
        {
            using var fixture = Imported("original-proper-original");

            // Two release records, three occurrences: the original came last.
            var series = fixture.Store.ResolveSeries(Owner, "Show")!;
            Assert.Equal(2, fixture.Store.EpisodeHistory(Owner, series.Id).Count);
            Assert.Equal([0, 1, 0], fixture.Ordered("Show").Releases.Select(r => r.ProperCount));
            var run = Assert.Single(fixture.Store.ImportRuns(Owner));
            Assert.All(fixture.Ordered("Show").Releases, r => Assert.Equal(run.Id, r.ImportRun));
            Assert.NotNull(run.SourceFingerprint);
        }

        /// <summary>Several series whose release ids alternate between them.</summary>
        [Fact]
        public void InterleavedReleaseIdsOfManySeriesKeepEachSeriesInOrder()
        {
            var histories = Pinned().Select(c => c.GetProperty("history").GetString()!).Distinct()
                .Where(history => history != "none").ToArray();
            var names = histories.Select((_, i) => "Show" + (char)('a' + i)).ToArray();
            using var fixture = new Fixture(interleaved: true, names.Select((name, i) => (name, HistoryOf(histories[i]))).ToArray());
            var report = fixture.Import();
            Assert.Equal(histories.Length, report.Completed);

            var legacy = fixture.LegacyAll(names);
            for (var i = 0; i < names.Length; i++)
            {
                var ids = fixture.Ordered(names[i]).Releases.Select(r => r.SourceReleaseId).ToArray();
                Assert.Equal(ids.Order(), ids);
                DecidesAsPython(histories[i], names[i], legacy.SeriesHistories.Single(h => h.SeriesName == names[i]), fixture.Native(names[i]));
            }
            // The ids really alternate: no series holds a contiguous block.
            Assert.Contains(names, name => fixture.Ordered(name).Releases is { Count: > 1 } rows &&
                rows[^1].SourceReleaseId - rows[0].SourceReleaseId >= rows.Count);
        }

        [Fact]
        public void AnUnchangedReimportAddsNothingAndKeepsTheOrder()
        {
            using var fixture = Imported("original-proper-original");
            var before = fixture.Ordered("Show").Releases.ToArray();
            var rows = fixture.Table("native_release_occurrence");

            for (var i = 0; i < 3; i++) Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal(before, fixture.Ordered("Show").Releases);
            Assert.Equal(rows, fixture.Table("native_release_occurrence"));
            Assert.Single(fixture.Table("native_history_ordering"));
        }

        /// <summary>
        /// Rows appended to the source, from one pinned history to another: a new original, a
        /// new proper, and rows under a key that is already held.
        /// </summary>
        [Theory]
        [InlineData("original", "original-proper")]
        [InlineData("original-proper", "original-proper-original")]
        [InlineData("original-proper", "three-ascending")]
        [InlineData("proper-original", "proper-original-proper")]
        [InlineData("original", "identical-originals")]
        [InlineData("original-proper", "respelled-original-last")]
        [InlineData("original-proper", "undownloaded-last")]
        public void AReimportAfterAppendedRowsDecidesAsTheLongerHistory(string before, string after)
        {
            using var fixture = Imported(before);
            var held = HistoryOf(before).Length;
            var rows = HistoryOf(after);
            Assert.Equal(HistoryOf(before), rows[..held]);
            for (var i = held; i < rows.Length; i++) fixture.Add(i + 1, rows[i]);

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.Equal(rows.Select((r, i) => ((long)i + 1, r.Identifier, r.Proper, r.Downloaded)), Order(fixture));
            DecidesAsPython(after, "Show", fixture.Legacy("Show"), fixture.Native("Show"));
        }

        [Fact]
        public void ARowThatBecomesDownloadedAdvances()
        {
            using var fixture = Imported("undownloaded-proper");
            fixture.Execute("UPDATE episode_releases SET downloaded=1 WHERE id=2");

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal([true, true], fixture.Ordered("Show").Releases.Select(r => r.Downloaded));
            DecidesAsPython("original-proper", "Show", fixture.Legacy("Show"), fixture.Native("Show"));
        }

        /// <summary>A row that was there keeps its place; the order is by id, not by import.</summary>
        [Fact]
        public void ARowWithAnEarlierIdTakesItsPlaceByThatId()
        {
            using var fixture = Imported("original-proper");
            fixture.Add(0, new("720p", 2, true));

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal([2, 0, 1], fixture.Ordered("Show").Releases.Select(r => r.ProperCount));
            DecidesAsPython("original-proper", "Show", fixture.Legacy("Show"), fixture.Native("Show"), onlyIf: false);
        }

        /// <summary>
        /// Changes to stored evidence. Each leaves every release key still downloaded, so only
        /// the occurrences can tell. Nothing is rewritten.
        /// </summary>
        [Theory]
        [InlineData("DELETE FROM episode_releases WHERE id=1", "downloaded-occurrence-not-in-source")]
        [InlineData("UPDATE episode_releases SET downloaded=0 WHERE id=1", "downloaded-occurrence-not-in-source")]
        [InlineData("UPDATE episode_releases SET proper_count=1 WHERE id=1", "release-occurrence-changed")]
        [InlineData("UPDATE episode_releases SET quality='1080p' WHERE id=1", "release-occurrence-changed")]
        [InlineData("INSERT INTO series_episodes VALUES(50,'S01E02',1,2,'ep',1); UPDATE episode_releases SET episode_id=50 WHERE id=1", "release-occurrence-changed")]
        [InlineData("DELETE FROM episode_releases WHERE id=3; INSERT INTO episode_releases VALUES(3,1,'720p',2,1,'t',NULL); INSERT INTO episode_releases VALUES(4,1,'720p',0,1,'t',NULL)", "downloaded-occurrence-not-in-source|release-occurrence-changed")]
        public void ChangedSourceEvidenceIsAConflictAndNothingIsRewritten(string change, string codes)
        {
            using var fixture = Imported("original-proper-original");
            var rows = fixture.Table("native_release_occurrence");
            var records = fixture.Table("native_episode_history");
            fixture.Execute(change);

            var report = fixture.Import();

            var series = Assert.Single(report.Series);
            Assert.Equal(LegacyImportSeriesStatus.Conflicted, series.Status);
            Assert.Contains(series.Issues, issue => codes.Split('|').Contains(issue.Code));
            Assert.Equal(rows, fixture.Table("native_release_occurrence"));
            Assert.Equal(records, fixture.Table("native_episode_history"));
            Assert.Equal(NativeOrderingStatus.HistoryNotComplete, fixture.Ordered("Show").Status);
            Assert.Empty(fixture.Ordered("Show").Releases);
            Assert.NotEmpty(fixture.Store.ImportConflicts(Owner, report.RunId));
        }

        [Fact]
        public void ARestoredSourceEstablishesTheOrderAgain()
        {
            using var fixture = Imported("original-proper-original");
            fixture.Execute("UPDATE episode_releases SET downloaded=0 WHERE id=1");
            fixture.Import();
            fixture.Execute("UPDATE episode_releases SET downloaded=1 WHERE id=1");

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            DecidesAsPython("original-proper-original", "Show", fixture.Legacy("Show"), fixture.Native("Show"));
        }

        [Fact]
        public void ARemovedUndownloadedRowIsKeptAndReported()
        {
            using var fixture = Imported("undownloaded-between");
            fixture.Execute("DELETE FROM episode_releases WHERE id=2");

            var report = fixture.Import();

            Assert.Equal(LegacyImportOutcome.Completed, report.Outcome);
            Assert.Contains(Assert.Single(report.Series).Issues, issue => issue.Code == "retained-occurrence");
            Assert.Equal([(1L, true), (2L, false), (3L, true)], fixture.Ordered("Show").Releases.Select(r => (r.SourceReleaseId, r.Downloaded)));
            DecidesAsPython("undownloaded-between", "Show", null, fixture.Native("Show"));
        }

        [Fact]
        public void TheOrderSurvivesARestart()
        {
            using var fixture = Imported("qualities-interleaved");
            var before = fixture.Ordered("Show").Releases.ToArray();

            fixture.Reopen();

            Assert.Equal(before, fixture.Ordered("Show").Releases);
            DecidesAsPython("qualities-interleaved", "Show", fixture.Legacy("Show"), fixture.Native("Show"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ACancelledImportLeavesTheStoredOrderAsItWas(bool afterAnEarlierImport)
        {
            using var fixture = new Fixture(("Show", HistoryOf("original-proper")));
            if (afterAnEarlierImport) fixture.Import();
            var rows = fixture.Table("native_release_occurrence");
            var marker = fixture.Table("native_history_ordering");
            fixture.Add(3, new("720p", 0, true));
            fixture.Add(4, new("720p", 2, true));
            using var cancellation = new CancellationTokenSource();
            var seen = 0;

            // Cancelled inside the transaction, with new rows already inserted.
            var report = fixture.Import(cancellation.Token, (stage, _) =>
            {
                if (stage == LegacyImportStage.OccurrenceWritten && ++seen == 3) cancellation.Cancel();
            });

            Assert.Equal((LegacyImportOutcome.Cancelled, 3), (report.Outcome, seen));
            Assert.Equal(rows, fixture.Table("native_release_occurrence"));
            Assert.Equal(marker, fixture.Table("native_history_ordering"));
            Assert.Equal(NativeOrderingStatus.HistoryNotComplete, fixture.Ordered("Show").Status);

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Assert.Equal([0, 1, 0, 2], fixture.Ordered("Show").Releases.Select(r => r.ProperCount));
        }

        [Fact]
        public void TheStoreRefusesDifferingRowsAsAWholeAndOnlyFromTheHoldingRun()
        {
            using var fixture = Imported("original-proper");
            var series = fixture.Store.ResolveSeries(Owner, "Show")!.Id;
            var rows = fixture.Table("native_release_occurrence");
            NativeSourceOccurrence[] differing = [new(7, "S01E01", "720p", 2, true), new(1, "S01E01", "720p", 1, true)];
            var finished = fixture.Store.ImportRuns(Owner).Single().Id;

            Assert.Throws<NativeSeriesConflictException>(() => fixture.Store.RecordImportOccurrences(Owner, finished, series, []));
            var stranger = fixture.Store.StartImportRun(Owner).Id;
            Assert.Throws<NativeSeriesConflictException>(() => fixture.Store.RecordImportOccurrences(Owner, stranger, series, []));
            var holder = fixture.Store.StartImportRun(Owner).Id;
            fixture.Store.VerifyImportSeries(Owner, holder, series);
            Assert.Throws<NativeSeriesConflictException>(() => fixture.Store.RecordImportOccurrences(Owner, holder, series, differing));

            Assert.Equal(rows, fixture.Table("native_release_occurrence"));
        }

        // ---------- Refusal: missing or contradicting evidence ----------

        [Theory]
        // A record written outside an import has no occurrence.
        [InlineData("record-added", "OrderingUnknown")]
        [InlineData("record-advanced", "OrderingUnknown")]
        [InlineData("occurrence-lost", "OrderingUnknown")]
        [InlineData("marker-lost", "OrderingUnknown")]
        [InlineData("occurrence-without-record", "OrderingInconsistent")]
        [InlineData("unreadable-quality", "OrderingInconsistent")]
        // A later run verified the series without establishing an order.
        [InlineData("verified-by-another-run", "OrderingUnknown")]
        [InlineData("invalidated", "HistoryNotComplete")]
        public void MissingOrderingEvidenceIsNeverReportedAsAHistory(string situation, string expected)
        {
            using var fixture = Imported("undownloaded-proper");
            var series = fixture.Store.ResolveSeries(Owner, "Show")!.Id;
            switch (situation)
            {
                case "record-added":
                    fixture.Store.RecordEpisode(Owner, series, "S01E02", "720p", 0, NativeEpisodeState.Downloaded, "native"); break;
                case "record-advanced":
                    fixture.Store.RecordEpisode(Owner, series, "S01E01", "720p", 1, NativeEpisodeState.Downloaded, "native"); break;
                case "occurrence-lost": fixture.State("DELETE FROM native_release_occurrence WHERE source_release_id=1"); break;
                case "marker-lost": fixture.State("DELETE FROM native_history_ordering"); break;
                case "occurrence-without-record": fixture.State("DELETE FROM native_episode_history WHERE proper_count=1"); break;
                case "unreadable-quality":
                    fixture.State("UPDATE native_release_occurrence SET quality='nonsense'; UPDATE native_episode_history SET quality='nonsense'"); break;
                case "verified-by-another-run":
                    var run = fixture.Store.StartImportRun(Owner).Id;
                    fixture.Store.VerifyImportSeries(Owner, run, series);
                    fixture.Store.FinishImportRun(Owner, run, NativeStateStore.ImportStatusCompleted);
                    fixture.Store.MarkHistoryComplete(Owner, series, run);
                    break;
                case "invalidated": fixture.Store.MarkHistoryIncomplete(Owner, series); break;
            }

            var history = fixture.Store.OrderedHistory(Owner, series);

            Assert.Equal(expected, history.Status.ToString());
            Assert.Empty(history.Releases);
            Assert.Null(history.Snapshot("Show"));
        }

        [Fact]
        public void TheProjectionIsOwnerScopedCancellableAndReadOnly()
        {
            using var fixture = Imported("original-proper");
            var series = fixture.Store.ResolveSeries(Owner, "Show")!.Id;
            var tables = fixture.Table("native_release_occurrence").Concat(fixture.Table("native_evidence_revision")).ToArray();

            Assert.Equal(NativeOrderingStatus.SeriesUnknown, fixture.Store.OrderedHistory("owner-2", series).Status);
            Assert.Empty(fixture.Store.ReleaseOccurrences("owner-2", series));
            Assert.ThrowsAny<OperationCanceledException>(() => fixture.Store.OrderedHistory(Owner, series, new CancellationToken(true)));
            fixture.Store.OrderedHistory(Owner, series);
            Assert.Equal(tables, fixture.Table("native_release_occurrence").Concat(fixture.Table("native_evidence_revision")));
        }

        [Fact]
        public void ADownloadedSeasonPackIsNotDecided()
        {
            using var fixture = new Fixture(("Show", HistoryOf("original")));
            fixture.Execute("INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1); INSERT INTO season_releases VALUES(1,1,'720p',0,1,'t',NULL)");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            var snapshot = fixture.Native("Show");

            Assert.False(snapshot.SeasonPacksAbsent);
            Assert.Equal(StateStatus.Unsupported,
                EpisodeAcceptanceEvaluator.Evaluate([Candidate("E1", "Show", "Show S01E01 720p", "720p", 0)], snapshot, new()).Status);
        }

        // ---------- Version 3 stores ----------

        private static readonly string[] VersionThreeTables = ["native_series", "native_series_alias", "native_series_task",
            "native_episode_history", "native_season_history", "native_import_runs", "native_import_conflicts",
            "native_import_series", "native_series_authority", "native_evidence_revision"];

        /// <summary>Versions 4 and 5 only add tables, so dropping them is exactly a version 3 store.</summary>
        private static void Downgrade(Fixture fixture) => fixture.State(
            "DROP TABLE native_generation_retirement; DROP TABLE native_archived_row; DROP TABLE native_release_event; DROP TABLE native_event_checkpoint; DROP TABLE native_source_generation; DROP TABLE native_release_title; DROP TABLE native_series_source;" +
            "DROP TABLE native_release_occurrence; DROP TABLE native_history_ordering; UPDATE native_schema_meta SET version=3");

        [Fact]
        public void AVersionThreeStoreKeepsItsDataAndHasNoOrderUntilAReimport()
        {
            using var fixture = new Fixture(("Show", HistoryOf("original-proper-original")), ("Other", HistoryOf("none")));
            fixture.Execute("INSERT INTO series_alternate_names VALUES(1,'Alias','alias',1); INSERT INTO series_tasks VALUES(1,1,'tv');" +
                "INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1)");
            fixture.Import();
            // A conflict record of an earlier run is part of what has to survive.
            fixture.Execute("UPDATE episode_releases SET downloaded=0 WHERE id=1");
            fixture.Import();
            fixture.Execute("UPDATE episode_releases SET downloaded=1 WHERE id=1");
            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
            Downgrade(fixture);
            var before = VersionThreeTables.SelectMany(fixture.Table).ToArray();
            Assert.Contains(before, row => row.StartsWith("native_import_conflicts|", StringComparison.Ordinal));

            fixture.Reopen();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(before, VersionThreeTables.SelectMany(fixture.Table));
            Assert.Empty(fixture.Table("native_release_occurrence"));
            foreach (var name in new[] { "Show", "Other" })
            {
                // Completeness and authority stand; the order is simply not known.
                Assert.Equal(NativeHistoryState.Complete, fixture.Store.ResolveSeries(Owner, name)!.HistoryState);
                Assert.Equal(NativeOrderingStatus.OrderingUnknown, fixture.Ordered(name).Status);
            }

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            DecidesAsPython("original-proper-original", "Show", null, fixture.Native("Show"));
            Assert.Equal(NativeOrderingStatus.Ordered, fixture.Ordered("Other").Status);
        }

        /// <summary>
        /// A release that was imported under version 3 and has left the source cannot be given
        /// a place, so its series stays without an order.
        /// </summary>
        [Fact]
        public void AVersionThreeRecordThatLeftTheSourceKeepsTheOrderUnknown()
        {
            using var fixture = Imported("undownloaded-proper");
            Downgrade(fixture);
            fixture.Execute("DELETE FROM episode_releases WHERE id=2");
            fixture.Reopen();

            Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);

            Assert.Equal(NativeOrderingStatus.OrderingUnknown, fixture.Ordered("Show").Status);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void AnInterruptedOrderingMigrationLeavesVersionThreeIntact(int statement)
        {
            using var fixture = Imported("original-proper");
            Downgrade(fixture);
            var before = VersionThreeTables.SelectMany(fixture.Table).ToArray();

            using (var db = fixture.OpenState())
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, Clock, index =>
                {
                    if (index == statement) throw new IOException("The migration was interrupted.");
                }));

            Assert.Equal(3, fixture.SchemaVersion());
            Assert.False(fixture.HasTable("native_release_occurrence"));
            Assert.False(fixture.HasTable("native_history_ordering"));
            Assert.Equal(before, VersionThreeTables.SelectMany(fixture.Table));
            fixture.Reopen();
            fixture.Reopen();
            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(before, VersionThreeTables.SelectMany(fixture.Table));
        }
    }
}
