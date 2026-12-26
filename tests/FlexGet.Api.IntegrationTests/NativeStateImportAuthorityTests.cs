using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The final corrective pass on the import state of the native series store: only the
    /// current verification authority of a series may complete it, a finished run is
    /// immutable, and a failed run never ignores an affected series.
    /// </summary>
    public sealed class NativeStateImportAuthorityTests
    {
        private const string Owner = "owner-1";
        private const string Other = "owner-2";
        private const string Completed = NativeStateStore.ImportStatusCompleted;
        private const string Failed = NativeStateStore.ImportStatusFailed;
        private const string Conflicted = NativeStateStore.ImportStatusConflicted;

        // ---------- Finding A: only the current authority completes a series ----------

        [Fact]
        public void AStaleRunCannotRestoreCompletenessAfterANewerRunFailed()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var first = Complete(store, series.Id);

            var second = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, second.Id, series.Id);
            store.FinishImportRun(Owner, second.Id, Failed);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, first));
            Assert.Equal(NativeHistoryState.Incomplete, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void ANewVerificationWithdrawsCompletenessAndReadinessAtOnce()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var first = Complete(store, series.Id);
            store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked);
            var revision = store.ReadEvidenceRevision(Owner);

            var second = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, second.Id, series.Id);

            var record = store.GetSeries(Owner, series.Id)!;
            Assert.Equal(NativeHistoryState.Pending, record.HistoryState);
            Assert.Equal(NativeSeriesLifecycle.Identified, record.Lifecycle);
            Assert.True(store.ReadEvidenceRevision(Owner) > revision);
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, first));
        }

        [Fact]
        public void OfOverlappingRunsOnlyTheLatestToAcquireTheSeriesMayCompleteIt()
        {
            using var fixture = new Fixture();
            var store = fixture.Store(new FrozenClock());
            var series = store.RegisterSeries(Owner, "Show");
            var older = store.StartImportRun(Owner);
            var newer = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, older.Id, series.Id);
            store.VerifyImportSeries(Owner, newer.Id, series.Id);
            // Repeating the call does not take the authority back.
            Assert.False(store.VerifyImportSeries(Owner, older.Id, series.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryPending(Owner, series.Id, older.Id));

            store.FinishImportRun(Owner, older.Id, Completed);
            store.FinishImportRun(Owner, newer.Id, Completed);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, older.Id));
            Assert.Equal(NativeHistoryState.Complete, store.MarkHistoryComplete(Owner, series.Id, newer.Id).HistoryState);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ASupersededFailedRunHasNoEffectInEitherOrder(bool failsFirst)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var older = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, older.Id, series.Id);
            var newer = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, newer.Id, series.Id);

            if (failsFirst) store.FinishImportRun(Owner, older.Id, Failed);
            store.FinishImportRun(Owner, newer.Id, Completed);
            store.MarkHistoryComplete(Owner, series.Id, newer.Id);
            if (!failsFirst) store.FinishImportRun(Owner, older.Id, Failed);

            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        // A superseded conflict: unfinished verification fails closed, verified history stays.

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ASupersededContradictionStopsAnUnfinishedVerification(bool atTermination)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var (series, older, newer) = Overlapping(store);

            Contradict(store, older, series, atTermination);
            store.FinishImportRun(Owner, newer, Completed);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series, newer));
            Assert.Equal(NativeHistoryState.Conflicted, store.ReadHistoryState(Owner, series));

            // A further verification recovers the series.
            Complete(store, series);
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ASupersededContradictionLeavesVerifiedHistoryAsItIs(bool atTermination)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var (series, older, newer) = Overlapping(store);
            store.FinishImportRun(Owner, newer, Completed);
            store.MarkHistoryComplete(Owner, series, newer);
            store.SetSeriesLifecycle(Owner, series, NativeSeriesLifecycle.Tracked);
            var revision = store.ReadEvidenceRevision(Owner);

            Contradict(store, older, series, atTermination);

            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series));
            Assert.Equal(NativeSeriesLifecycle.Tracked, store.GetSeries(Owner, series)!.Lifecycle);
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
            Assert.Equal(NativeHistoryState.Complete, store.MarkHistoryComplete(Owner, series, newer).HistoryState);
            // The contradiction is still on record.
            if (atTermination) Assert.Equal(Conflicted, store.GetImportRun(Owner, older)!.Status);
            else Assert.Equal(series, Assert.Single(store.ImportConflicts(Owner, older)).SeriesId);
        }

        [Fact]
        public void AConflictOfTheAuthorityWithholdsCompletionUntilALaterRun()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show").Id;
            var run = store.StartImportRun(Owner).Id;
            store.VerifyImportSeries(Owner, run, series);

            store.RecordConflict(Owner, run, "duplicate-release", "Two downloaded releases of one episode.", series);
            Assert.False(store.VerifyImportSeries(Owner, run, series));
            Assert.Equal(NativeHistoryState.Conflicted, store.MarkHistoryPending(Owner, series, run).HistoryState);
            store.FinishImportRun(Owner, run, Completed);
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series, run));

            Complete(store, series);
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series));
            Assert.Single(store.ImportConflicts(Owner, run));
        }

        [Fact]
        public void ARunThatDidNotCoverASeriesCannotReportAConflictForIt()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show").Id;
            var verified = Complete(store, series);
            var stranger = store.StartImportRun(Owner).Id;
            var foreign = store.StartImportRun(Other).Id;

            Assert.Throws<NativeSeriesConflictException>(() => store.RecordConflict(Owner, stranger, "kind", "detail", series));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordConflict(Owner, foreign, "kind", "detail", series));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordConflict(Other, foreign, "kind", "detail", series));

            Assert.Empty(store.ImportConflicts(Owner, stranger));
            Assert.Equal(NativeHistoryState.Complete, store.MarkHistoryComplete(Owner, series, verified).HistoryState);
            // A conflict that names no series stays possible for any running run.
            store.RecordConflict(Owner, stranger, "kind", "detail");
            Assert.Single(store.ImportConflicts(Owner, stranger));
        }

        // ---------- History writes on behalf of an import ----------

        [Fact]
        public void TheAuthorityMayWriteHistory()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show").Id;
            var run = store.StartImportRun(Owner).Id;
            store.VerifyImportSeries(Owner, run, series);

            Assert.True(store.RecordEpisode(Owner, series, "S01E01", "720p", 0, NativeEpisodeState.Submitted, "imported", importRun: run));
            Assert.False(Assert.Single(store.EpisodeHistory(Owner, series)).Downloaded);
            Assert.True(store.RecordEpisode(Owner, series, "S01E01", "720p", 0, NativeEpisodeState.Downloaded, "imported", importRun: run));
            Assert.False(store.RecordEpisode(Owner, series, "S01E01", "720p", 0, NativeEpisodeState.Discovered, "imported", importRun: run));
            Assert.True(store.RecordSeason(Owner, series, 1, true, "imported", run));

            Assert.True(Assert.Single(store.EpisodeHistory(Owner, series)).Downloaded);
        }

        [Theory]
        [InlineData("superseded")]
        [InlineData("uncovered")]
        [InlineData("revoked")]
        [InlineData("foreign")]
        [InlineData(Completed)]
        [InlineData(Failed)]
        [InlineData(Conflicted)]
        public void AnImportWithoutAuthorityWritesNoHistory(string situation)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show").Id;
            var run = store.StartImportRun(situation == "foreign" ? Other : Owner).Id;
            if (situation is not ("uncovered" or "foreign"))
            {
                store.VerifyImportSeries(Owner, run, series);
                store.RecordEpisode(Owner, series, "S01E01", "720p", 0, NativeEpisodeState.Submitted, "imported", importRun: run);
                store.RecordSeason(Owner, series, 1, false, "imported", run);
            }
            if (situation == "superseded") store.VerifyImportSeries(Owner, store.StartImportRun(Owner).Id, series);
            if (situation == "revoked") store.MarkHistoryIncomplete(Owner, series);
            if (situation is Completed or Failed or Conflicted) store.FinishImportRun(Owner, run, situation);
            var episodes = store.EpisodeHistory(Owner, series);
            var seasons = store.SeasonHistory(Owner, series).Select(season => (season.Season, season.PackDownloaded)).ToArray();
            var revision = store.ReadEvidenceRevision(Owner);

            // A change, a new row and a write that would change nothing are all refused.
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Owner, series, "S01E01", "720p", 0, NativeEpisodeState.Downloaded, "imported", importRun: run));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Owner, series, "S01E02", "720p", 0, NativeEpisodeState.Downloaded, "imported", importRun: run));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Owner, series, "S01E01", "720p", 0, NativeEpisodeState.Discovered, "imported", importRun: run));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordSeason(Owner, series, 1, true, "imported", run));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordSeason(Owner, series, 2, true, "imported", run));

            Assert.Equal(episodes, store.EpisodeHistory(Owner, series));
            Assert.Equal(seasons, store.SeasonHistory(Owner, series).Select(season => (season.Season, season.PackDownloaded)).ToArray());
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));

            // A native write without an import run behaves as before.
            Assert.True(store.RecordEpisode(Owner, series, "S01E03", "720p", 0, NativeEpisodeState.Submitted, "native"));
            Assert.True(store.RecordSeason(Owner, series, 3, true, "native"));
        }

        private static (string Series, string Older, string Newer) Overlapping(NativeStateStore store)
        {
            var series = store.RegisterSeries(Owner, "Show").Id;
            var older = store.StartImportRun(Owner).Id;
            store.VerifyImportSeries(Owner, older, series);
            var newer = store.StartImportRun(Owner).Id;
            store.VerifyImportSeries(Owner, newer, series);
            return (series, older, newer);
        }

        private static void Contradict(NativeStateStore store, string run, string series, bool atTermination)
        {
            if (atTermination) store.FinishImportRun(Owner, run, Conflicted);
            else store.RecordConflict(Owner, run, "duplicate-release", "Two downloaded releases of one episode.", series);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AnExplicitInvalidationCannotBeUndoneByAnEarlierRun(bool conflicted)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = Complete(store, series.Id);

            if (conflicted) store.MarkHistoryConflicted(Owner, series.Id);
            else store.MarkHistoryIncomplete(Owner, series.Id);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, run));
            Assert.NotEqual(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void ANewSuccessfulRunRecoversASeries()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var failing = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, series.Id, failing.Id);
            store.FinishImportRun(Owner, failing.Id, Failed);

            Complete(store, series.Id);

            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
            Assert.Equal(NativeSeriesLifecycle.Tracked,
                store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked).Lifecycle);
        }

        [Fact]
        public void RepeatingACompletionChangesNothing()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = Complete(store, series.Id);
            var revision = store.ReadEvidenceRevision(Owner);

            store.MarkHistoryComplete(Owner, series.Id, run);

            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        [Fact]
        public void TheAuthoritySurvivesARestart()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var older = Complete(store, series.Id);
            var newer = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, newer.Id, series.Id);

            var reopened = fixture.Store();
            Assert.Equal(NativeHistoryState.Pending, reopened.ReadHistoryState(Owner, series.Id));
            Assert.Throws<NativeSeriesConflictException>(() => reopened.MarkHistoryComplete(Owner, series.Id, older));
            reopened.FinishImportRun(Owner, newer.Id, Completed);
            reopened.MarkHistoryComplete(Owner, series.Id, newer.Id);
            Assert.Equal(NativeHistoryState.Complete, fixture.Store().ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void TheAuthorityOfOneOwnerIsUntouchedByAnother()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var mine = store.RegisterSeries(Owner, "Show");
            var theirs = store.RegisterSeries(Other, "Show");
            var myRun = Complete(store, mine.Id);
            var theirRun = store.StartImportRun(Other);

            Assert.Throws<NativeSeriesConflictException>(() => store.VerifyImportSeries(Other, theirRun.Id, mine.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryPending(Other, mine.Id, theirRun.Id));
            store.VerifyImportSeries(Other, theirRun.Id, theirs.Id);
            store.FinishImportRun(Other, theirRun.Id, Conflicted);

            Assert.Equal(NativeHistoryState.Complete, store.MarkHistoryComplete(Owner, mine.Id, myRun).HistoryState);
        }

        [Fact]
        public async Task ConcurrentRunsNeverCompleteASeriesWithoutItsAuthority()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var runs = Enumerable.Range(0, 8).Select(_ => store.StartImportRun(Owner).Id).ToArray();

            await Task.WhenAll(runs.Select(run => Task.Run(() => store.VerifyImportSeries(Owner, run, series.Id))));
            foreach (var run in runs) store.FinishImportRun(Owner, run, Completed);
            var completions = await Task.WhenAll(runs.Select(run => Task.Run(() =>
            {
                try { store.MarkHistoryComplete(Owner, series.Id, run); return true; }
                catch (NativeSeriesConflictException) { return false; }
            })));

            Assert.Single(completions, succeeded => succeeded);
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        // ---------- Findings B and D: a finished run is immutable ----------

        [Theory]
        [InlineData(Completed)]
        [InlineData(Failed)]
        [InlineData(Conflicted)]
        public void AFinishedRunAcquiresNoSeries(string status)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var covered = store.RegisterSeries(Owner, "Covered");
            var late = store.RegisterSeries(Owner, "Late");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, covered.Id);
            store.FinishImportRun(Owner, run.Id, status);
            var state = store.ReadHistoryState(Owner, covered.Id);
            var revision = store.ReadEvidenceRevision(Owner);

            Assert.Throws<NativeSeriesConflictException>(() => store.VerifyImportSeries(Owner, run.Id, late.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.VerifyImportSeries(Owner, run.Id, covered.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryPending(Owner, late.Id, run.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryPending(Owner, covered.Id, run.Id));

            Assert.Equal(covered.Id, Assert.Single(store.ImportSeries(Owner, run.Id)));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, late.Id));
            Assert.Equal(state, store.ReadHistoryState(Owner, covered.Id));
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        [Theory]
        [InlineData(Completed)]
        [InlineData(Failed)]
        [InlineData(Conflicted)]
        public void AFinishedRunRecordsNoConflict(string status)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, status);
            var state = store.ReadHistoryState(Owner, series.Id);
            var revision = store.ReadEvidenceRevision(Owner);

            Assert.Throws<NativeSeriesConflictException>(() => store.RecordConflict(Owner, run.Id, "kind", "detail", series.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordConflict(Owner, run.Id, "kind", "detail"));

            Assert.Empty(store.ImportConflicts(Owner, run.Id));
            Assert.Equal(state, store.ReadHistoryState(Owner, series.Id));
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        [Fact]
        public void RepeatedOperationsOfARunningRunChangeNothing()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, series.Id, run.Id);
            var revision = store.ReadEvidenceRevision(Owner);

            store.MarkHistoryPending(Owner, series.Id, run.Id);
            Assert.False(store.VerifyImportSeries(Owner, run.Id, series.Id));
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));

            store.RecordConflict(Owner, run.Id, "kind", "detail", series.Id);
            revision = store.ReadEvidenceRevision(Owner);
            store.RecordConflict(Owner, run.Id, "kind", "detail", series.Id);
            Assert.Single(store.ImportConflicts(Owner, run.Id));
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        // ---------- Finding C: no affected series is ever ignored ----------

        [Theory]
        [InlineData(Failed, "incomplete")]
        [InlineData(Conflicted, "conflicted")]
        public void ARunAtTheSeriesBoundInvalidatesEverySeries(string status, string expected)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);
            fixture.InsertCoveredSeries(Owner, run.Id, NativeStateStore.MaximumImportSeries - 1);
            var last = store.RegisterSeries(Owner, "Last");
            Assert.True(store.VerifyImportSeries(Owner, run.Id, last.Id));
            // A repeated association at the bound is not an overflow.
            Assert.False(store.VerifyImportSeries(Owner, run.Id, last.Id));
            Assert.Equal(NativeStateStore.MaximumImportSeries, store.ImportSeries(Owner, run.Id).Count);

            store.FinishImportRun(Owner, run.Id, status);

            Assert.Equal(NativeStateStore.MaximumImportSeries, fixture.SeriesCount(expected));
        }

        [Fact]
        public void ARunCannotAcquireMoreSeriesThanTheBound()
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);
            fixture.InsertCoveredSeries(Owner, run.Id, NativeStateStore.MaximumImportSeries);
            var extra = store.RegisterSeries(Owner, "Extra");
            var revision = store.ReadEvidenceRevision(Owner);

            Assert.Throws<NativeHistoryOverflowException>(() => store.VerifyImportSeries(Owner, run.Id, extra.Id));
            Assert.Throws<NativeHistoryOverflowException>(() => store.MarkHistoryPending(Owner, extra.Id, run.Id));

            Assert.Equal(NativeStateStore.MaximumImportSeries, store.ImportSeries(Owner, run.Id).Count);
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, extra.Id));
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        [Theory]
        [InlineData(Failed)]
        [InlineData(Conflicted)]
        public void ATerminationThatCannotCoverEverySeriesChangesNothing(string status)
        {
            using var fixture = new Fixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);
            // Only an earlier build could have written more associations than the bound.
            fixture.InsertCoveredSeries(Owner, run.Id, NativeStateStore.MaximumImportSeries + 1);
            var revision = store.ReadEvidenceRevision(Owner);

            Assert.Throws<NativeHistoryOverflowException>(() => store.FinishImportRun(Owner, run.Id, status));
            Assert.Throws<NativeHistoryOverflowException>(() => store.ImportSeries(Owner, run.Id));

            var record = store.GetImportRun(Owner, run.Id)!;
            Assert.Equal(NativeStateStore.ImportStatusRunning, record.Status);
            Assert.Null(record.Finished);
            Assert.Equal(NativeStateStore.MaximumImportSeries + 1, fixture.SeriesCount("pending"));
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        // ---------- Schema compatibility ----------

        [Fact]
        public void AVersionTwoDatabaseWithdrawsCompletenessThatHasNoAuthority()
        {
            using var fixture = new Fixture();
            fixture.CreateDatabase(2);
            fixture.InsertSeries(Owner, "S-complete", "tracked", "complete");
            fixture.InsertSeries(Owner, "S-pending", "identified", "pending");
            fixture.InsertSeries(Other, "S-none", "discovered", "none");
            fixture.InsertRun(Owner, "R-old", Completed);
            fixture.InsertAssociation(Owner, "R-old", "S-complete");

            var store = fixture.Store();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            var demoted = store.GetSeries(Owner, "S-complete")!;
            Assert.Equal(NativeHistoryState.Incomplete, demoted.HistoryState);
            Assert.Equal(NativeSeriesLifecycle.Identified, demoted.Lifecycle);
            Assert.Equal(NativeHistoryState.Incomplete, store.ReadHistoryState(Owner, "S-pending"));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Other, "S-none"));
            Assert.Equal(1, store.ReadEvidenceRevision(Owner));
            Assert.Equal(0, store.ReadEvidenceRevision(Other));
            // The association is kept as a record, but it is not an authority.
            Assert.Equal("S-complete", Assert.Single(store.ImportSeries(Owner, "R-old")));
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, "S-complete", "R-old"));

            // A new run recovers the series, and reopening does not withdraw it again.
            Complete(store, "S-complete");
            Assert.Equal(NativeHistoryState.Complete, fixture.Store().ReadHistoryState(Owner, "S-complete"));
        }

        [Fact]
        public void AVersionOneDatabaseUpgradesThroughEveryStep()
        {
            using var fixture = new Fixture();
            fixture.CreateDatabase(1);
            fixture.InsertSeries(Owner, "S-complete", "active", "complete");

            var store = fixture.Store();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(NativeHistoryState.Incomplete, store.ReadHistoryState(Owner, "S-complete"));
            Assert.Equal(NativeSeriesLifecycle.Identified, store.GetSeries(Owner, "S-complete")!.Lifecycle);
            Complete(store, "S-complete");
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, "S-complete"));
        }

        [Fact]
        public void AnInterruptedAuthorityMigrationLeavesVersionTwoIntact()
        {
            using var fixture = new Fixture();
            fixture.CreateDatabase(2);
            fixture.InsertSeries(Owner, "S-complete", "tracked", "complete");
            var statements = NativeStateSchema.Steps.Single(step => step.Version == 3).Statements.Length;

            using (var db = fixture.Open())
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, observe: index =>
                {
                    if (index == statements - 1) throw new IOException("The migration was interrupted.");
                }));

            Assert.Equal(2, fixture.SchemaVersion());
            Assert.Equal(1, fixture.SeriesCount("complete"));

            var store = fixture.Store();
            Assert.Equal(NativeHistoryState.Incomplete, store.ReadHistoryState(Owner, "S-complete"));
            Assert.Equal(1, store.ReadEvidenceRevision(Owner));
        }

        /// <summary>Verifies a series with a new successful run and returns the run.</summary>
        private static string Complete(NativeStateStore store, string seriesId)
        {
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, seriesId);
            store.FinishImportRun(Owner, run.Id, Completed);
            store.MarkHistoryComplete(Owner, seriesId, run.Id);
            return run.Id;
        }

        /// <summary>A clock that never moves, so no ordering can come from timestamps.</summary>
        private sealed class FrozenClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        }

        private sealed class Fixture : IDisposable
        {
            private const string Stamp = "2026-01-01T00:00:00.0000000Z";

            private string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "flexget-native-authority-" + Guid.NewGuid().ToString("N"));
            private string StatePath => Path.Combine(DirectoryPath, "state.sqlite");

            public Fixture() => Directory.CreateDirectory(DirectoryPath);

            public NativeStateStore Store(TimeProvider? clock = null) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_STATE_DB"] = StatePath,
                ["FLEXGET_AUTH_DB"] = Path.Combine(DirectoryPath, "auth.sqlite"),
                ["FLEXGET_LEGACY_DB"] = Path.Combine(DirectoryPath, "legacy.sqlite")
            }).Build(), clock ?? TimeProvider.System);

            public SqliteConnection Open()
            {
                var connection = new SqliteConnection($"Data Source={StatePath};Pooling=False");
                connection.Open();
                return connection;
            }

            private void Execute(string sql, params (string Name, object Value)[] parameters)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                command.ExecuteNonQuery();
            }

            public long SchemaVersion()
            {
                using var db = Open();
                return NativeStateMigrator.ReadVersion(db);
            }

            public int SeriesCount(string historyState)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM native_series WHERE history_state=@state";
                command.Parameters.AddWithValue("@state", historyState);
                return Convert.ToInt32(command.ExecuteScalar() ?? 0L);
            }

            /// <summary>A database in the layout of an earlier schema version.</summary>
            public void CreateDatabase(int version)
            {
                foreach (var step in NativeStateSchema.Steps.Where(step => step.Version <= version))
                    foreach (var statement in step.Statements) Execute(statement);
                Execute("INSERT INTO native_schema_meta(id,version,applied) VALUES(1,@version,@stamp)",
                    ("@version", version), ("@stamp", Stamp));
            }

            public void InsertSeries(string owner, string id, string lifecycle, string historyState) => Execute("""
                INSERT INTO native_series(id,owner,canonical_name,normalized_name,identification,begin_identifier,lifecycle,history_state,origin,created,updated)
                VALUES(@id,@owner,@id,@id,'auto',NULL,@lifecycle,@state,'configured',@stamp,@stamp)
                """, ("@id", id), ("@owner", owner), ("@lifecycle", lifecycle), ("@state", historyState), ("@stamp", Stamp));

            public void InsertRun(string owner, string id, string status) => Execute(
                "INSERT INTO native_import_runs(id,owner,started,status) VALUES(@id,@owner,@stamp,@status)",
                ("@id", id), ("@owner", owner), ("@status", status), ("@stamp", Stamp));

            public void InsertAssociation(string owner, string runId, string seriesId) => Execute(
                "INSERT INTO native_import_series(owner,run_id,series_id,recorded) VALUES(@owner,@run,@series,@stamp)",
                ("@owner", owner), ("@run", runId), ("@series", seriesId), ("@stamp", Stamp));

            /// <summary>
            /// Inserts pending series covered by a run directly, to reach the bound quickly. The
            /// run is the authority of each of them, where the schema records one.
            /// </summary>
            public void InsertCoveredSeries(string owner, string runId, int count)
            {
                const string Numbers = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < @count) ";
                (string, object)[] parameters = [("@count", count), ("@owner", owner), ("@run", runId), ("@stamp", Stamp)];
                Execute(Numbers + """
                    INSERT INTO native_series(id,owner,canonical_name,normalized_name,identification,begin_identifier,lifecycle,history_state,origin,created,updated)
                    SELECT 'S'||x,@owner,'bulk'||x,'bulk'||x,'auto',NULL,'discovered','pending','configured',@stamp,@stamp FROM n
                    """, parameters);
                Execute(Numbers + "INSERT INTO native_import_series(owner,run_id,series_id,recorded) SELECT @owner,@run,'S'||x,@stamp FROM n", parameters);
                if (NativeStateSchema.OwnedTables.Contains("native_series_authority"))
                    Execute(Numbers + "INSERT INTO native_series_authority(owner,series_id,run_id,recorded) SELECT @owner,'S'||x,@run,@stamp FROM n", parameters);
            }

            public void Dispose()
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(DirectoryPath, recursive: true); } catch (IOException) { }
            }
        }
    }
}
