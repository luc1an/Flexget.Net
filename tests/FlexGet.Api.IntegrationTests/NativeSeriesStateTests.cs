using System.Security.Cryptography;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The native series persistence foundation. The store owns the schema version, the series
    /// identity, the episode and season history, the import bookkeeping and the evidence
    /// revision. Nothing in this milestone changes a simulation or an execution decision.
    /// </summary>
    public sealed class NativeSeriesStateTests
    {
        private const string Owner = "owner-1";
        private const string Other = "owner-2";

        // ---------- 1, 2, 3: schema creation and upgrade ----------

        [Fact]
        public void AFreshDatabaseGetsTheCurrentSchema()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            foreach (var table in NativeStateSchema.OwnedTables)
                Assert.True(fixture.HasTable(table), $"The table {table} is missing.");
        }

        [Fact]
        public void AnExistingNativeDatabaseUpgradesWithoutDataLoss()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateUnversionedDatabase();

            // The database predates the schema version and has no version table at all.
            Assert.Equal(NativeStateSchema.Unversioned, fixture.SchemaVersion());
            Assert.False(fixture.HasTable(NativeStateSchema.MetaTable));

            var store = fixture.Store();

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            foreach (var table in NativeStateSchema.OwnedTables)
                Assert.True(fixture.HasTable(table), $"The table {table} is missing.");
        }

        [Fact]
        public void TheExistingSeenAndFailureRowsSurviveTheUpgrade()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateUnversionedDatabase();

            var store = fixture.Store();

            var snapshot = store.Read(Owner);
            var seen = Assert.Single(snapshot.Seen);
            Assert.Equal("title", seen.Field);
            Assert.Equal("Show S01E01 720p", seen.Value);
            Assert.Equal("receipt-1", seen.ReceiptId);
            var failure = Assert.Single(snapshot.Failures);
            Assert.Equal("Show S01E02 720p", failure.Title);
            Assert.Equal(2, failure.Count);
        }

        // ---------- 4: an interrupted migration ----------

        [Fact]
        public void AnInterruptedMigrationLeavesThePreviousSchemaIntact()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateUnversionedDatabase();

            using (var db = fixture.Open())
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, observe: index =>
                {
                    if (index == 1) throw new IOException("The migration was interrupted.");
                }));

            // The step rolled back completely: no version, no new table, no lost row.
            Assert.Equal(NativeStateSchema.Unversioned, fixture.SchemaVersion());
            Assert.False(fixture.HasTable(NativeStateSchema.MetaTable));
            Assert.False(fixture.HasTable("native_series"));
            Assert.Equal(1, fixture.SeenRowCount());

            // A later open completes the migration.
            var store = fixture.Store();
            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(1, fixture.SeenRowCount());
            Assert.Equal("Show S01E01 720p", Assert.Single(store.Read(Owner).Seen).Value);
        }

        [Fact]
        public void AnInterruptedMigrationOfAFreshDatabaseLeavesNoPartialSchema()
        {
            using var fixture = new NativeStateFixture();

            using (var db = fixture.Open())
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, observe: index =>
                {
                    if (index == 0) throw new IOException("The migration was interrupted.");
                }));

            // The whole schema is created in one transaction, so nothing at all is left behind.
            Assert.False(fixture.HasTable(NativeStateSchema.MetaTable));
            Assert.False(fixture.HasTable("native_seen"));
            Assert.False(fixture.HasTable("native_series"));

            // A later open creates the complete schema directly.
            var store = fixture.Store();
            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            foreach (var table in NativeStateSchema.OwnedTables)
                Assert.True(fixture.HasTable(table), $"The table {table} is missing.");
            Assert.NotNull(store);
        }

        [Fact]
        public void AnInterruptedMigrationIsIdempotentWhenItIsRepeated()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateUnversionedDatabase();

            using (var db = fixture.Open())
                Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, observe: index =>
                {
                    if (index == 2) throw new IOException("The migration was interrupted.");
                }));

            using (var db = fixture.Open())
                NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow);

            Assert.Equal(NativeStateSchema.CurrentVersion, fixture.SchemaVersion());
            Assert.Equal(1, fixture.SeenRowCount());
        }

        // ---------- 5: an unsupported schema version ----------

        [Fact]
        public void AnUnsupportedFutureSchemaVersionIsRefused()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateVersionedDatabase(999);
            var before = File.ReadAllBytes(fixture.StatePath);

            Assert.Throws<InvalidOperationException>(() => fixture.Store());

            // The refused database is not touched in any way.
            Assert.Equal(999, fixture.SchemaVersion());
            Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        }

        [Fact]
        public void AForeignDatabaseIsRefusedBeforeItIsModified()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateForeignDatabase();
            var before = File.ReadAllBytes(fixture.StatePath);

            Assert.Throws<InvalidOperationException>(() => fixture.Store());

            Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        }

        // ---------- 6: owner isolation ----------

        [Fact]
        public void OneOwnerNeverSeesTheRowsOfAnother()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Null(store.GetSeries(Other, series.Id));
            Assert.Null(store.ResolveSeries(Other, "Show"));
            Assert.Empty(store.ListSeries(Other));
            Assert.Empty(store.EpisodeHistory(Other, series.Id));
            Assert.Empty(store.SeriesAliases(Other, series.Id));
            Assert.Empty(store.SeriesTasks(Other, series.Id));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Other, series.Id));

            // A write by the other owner cannot touch the row of the first owner.
            Assert.Throws<NativeSeriesConflictException>(() => store.AddSeriesAlias(Other, series.Id, "Alias"));
            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Other, series.Id, "S01E01", "720p", 0,
                NativeEpisodeState.Discovered, "imported"));
            Assert.Empty(store.SeriesAliases(Owner, series.Id));
        }

        // ---------- 7: canonical name uniqueness ----------

        [Fact]
        public void TheCanonicalNameIsUniqueWithinAnOwner()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            var first = store.RegisterSeries(Owner, "Show");
            var second = store.RegisterSeries(Owner, "Show");

            Assert.Equal(first.Id, second.Id);
            Assert.Single(store.ListSeries(Owner));

            // A different spelling of the same name resolves to the same series.
            var third = store.RegisterSeries(Owner, "Show ");
            Assert.Equal(first.Id, third.Id);
            Assert.Single(store.ListSeries(Owner));

            // Another owner has its own series of the same name.
            var other = store.RegisterSeries(Other, "Show");
            Assert.NotEqual(first.Id, other.Id);
        }

        // ---------- 8: alias collisions ----------

        [Fact]
        public void AnAliasMayNotCollideWithAnotherSeries()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var show = store.RegisterSeries(Owner, "Show");
            var other = store.RegisterSeries(Owner, "Other");

            // The alias may not take the canonical name of another series.
            Assert.Throws<NativeSeriesConflictException>(() => store.AddSeriesAlias(Owner, show.Id, "Other"));
            // The alias may not take the alias of another series.
            Assert.True(store.AddSeriesAlias(Owner, show.Id, "Alias"));
            Assert.Throws<NativeSeriesConflictException>(() => store.AddSeriesAlias(Owner, other.Id, "Alias"));
            // The same alias twice is a no-op.
            Assert.False(store.AddSeriesAlias(Owner, show.Id, "Alias"));

            // A canonical name may not take the alias of another series.
            Assert.Throws<NativeSeriesConflictException>(() => store.RegisterSeries(Owner, "Alias"));

            // The alias resolves to its series, and the alias space is released with it.
            Assert.Equal(show.Id, store.ResolveSeries(Owner, "Alias")?.Id);
            Assert.True(store.RemoveSeriesAlias(Owner, show.Id, "Alias"));
            Assert.Null(store.ResolveSeries(Owner, "Alias"));
            Assert.True(store.AddSeriesAlias(Owner, other.Id, "Alias"));
        }

        [Fact]
        public void TheCanonicalNameOfTheSeriesItselfIsNotAnAlias()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var show = store.RegisterSeries(Owner, "Show");

            Assert.False(store.AddSeriesAlias(Owner, show.Id, "Show"));
            Assert.Empty(store.SeriesAliases(Owner, show.Id));
            Assert.Equal(show.Id, store.ResolveSeries(Owner, "Show")?.Id);
        }

        // ---------- 9: series lifecycle ----------

        [Fact]
        public void TheSeriesLifecycleIsPersisted()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Equal(NativeSeriesLifecycle.Discovered, series.Lifecycle);
            Assert.Equal(NativeHistoryState.None, series.HistoryState);

            var identified = store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Identified);
            Assert.Equal(NativeSeriesLifecycle.Identified, identified.Lifecycle);
            Assert.Equal(NativeSeriesLifecycle.Identified, store.GetSeries(Owner, series.Id)?.Lifecycle);

            var retired = store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Retired);
            Assert.Equal(NativeSeriesLifecycle.Retired, retired.Lifecycle);
        }

        [Fact]
        public void ASeriesIsOnlyTrackedWhenItsHistoryIsComplete()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Throws<NativeSeriesConflictException>(() => store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Tracked));
        }

        [Fact]
        public void TheIdentificationAndTheBeginArePersisted()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Equal(NativeIdentification.Auto, series.Identification);
            Assert.Null(series.BeginIdentifier);

            var identified = store.SetSeriesIdentification(Owner, series.Id, NativeIdentification.Episode);
            Assert.Equal(NativeIdentification.Episode, identified.Identification);
            Assert.Throws<ArgumentException>(() => store.SetSeriesIdentification(Owner, series.Id, "weird"));

            var begun = store.SetSeriesBegin(Owner, series.Id, "S01E04");
            Assert.Equal("S01E04", begun.BeginIdentifier);
            Assert.Throws<ArgumentException>(() => store.SetSeriesBegin(Owner, series.Id, "S1E4"));
            Assert.Null(store.SetSeriesBegin(Owner, series.Id, null).BeginIdentifier);
        }

        [Fact]
        public void TheTaskAssociationIsPersisted()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.True(store.SetSeriesTask(Owner, series.Id, "task-1", true));
            Assert.False(store.SetSeriesTask(Owner, series.Id, "task-1", true));
            Assert.Equal("task-1", Assert.Single(store.SeriesTasks(Owner, series.Id)));
            Assert.True(store.SetSeriesTask(Owner, series.Id, "task-1", false));
            Assert.Empty(store.SeriesTasks(Owner, series.Id));
        }

        // ---------- 10: episode history ----------

        [Fact]
        public void TheEpisodeHistoryIsUniqueAndNeverRegresses()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.True(store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Discovered, "imported"));
            // The same evidence again changes nothing.
            Assert.False(store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Discovered, "imported"));

            // A submission advances the episode, and it is never a download.
            Assert.True(store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Submitted, "submitted"));
            var submitted = Assert.Single(store.EpisodeHistory(Owner, series.Id));
            Assert.Equal(NativeEpisodeState.Submitted, submitted.State);
            Assert.False(submitted.Downloaded);

            // An earlier state never moves the history back.
            Assert.False(store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Discovered, "imported"));
            Assert.Equal(NativeEpisodeState.Submitted, Assert.Single(store.EpisodeHistory(Owner, series.Id)).State);

            // A different quality is a different release of the same episode.
            Assert.True(store.RecordEpisode(Owner, series.Id, "S01E01", "1080p webdl h264", 0, NativeEpisodeState.Discovered, "imported"));
            Assert.Equal(2, store.EpisodeHistory(Owner, series.Id).Count);
            Assert.Equal(2, store.EpisodeHistory(Owner, series.Id, "S01E01").Count);
            Assert.Empty(store.EpisodeHistory(Owner, series.Id, "S01E02"));
        }

        [Fact]
        public void ARecordedEpisodeIsNeverMarkedDownloadedByTheStore()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Submitted, "submitted");

            var submitted = Assert.Single(store.EpisodeHistory(Owner, series.Id));
            Assert.Equal(NativeEpisodeState.Submitted, submitted.State);
            Assert.False(submitted.Downloaded);

            // Only an explicit downloaded state carries the downloaded evidence.
            store.RecordEpisode(Owner, series.Id, "S01E02", "720p webdl h264", 0, NativeEpisodeState.Downloaded, "imported");
            var downloaded = Assert.Single(store.EpisodeHistory(Owner, series.Id, "S01E02"));
            Assert.Equal(NativeEpisodeState.Downloaded, downloaded.State);
            Assert.True(downloaded.Downloaded);
        }

        [Fact]
        public void RegisteringASeriesFabricatesNoEpisodeHistory()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.Empty(store.EpisodeHistory(Owner, series.Id));
            Assert.Empty(store.SeasonHistory(Owner, series.Id));
        }

        [Fact]
        public void AnEpisodeOfAnUnknownSeriesIsRefused()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            Assert.Throws<NativeSeriesConflictException>(() => store.RecordEpisode(Owner, "missing", "S01E01", "720p", 0,
                NativeEpisodeState.Discovered, "imported"));
        }

        // ---------- 11: season history ----------

        [Fact]
        public void TheSeasonHistoryIsPersistedAndNeverRegresses()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            Assert.True(store.RecordSeason(Owner, series.Id, 1, false, "imported"));
            Assert.False(store.RecordSeason(Owner, series.Id, 1, false, "imported"));

            var season = Assert.Single(store.SeasonHistory(Owner, series.Id));
            Assert.Equal(1, season.Season);
            Assert.False(season.PackDownloaded);

            // A downloaded season pack is evidence and is never forgotten.
            Assert.True(store.RecordSeason(Owner, series.Id, 1, true, "imported"));
            Assert.False(store.RecordSeason(Owner, series.Id, 1, false, "imported"));
            Assert.True(Assert.Single(store.SeasonHistory(Owner, series.Id)).PackDownloaded);
        }

        // ---------- 12: import metadata ----------

        [Fact]
        public void TheImportRunMetadataIsPersisted()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            var run = store.StartImportRun(Owner, "sha256:abc");
            Assert.Equal(NativeStateStore.ImportStatusRunning, run.Status);
            Assert.Equal("sha256:abc", run.SourceFingerprint);
            Assert.Null(run.Finished);

            store.UpdateImportRun(Owner, run.Id, seriesRead: 3, seriesWritten: 2, episodesRead: 10, episodesWritten: 9,
                conflicts: 1, cursor: "series:12");
            var updated = store.GetImportRun(Owner, run.Id)!;
            Assert.Equal(3, updated.SeriesRead);
            Assert.Equal(2, updated.SeriesWritten);
            Assert.Equal(10, updated.EpisodesRead);
            Assert.Equal(9, updated.EpisodesWritten);
            Assert.Equal(1, updated.Conflicts);
            Assert.Equal("series:12", updated.Cursor);

            var finished = store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted, "{\"ok\":true}");
            Assert.Equal(NativeStateStore.ImportStatusCompleted, finished.Status);
            Assert.NotNull(finished.Finished);
            Assert.Equal("{\"ok\":true}", finished.Report);

            var runs = store.ImportRuns(Owner);
            Assert.Single(runs);
            Assert.Equal(run.Id, runs[0].Id);
            Assert.Empty(store.ImportRuns(Other));
        }

        [Fact]
        public void AnImportRunOfAnotherOwnerIsNotFound()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);

            Assert.Null(store.GetImportRun(Other, run.Id));
            Assert.Throws<NativeSeriesConflictException>(() => store.UpdateImportRun(Other, run.Id, 1, 1, 1, 1, 0));
            Assert.Throws<NativeSeriesConflictException>(() => store.FinishImportRun(Other, run.Id, NativeStateStore.ImportStatusCompleted));
        }

        // ---------- 13: conflicts ----------

        [Fact]
        public void AConflictIsAttributableAndMarksTheSeries()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);

            var conflict = store.RecordConflict(Owner, run.Id, "ambiguous-name", "Two series claim the name.", series.Id);

            Assert.Equal(run.Id, conflict.RunId);
            Assert.Equal(series.Id, conflict.SeriesId);
            Assert.Equal("ambiguous-name", conflict.Kind);
            Assert.False(conflict.Resolved);

            var recorded = Assert.Single(store.ImportConflicts(Owner, run.Id));
            Assert.Equal(conflict.Id, recorded.Id);
            Assert.Empty(store.ImportConflicts(Other, run.Id));

            // A conflicted series never keeps a complete history.
            Assert.Equal(NativeHistoryState.Conflicted, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void AConflictOfAnUnknownSeriesIsRefused()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var run = store.StartImportRun(Owner);

            Assert.Throws<NativeSeriesConflictException>(() => store.RecordConflict(Owner, run.Id, "kind", "detail", "missing"));
        }

        // ---------- 14: history completeness ----------

        [Fact]
        public void ARegisteredSeriesHasNoHistoryAtAll()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            // Not complete, and not pending: the evidence is simply unknown.
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, series.Id));
            Assert.Empty(store.EpisodeHistory(Owner, series.Id));
        }

        [Fact]
        public void AnEmptyHistoryTableNeverBecomesCompleteOnItsOwn()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);

            // The run is not finished, so the history may not be complete.
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, run.Id));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, series.Id));

            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusFailed);
            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, run.Id));
            Assert.Equal(NativeHistoryState.None, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void OnlyACompletedRunMayEstablishACompleteHistory()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, "missing-run"));
            store.MarkHistoryPending(Owner, series.Id, run.Id);
            Assert.Equal(NativeHistoryState.Pending, store.ReadHistoryState(Owner, series.Id));

            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            var complete = store.MarkHistoryComplete(Owner, series.Id, run.Id);
            Assert.Equal(NativeHistoryState.Complete, complete.HistoryState);
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void AConflictedRunMayNotEstablishACompleteHistory()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);

            store.RecordConflict(Owner, run.Id, "duplicate-release", "Two downloaded releases of one episode.", series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);

            Assert.Throws<NativeSeriesConflictException>(() => store.MarkHistoryComplete(Owner, series.Id, run.Id));
            Assert.Equal(NativeHistoryState.Conflicted, store.ReadHistoryState(Owner, series.Id));
        }

        [Fact]
        public void OrdinaryStateWritersCannotInitializeAnEmptyBaseline()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);

            // Every storage operation the milestone offers is exercised here. None of them may
            // reach the state that only an audited operator action may establish.
            store.SetSeriesLifecycle(Owner, series.Id, NativeSeriesLifecycle.Identified);
            store.SetSeriesIdentification(Owner, series.Id, NativeIdentification.Episode);
            store.SetSeriesBegin(Owner, series.Id, "S01E01");
            store.AddSeriesAlias(Owner, series.Id, "Alias");
            store.SetSeriesTask(Owner, series.Id, "task-1", true);
            store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Downloaded, "imported");
            store.RecordSeason(Owner, series.Id, 1, true, "imported");
            store.MarkHistoryPending(Owner, series.Id, run.Id);
            store.MarkHistoryIncomplete(Owner, series.Id);
            store.MarkHistoryConflicted(Owner, series.Id);
            // The invalidations revoked the first run, so a new one has to verify the series.
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            var retry = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, retry.Id, series.Id);
            store.FinishImportRun(Owner, retry.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, retry.Id);

            var state = store.ReadHistoryState(Owner, series.Id);
            Assert.NotEqual(NativeHistoryState.InitializedEmpty, state);
            Assert.NotEqual("initialized-empty", fixture.HistoryStateOf(series.Id));
        }

        [Fact]
        public void AnIncompleteHistoryMayAlwaysBeWithdrawn()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);
            Assert.Equal(NativeHistoryState.Complete, store.ReadHistoryState(Owner, series.Id));

            // The trust only ever moves towards less trust without a new complete run.
            store.MarkHistoryIncomplete(Owner, series.Id);
            Assert.Equal(NativeHistoryState.Incomplete, store.ReadHistoryState(Owner, series.Id));
            store.MarkHistoryConflicted(Owner, series.Id);
            Assert.Equal(NativeHistoryState.Conflicted, store.ReadHistoryState(Owner, series.Id));
        }

        // ---------- 15 and 16: the evidence revision ----------

        [Fact]
        public void TheEvidenceRevisionAdvancesWithTheDecisionRelevantState()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            Assert.Equal(0, store.ReadEvidenceRevision(Owner));

            var series = store.RegisterSeries(Owner, "Show");
            Assert.Equal(1, store.ReadEvidenceRevision(Owner));

            store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Discovered, "imported");
            Assert.Equal(2, store.ReadEvidenceRevision(Owner));

            store.RecordSeason(Owner, series.Id, 1, true, "imported");
            Assert.Equal(3, store.ReadEvidenceRevision(Owner));

            store.SetSeriesTask(Owner, series.Id, "task-1", true);
            Assert.Equal(4, store.ReadEvidenceRevision(Owner));

            // A repeated record changes nothing, so the revision stays where it is.
            store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Discovered, "imported");
            Assert.Equal(4, store.ReadEvidenceRevision(Owner));
        }

        [Fact]
        public void TheEvidenceRevisionIsOwnerScoped()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            store.RegisterSeries(Owner, "Show");
            Assert.Equal(1, store.ReadEvidenceRevision(Owner));
            Assert.Equal(0, store.ReadEvidenceRevision(Other));
        }

        [Fact]
        public void UnrelatedChangesDoNotAdvanceTheEvidenceRevision()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            var revision = store.ReadEvidenceRevision(Owner);

            // The import bookkeeping is not decision relevant.
            var run = store.StartImportRun(Owner, "sha256:abc");
            store.UpdateImportRun(Owner, run.Id, 1, 1, 2, 2, 0, "cursor");
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted, "{}");
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));

            // The metadata and the artwork are presentation, not evidence.
            var target = new MetadataTarget("tv", "test", "identity-1", "Some Show");
            store.RegisterMetadata(Owner, target);
            store.SetSubmissionArtwork(Owner, "exec-1", "entry-1", target.Key);
            Assert.Equal(revision, store.ReadEvidenceRevision(Owner));
        }

        [Fact]
        public void AnEvidenceSnapshotCarriesTheRevisionItWasReadAt()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");

            var snapshot = store.ReadEvidence(Owner);
            Assert.Equal(store.ReadEvidenceRevision(Owner), snapshot.Revision);
            Assert.True(store.EvidenceUnchanged(Owner, snapshot.Revision));

            store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Discovered, "imported");

            Assert.False(store.EvidenceUnchanged(Owner, snapshot.Revision));
            Assert.True(store.EvidenceUnchanged(Owner, store.ReadEvidenceRevision(Owner)));
        }

        // ---------- 17: concurrency ----------

        [Fact]
        public async Task ConcurrentReadersAndWritersStayConsistent()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();
            var failures = new List<Exception>();

            var writers = Enumerable.Range(0, 8).Select(index => Task.Run(() =>
            {
                try { store.RegisterSeries(Owner, "Show " + index); }
                catch (Exception e) { lock (failures) failures.Add(e); }
            }));
            var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                try { store.ReadEvidence(Owner); store.ReadEvidenceRevision(Owner); store.ListSeries(Owner); }
                catch (Exception e) { lock (failures) failures.Add(e); }
            }));

            await Task.WhenAll(writers.Concat(readers));

            Assert.Empty(failures);
            Assert.Equal(8, store.ListSeries(Owner).Count);
        }

        // ---------- 18: restart and recovery ----------

        [Fact]
        public void TheStateSurvivesARestart()
        {
            using var fixture = new NativeStateFixture();
            string seriesId;
            long revision;
            {
                var store = fixture.Store();
                var series = store.RegisterSeries(Owner, "Show");
                seriesId = series.Id;
                store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Downloaded, "imported");
                var run = store.StartImportRun(Owner);
                store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
                revision = store.ReadEvidenceRevision(Owner);
            }

            var reopened = fixture.Store();
            Assert.Equal(seriesId, reopened.GetSeries(Owner, seriesId)?.Id);
            Assert.Equal("Show", reopened.GetSeries(Owner, seriesId)?.CanonicalName);
            Assert.True(Assert.Single(reopened.EpisodeHistory(Owner, seriesId)).Downloaded);
            Assert.Equal(revision, reopened.ReadEvidenceRevision(Owner));
            Assert.Single(reopened.ImportRuns(Owner));
        }

        // ---------- 19: the legacy database stays read only ----------

        [Fact]
        public void TheNativeStoreRefusesToUseTheLegacyDatabasePath()
        {
            using var fixture = new NativeStateFixture();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_STATE_DB"] = fixture.LegacyPath,
                ["FLEXGET_AUTH_DB"] = Path.Combine(fixture.DirectoryPath, "auth.sqlite"),
                ["FLEXGET_LEGACY_DB"] = fixture.LegacyPath
            }).Build();

            Assert.Throws<InvalidOperationException>(() => new NativeStateStore(configuration, TimeProvider.System));
        }

        [Fact]
        public void TheNativeStoreNeverWritesToTheLegacyDatabase()
        {
            using var fixture = new NativeStateFixture();
            fixture.CreateLegacyDatabase();
            var before = SHA256.HashData(File.ReadAllBytes(fixture.LegacyPath));

            var store = fixture.Store();
            var series = store.RegisterSeries(Owner, "Show");
            store.RecordEpisode(Owner, series.Id, "S01E01", "720p webdl h264", 0, NativeEpisodeState.Downloaded, "imported");
            var run = store.StartImportRun(Owner);
            store.VerifyImportSeries(Owner, run.Id, series.Id);
            store.FinishImportRun(Owner, run.Id, NativeStateStore.ImportStatusCompleted);
            store.MarkHistoryComplete(Owner, series.Id, run.Id);

            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.LegacyPath)));
        }

        // ---------- 20: the existing behaviour is unchanged ----------

        [Fact]
        public void TheExistingSeenStateIsUnaffectedByTheNewTables()
        {
            using var fixture = new NativeStateFixture();
            var store = fixture.Store();

            // The remembered rows and the evidence revision live side by side. The revision of
            // an owner that never changed anything is zero, and the remembered rows are the
            // rows the decision engine already read.
            Assert.Equal(0, store.ReadEvidenceRevision(Owner));
            Assert.Empty(store.Read(Owner).Seen);
        }

        /// <summary>A temporary native state database with a separate legacy database beside it.</summary>
        private sealed class NativeStateFixture : IDisposable
        {
            public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "flexget-native-state-" + Guid.NewGuid().ToString("N"));
            public string StatePath => Path.Combine(DirectoryPath, "state.sqlite");
            public string LegacyPath => Path.Combine(DirectoryPath, "legacy.sqlite");

            public NativeStateFixture() => Directory.CreateDirectory(DirectoryPath);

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

            public int SeenRowCount()
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM native_seen";
                return Convert.ToInt32(command.ExecuteScalar() ?? 0L);
            }

            public string HistoryStateOf(string seriesId)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT history_state FROM native_series WHERE id=@id";
                command.Parameters.AddWithValue("@id", seriesId);
                return Convert.ToString(command.ExecuteScalar() ?? "") ?? "";
            }

            /// <summary>A database in the layout that existed before the schema was versioned.</summary>
            public void CreateUnversionedDatabase()
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE native_seen(owner TEXT NOT NULL, field TEXT NOT NULL, value TEXT NOT NULL, task TEXT NOT NULL, added TEXT NOT NULL, updated TEXT NOT NULL, receipt_id TEXT NOT NULL, entry_id TEXT NOT NULL, info_hash TEXT, PRIMARY KEY(owner, field, value));
                    CREATE TABLE native_failures(owner TEXT NOT NULL, id TEXT NOT NULL, title TEXT NOT NULL, url_hash TEXT NOT NULL, count INTEGER NOT NULL, retry_at TEXT, first_failed_at TEXT NOT NULL, last_failed_at TEXT NOT NULL, receipt_id TEXT NOT NULL, entry_id TEXT NOT NULL, PRIMARY KEY(owner, title, url_hash));
                    CREATE TABLE native_media_metadata(owner TEXT NOT NULL, key TEXT NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('tv','movie')), scope TEXT NOT NULL, identity TEXT NOT NULL, name TEXT NOT NULL, year INTEGER, tmdb_id INTEGER, selection TEXT NOT NULL DEFAULT 'none' CHECK(selection IN ('none','automatic','manual','cleared')), body TEXT, version INTEGER NOT NULL DEFAULT 0, updated TEXT, checked TEXT, status TEXT NOT NULL DEFAULT 'no_match', PRIMARY KEY(owner,key), CHECK(tmdb_id IS NULL OR tmdb_id>0));
                    CREATE TABLE native_submission_artwork(owner TEXT NOT NULL, execution_id TEXT NOT NULL, entry_id TEXT NOT NULL, metadata_key TEXT NOT NULL, PRIMARY KEY(owner,execution_id,entry_id), FOREIGN KEY(owner,metadata_key) REFERENCES native_media_metadata(owner,key));
                    CREATE TABLE native_submission_series_artwork(owner TEXT NOT NULL, identity TEXT NOT NULL, metadata_key TEXT NOT NULL, PRIMARY KEY(owner,identity), FOREIGN KEY(owner,metadata_key) REFERENCES native_media_metadata(owner,key));
                    INSERT INTO native_seen VALUES('owner-1','title','Show S01E01 720p','task-1','2026-01-01T00:00:00.0000000Z','2026-01-01T00:00:00.0000000Z','receipt-1','entry-1',NULL);
                    INSERT INTO native_failures VALUES('owner-1','F1','Show S01E02 720p','hash-1',2,NULL,'2026-01-01T00:00:00.0000000Z','2026-01-01T00:00:00.0000000Z','receipt-1','entry-2');
                    """;
                command.ExecuteNonQuery();
            }

            /// <summary>A database that claims a schema version this build does not know.</summary>
            public void CreateVersionedDatabase(long version)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE native_schema_meta(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL, applied TEXT NOT NULL);
                    INSERT INTO native_schema_meta VALUES(1,@version,'2026-01-01T00:00:00.0000000Z');
                    """;
                command.Parameters.AddWithValue("@version", version);
                command.ExecuteNonQuery();
            }

            /// <summary>A database that is not an application state store.</summary>
            public void CreateForeignDatabase()
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE somebody_elses_data(id INTEGER PRIMARY KEY, value TEXT); INSERT INTO somebody_elses_data VALUES(1,'private')";
                command.ExecuteNonQuery();
            }

            /// <summary>A read-only legacy library beside the native state.</summary>
            public void CreateLegacyDatabase()
            {
                using var db = new SqliteConnection($"Data Source={LegacyPath};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE series(id INTEGER PRIMARY KEY, name TEXT, name_lower TEXT, identified_by TEXT, begin_episode_id INTEGER);
                    CREATE TABLE series_tasks(series_id INTEGER, name TEXT);
                    CREATE TABLE series_alternate_names(series_id INTEGER, alt_name TEXT);
                    INSERT INTO series VALUES(1,'Show','show','ep',NULL);
                    """;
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
