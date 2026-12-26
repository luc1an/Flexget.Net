using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The corrective pass on the native series store. These tests cover the five reviewed
    /// findings: a failed import must invalidate the series it covered, a completed run may
    /// only complete the series it verified, the readiness lifecycle stages must not be
    /// reachable without verified history, a bounded history read must never return a prefix
    /// as if it were complete, and an import run must follow defined state transitions.
    /// </summary>
    public sealed class NativeStateCorrectiveTests
    {
        private const string Owner = "owner-1";
        private const string Other = "owner-2";

        // ---------- Finding A: a failed import invalidates the series it covered ----------

        [Fact]
        public void AFailedImportInvalidatesTheSeriesItCovered()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, series.Id, run.Id);

            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusFailed);

            // The series that was waiting for the run is no longer complete.
            Assert.Equal(NativeHistoryState.Incomplete, store.ReadHistoryState(Owner, series.Id));
            Assert.NotEqual(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void AConflictedImportInvalidatesTheSeriesItCovered()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, series.Id, run.Id);

            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusConflicted);

            Assert.Equal(NativeHistoryState.Conflicted, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void AFailedImportInvalidatesASeriesThatWasAlreadyComplete()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            // A first run verifies the series.
            var first = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, first.Id, series.Id);
            store.FinishImportRun(Owner, first.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, first.Id);
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));

            // A second run covers the series again and fails.
            var second = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, second.Id, series.Id);
            store.FinishImportRun(Owner, second.Id, NativeStateStore.ImportStatusFailed);

            Assert.NotEqual(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void AFailedImportLeavesUnrelatedSeriesAlone()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var covered = store.RegisterSeries(Owner, "Covered");
            var untouched = store.RegisterSeries(Owner, "Untouched");

            // An earlier run verified the unrelated series.
            var first = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, first.Id, untouched.Id);
            store.FinishImportRun(Owner, first.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, untouched.Id, first.Id);

            // The failing run covers the other series only.
            var second = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, covered.Id, second.Id);
            store.FinishImportRun(Owner, second.Id, NativeStateStore.ImportStatusFailed);

            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, untouched.Id));
            Assert.NotEqual(NativeHistoryState.Complete, store.ReadHistoryState(Owner, covered.Id));
        }

        [Fact]
        public void AFailedImportLeavesOtherOwnersAlone()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var mine = store.RegisterSeries(Owner, "Show");
            var theirs = store.RegisterSeries(Other, "Show");
            var run = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, mine.Id, run.Id);

            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusFailed);

            Assert.NotEqual(NativeHistoryState.Complete, store.ReadHistoryState(Owner, mine.Id));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Other, theirs.Id));
        }

        [Fact]
        public void AFailedImportAdvancesTheEvidenceRevision()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, series.Id, run.Id);
            var before = store.ReadEvidenceRevision(Owner);

            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusFailed);

            Assert.True(store.ReadEvidenceRevision(Owner) > before);
        }

        [Fact]
        public void AnInterruptedImportLeavesTheSeriesUndecidedRatherThanComplete()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.MarkHistoryPending(Owner, series.Id, run.Id);

            // The process died before the run was finished. The run is still running and the
            // series is still waiting: never complete.
            Assert.Equal(NativeStateStore.ImportStatusRunning, store.GetImportRun(Owner, run.Id)!.Status);
            Assert.Equal(NativeHistoryState.Pending, store.ReadHistoryState(Owner, series.Id));
            Assert.NotEqual(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        // ---------- Finding B: completeness needs evidence of the specific series ----------

        [Fact]
        public void ACompletedRunCannotCompleteAnUnrelatedSeries()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var covered = store.RegisterSeries(Owner, "Covered");
            var unrelated = store.RegisterSeries(Owner, "Unrelated");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, covered.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);

            // The run finished successfully, but it never verified the other series.
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, unrelated.Id, run.Id));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, unrelated.Id));
        }

        [Fact]
        public void ACompletedRunThatCoveredTheSeriesCanCompleteIt()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);

            store.MarkHistoryComplete(Owner, series.Id, run.Id);

            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void ARunOfAnotherOwnerCannotCompleteASeries()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Other);
            store.FinishImportRun(Other, run.Id, NativeStateStore.ImportStatusCompleted);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, run.Id));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void AnEmptyHistoryIsOnlyCompleteWhenTheRunVerifiedIt()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);

            // The run covered the series and found no history. That is a verified empty
            // history, and it is only reachable through the explicit association.
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);

            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
            Assert.Empty(store.EpisodeHistory(Owner, series.Id));
        }

        [Fact]
        public void ASeriesWithoutARunIsNeverComplete()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, series.Id));
            Assert.Empty(store.EpisodeHistory(Owner, series.Id));
        }

        [Fact]
        public void TheImportSeriesAssociationIsDurableAndOwnerScoped()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);

            Assert.True(store.VerifyImportSeries(Owner, run.Id, series.Id));
            // Recording it again changes nothing.
            Assert.False(store.VerifyImportSeries(Owner, run.Id, series.Id));
            Assert.Equal(series.Id, Assert.Single(store.ImportSeries(Owner, run.Id)));
            Assert.Empty(store.ImportSeries(Other, run.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.VerifyImportSeries(Owner, run.Id, "missing"));
            Assert.Throws<NativeSeriesConflictException>(() => store.VerifyImportSeries(Owner, "missing-run", series.Id));
        }

        // ---------- Finding C: the readiness lifecycle stages ----------

        [Fact]
        public void ASeriesMayNotBecomeTrackedWithoutCompleteHistory()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Throws<NativeSeriesConflictException>(() => store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked));
            Assert.Equal(NativeSeriesLifecycle.Discovered, store.GetSeries(Owner, series.Id)!.Lifecycle);
        }

        [Fact]
        public void ASeriesMayNotBecomeActiveWithoutCompleteHistory()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            // The active stage implies operational readiness and may not be reached directly.
            Assert.Throws<NativeSeriesConflictException>(() => store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Active));
            Assert.Equal(NativeSeriesLifecycle.Discovered, store.GetSeries(Owner, series.Id)!.Lifecycle);
        }

        [Fact]
        public void ASeriesMayBecomeTrackedOrActiveWithCompleteHistory()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);

            Assert.Equal(NativeSeriesLifecycle.Tracked, store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked).Lifecycle);
            Assert.Equal(NativeSeriesLifecycle.Active, store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Active).Lifecycle);
        }

        [Fact]
        public void ATrackedSeriesThatBecomesIncompleteIsNoLongerTracked()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);
            store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked);

            store.MarkHistoryIncomplete(Owner, series.Id);

            var record = store.GetSeries(Owner, series.Id)!;
            Assert.Equal(NativeHistoryState.Incomplete, record.HistoryState);
            Assert.Equal(NativeSeriesLifecycle.Identified, record.Lifecycle);
        }

        [Fact]
        public void AnActiveSeriesThatBecomesConflictedIsNoLongerActive()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);
            store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Active);

            store.MarkHistoryConflicted(Owner, series.Id);

            var record = store.GetSeries(Owner, series.Id)!;
            Assert.Equal(NativeHistoryState.Conflicted, record.HistoryState);
            Assert.Equal(NativeSeriesLifecycle.Identified, record.Lifecycle);
        }

        [Fact]
        public void AConflictRecordedForASeriesWithdrawsItsReadiness()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);
            store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked);

            // Only a running import records conflicts.
            var later = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, later.Id, series.Id);
            store.RecordConflict(Owner, later.Id, "duplicate-release", "Two downloaded releases of one episode.", series.Id);

            Assert.Equal(NativeSeriesLifecycle.Identified, store.GetSeries(Owner, series.Id)!.Lifecycle);
            Assert.Equal(NativeHistoryState.Conflicted, store.ReadHistoryState(Owner, series.Id));
        }

        // ---------- Finding D: a bounded history read never returns a prefix ----------

        [Fact]
        public void TheEpisodeHistoryFailsWhenItDoesNotFit()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            fixture.InsertEpisodes(Owner, series.Id, NativeStateStore.MaximumEpisodeHistory + 1);

            Assert.Throws<NativeHistoryOverflowException>(() => store.EpisodeHistory(Owner, series.Id));
        }

        [Fact]
        public void TheEpisodeHistoryAtTheLimitIsStillRead()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            fixture.InsertEpisodes(Owner, series.Id, NativeStateStore.MaximumEpisodeHistory);

            Assert.Equal(NativeStateStore.MaximumEpisodeHistory, store.EpisodeHistory(Owner, series.Id).Count);
        }

        [Fact]
        public void TheEpisodeReleasesFailWhenTheyDoNotFit()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            fixture.InsertReleases(Owner, series.Id, "S01E01", NativeStateStore.MaximumEpisodeReleases + 1);

            Assert.Throws<NativeHistoryOverflowException>(() => store.EpisodeHistory(Owner, series.Id, "S01E01"));
            // The history of the whole series is unaffected: the overflow is per episode.
            Assert.Equal(NativeStateStore.MaximumEpisodeReleases + 1, store.EpisodeHistory(Owner, series.Id).Count);
        }

        [Fact]
        public void TheSeasonHistoryFailsWhenItDoesNotFit()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            fixture.InsertSeasons(Owner, series.Id, NativeStateStore.MaximumSeasonHistory + 1);

            Assert.Throws<NativeHistoryOverflowException>(() => store.SeasonHistory(Owner, series.Id));
        }

        [Fact]
        public void TheSeasonHistoryAtTheLimitIsStillRead()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            fixture.InsertSeasons(Owner, series.Id, NativeStateStore.MaximumSeasonHistory);

            Assert.Equal(NativeStateStore.MaximumSeasonHistory, store.SeasonHistory(Owner, series.Id).Count);
        }

        // ---------- Finding E: the import run transitions ----------

        [Fact]
        public void ARunningStatusIsNotATerminalStatus()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);

            Assert.Throws<ArgumentException>(() => store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusRunning));

            // The run is untouched and still running.
            var record = store.GetImportRun(Owner, run.Id)!;
            Assert.Equal(NativeStateStore.ImportStatusRunning, record.Status);
            Assert.Null(record.Finished);
        }

        [Fact]
        public void AFinishedRunNoLongerAcceptsProgress()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);

            Assert.Throws<NativeSeriesConflictException>(() =>
                store.UpdateImportRun(Owner, run.Id, 1, 1, 2, 2, 0, "cursor"));
        }

        [Fact]
        public void AFinishedRunCannotBeFinishedAgain()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted, "first");

            Assert.Throws<NativeSeriesConflictException>(() => store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted, "second"));
            Assert.Throws<NativeSeriesConflictException>(() => store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusFailed));

            // The record of what happened is not rewritten.
            var record = store.GetImportRun(Owner, run.Id)!;
            Assert.Equal(NativeStateStore.ImportStatusCompleted, record.Status);
            Assert.Equal("first", record.Report);
        }

        [Fact]
        public void AnInterruptedRunStaysResumable()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);

            // A run that was interrupted keeps its progress and can still be finished.
            store.UpdateImportRun(Owner, run.Id, 2, 2, 5, 5, 0, "series:2");
            var resumed = store.UpdateImportRun(Owner, run.Id, 3, 3, 9, 9, 0, "series:3");
            Assert.Equal(3, resumed.SeriesRead);
            Assert.Equal("series:3", resumed.Cursor);

            var finished = store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            Assert.Equal(NativeStateStore.ImportStatusCompleted, finished.Status);
            Assert.NotNull(finished.Finished);
        }

        [Fact]
        public void AFailedRunMayNotBeReopened()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusFailed);

            Assert.Throws<NativeSeriesConflictException>(() => store.UpdateImportRun(Owner, run.Id, 1, 1, 1, 1, 0));
            // A retry is a new run.
            var retry = store.StartImportRun(Owner);
            Assert.NotEqual(run.Id, retry.Id);
            Assert.Equal(NativeStateStore.ImportStatusRunning, store.GetImportRun(Owner, retry.Id)!.Status);
        }

        // ---------- Schema compatibility ----------

        [Fact]
        public void ASchemaVersionOneDatabaseUpgradesAndKeepsItsData()
        {
            using var fixture = new CorrectiveFixture();
            fixture.CreateVersionOneDatabase();
            fixture.InsertSeen("Show S01E01 720p");

            var store = fixture.Store();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.True(fixture.HasTable("native_import_series"));
            Assert.Equal("Show S01E01 720p", Assert.Single(store.Read(Owner).Seen).Value);
        }

        [Fact]
        public void TheCurrentSchemaHoldsEveryOwnedTable()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            foreach (var table in NativeStateSchema.OwnedTables)
                Assert.True(fixture.HasTable(table), $"The table {table} is missing.");
        }

        [Fact]
        public void AnImportRunOfAnotherOwnerIsNotFound()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);

            Assert.Null(store.GetImportRun(Other, run.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.FinishImportRun(Other, run.Id, NativeStateStore.ImportStatusCompleted));
            Assert.Empty(store.ImportSeries(Other, run.Id));
        }

        [Fact]
        public void AnEpisodeProvenanceReferenceMustNameARunOfTheOwner()
        {
            using var fixture = new CorrectiveFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            var foreignRun = store.StartImportRun(Other);

            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Owner, series.Id, "S01E01", "720p", 0,
                NativeEpisodeState.Discovered, "imported", importRun: "missing-run"));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Owner, series.Id, "S01E01", "720p", 0,
                NativeEpisodeState.Discovered, "imported", importRun: foreignRun.Id));
            Assert.Empty(store.EpisodeHistory(Owner, series.Id));

            // A run of the owner that covers the series is a valid provenance.
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            Assert.True(store.RecordEpisode(Owner, series.Id, "S01E01", "720p", 0,
                NativeEpisodeState.Discovered, "imported", importRun: run.Id));
            Assert.Equal(run.Id, Assert.Single(store.EpisodeHistory(Owner, series.Id)).ImportRun);
        }

        /// <summary>A temporary native state database used by the corrective tests.</summary>
        private sealed class CorrectiveFixture : IDisposable
        {
            public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "flexget-native-corrective-" + Guid.NewGuid().ToString("N"));
            public string StatePath => Path.Combine(DirectoryPath, "state.sqlite");
            public string LegacyPath => Path.Combine(DirectoryPath, "legacy.sqlite");

            public CorrectiveFixture() => Directory.CreateDirectory(DirectoryPath);

            public NativeStateStore Store(TimeProvider? clock = null) => new(Configuration(), clock ?? TimeProvider.System);

            public IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_STATE_DB"] = StatePath,
                ["FLEXGET_AUTH_DB"] = Path.Combine(DirectoryPath, "auth.sqlite"),
                ["FLEXGET_LEGACY_DB"] = LegacyPath
            }).Build();

            public SqliteConnection Open()
            {
                var connection = new SqliteConnection($"Data Source={StatePath};Pooling=False");
                connection.Open();
                return connection;
            }

            public long SchemaVersion()
            {
                using var db = Open();
                return NativeStateMigrator.ReadVersion(db);
            }

            public bool HasTable(string table)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name";
                command.Parameters.AddWithValue("@name", table);
                return Convert.ToInt64(command.ExecuteScalar()!) > 0;
            }

            /// <summary>A database in the layout of schema version one.</summary>
            public void CreateVersionOneDatabase()
            {
                using var db = Open();
                using (var command = db.CreateCommand())
                {
                    foreach (var statement in NativeStateSchema.Version1Statements)
                    {
                        command.CommandText = statement;
                        command.ExecuteNonQuery();
                    }
                    command.CommandText = """
                        INSERT INTO native_schema_meta(id,version,applied) VALUES(1,1,'2026-01-01T00:00:00.0000000Z')
                        ON CONFLICT(id) DO UPDATE SET version=excluded.version
                        """;
                    command.ExecuteNonQuery();
                }
            }

            public void InsertSeen(string value)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    INSERT INTO native_seen(owner,field,value,task,added,updated,receipt_id,entry_id,info_hash)
                    VALUES(@owner,'title',@value,'task-1','2026-01-01T00:00:00.0000000Z','2026-01-01T00:00:00.0000000Z','receipt-1','entry-1',NULL)
                    """;
                command.Parameters.AddWithValue("@owner", Owner);
                command.Parameters.AddWithValue("@value", value);
                command.ExecuteNonQuery();
            }

            /// <summary>Inserts episode history rows directly, to reach a bound quickly.</summary>
            public void InsertEpisodes(string owner, string seriesId, int count)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < @count)
                    INSERT INTO native_episode_history(id,owner,series_id,identifier,quality,proper_count,episode_state,downloaded,origin,provenance,import_run,recorded)
                    SELECT 'E'||x,@owner,@series,'S01E'||printf('%02d',x),'720p webdl h264',0,'discovered',0,'imported',NULL,NULL,'2026-01-01T00:00:00.0000000Z' FROM n
                    """;
                command.Parameters.AddWithValue("@count", count);
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.ExecuteNonQuery();
            }

            /// <summary>Inserts releases of one episode directly.</summary>
            public void InsertReleases(string owner, string seriesId, string identifier, int count)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < @count)
                    INSERT INTO native_episode_history(id,owner,series_id,identifier,quality,proper_count,episode_state,downloaded,origin,provenance,import_run,recorded)
                    SELECT 'R'||x,@owner,@series,@identifier,'q'||x,0,'discovered',0,'imported',NULL,NULL,'2026-01-01T00:00:00.0000000Z' FROM n
                    """;
                command.Parameters.AddWithValue("@count", count);
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.Parameters.AddWithValue("@identifier", identifier);
                command.ExecuteNonQuery();
            }

            /// <summary>Inserts season rows directly.</summary>
            public void InsertSeasons(string owner, string seriesId, int count)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < @count)
                    INSERT INTO native_season_history(id,owner,series_id,season,pack_downloaded,origin,import_run,recorded)
                    SELECT 'H'||x,@owner,@series,x,0,'imported',NULL,'2026-01-01T00:00:00.0000000Z' FROM n
                    """;
                command.Parameters.AddWithValue("@count", count);
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.ExecuteNonQuery();
            }

            public void Dispose()
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(DirectoryPath, recursive: true); } catch (IOException) { }
            }
        }
    }
}
