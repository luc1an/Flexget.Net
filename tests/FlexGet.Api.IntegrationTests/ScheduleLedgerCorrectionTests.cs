using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private static SqliteConnection BaseConnection(ExecutionHistoryStore store) =>
        (SqliteConnection)typeof(ExecutionHistoryStore).GetMethod("Open", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(store, null)!;

    [Theory]
    [InlineData(ScheduleOccurrenceState.Claimed)]
    [InlineData(ScheduleOccurrenceState.Skipped)]
    [InlineData(ScheduleOccurrenceState.Finished)]
    public async Task AnInstantCannotBeClaimedAgainAfterDisableAndReenableAcrossRevisions(ScheduleOccurrenceState state)
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var original = f.Claim();
        if (state == ScheduleOccurrenceState.Skipped)
            original = f.Store.TransitionOccurrence("owner", original.Id, original.State, state, ScheduleOccurrenceReason.Cancelled);
        if (state == ScheduleOccurrenceState.Finished)
        {
            // Persist a historical completed receipt; Stage 2 still cannot produce this transition.
            f.Store.Save("owner", new("exec-finished", "series", "fixture", "execute", "completed", Anchor, Anchor, []));
            f.Sql($"UPDATE schedule_occurrences SET state='Finished',execution_id='exec-finished' WHERE id='{original.Id}';" +
                $"INSERT INTO schedule_transitions VALUES('{original.Id}',2,'Claimed','Running',{Anchor.UtcTicks},NULL,'exec-finished');" +
                $"INSERT INTO schedule_transitions VALUES('{original.Id}',3,'Running','Finished',{Anchor.UtcTicks},NULL,'exec-finished');");
            original = f.Store.GetOccurrence("owner", original.Id)!;
        }
        var beforeAudit = f.Store.GetOccurrenceTransitions("owner", original.Id);
        var disabled = f.Store.UpdateSchedule(Definition() with { Enabled = false }, Fingerprint);
        var enabled = f.Store.UpdateSchedule(disabled.Definition with { Enabled = true }, ChangedFingerprint);
        Assert.Equal(3, enabled.Definition.Revision);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            f.Store.ClaimOccurrence("owner", "series-hourly", i % 2 == 0 ? 3 : 1, original.ScheduledAt, ChangedFingerprint))));
        Assert.All(results, result => { Assert.Equal(ScheduleClaimStatus.Existing, result.Status); Assert.Equal(original, result.Occurrence); });
        Assert.Equal(1, original.Revision); Assert.Equal(Fingerprint, original.ConfigurationFingerprint);
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(beforeAudit, f.Store.GetOccurrenceTransitions("owner", original.Id));
        Assert.Equal(ScheduleClaimStatus.RevisionConflict, f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(2), Fingerprint).Status);
        f.Restart();
        Assert.Equal(original, f.Store.ClaimOccurrence("owner", "series-hourly", 3, original.ScheduledAt, ChangedFingerprint).Occurrence);
    }

    [Fact]
    public void SqlitePreventsASecondRevisionFromClaimingAnAlreadyReservedInstant()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); f.Claim();
        f.Store.UpdateSchedule(Definition() with { Trigger = new IntervalTrigger(7200, Anchor) }, ChangedFingerprint);
        var error = Assert.Throws<SqliteException>(() => f.Sql("""
            INSERT INTO schedule_occurrences SELECT 'different-revision-id',schedule_id,2,scheduled_ticks,
                owner,task,fingerprint,state,claimed_ticks,updated_ticks,NULL,reason FROM schedule_occurrences;
            """));
        Assert.Equal(19, error.SqliteErrorCode); Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
    }

    [Fact]
    public async Task AClaimRacingWithAnEditAndANewRevisionClaimStillCreatesOneOccurrence()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        var oldClaim = Task.Run(() => f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(1), Fingerprint));
        var newClaim = Task.Run(() =>
        {
            f.Store.UpdateSchedule(Definition() with { Trigger = new IntervalTrigger(7200, Anchor) }, ChangedFingerprint);
            return f.Store.ClaimOccurrence("owner", "series-hourly", 2, Anchor.AddHours(1), ChangedFingerprint);
        });
        var results = await Task.WhenAll(oldClaim, newClaim);
        Assert.Single(results, r => r.Status == ScheduleClaimStatus.Claimed);
        Assert.All(results, r => Assert.Contains(r.Status, new[] { ScheduleClaimStatus.Claimed, ScheduleClaimStatus.Existing, ScheduleClaimStatus.RevisionConflict }));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        var occurrence = Assert.Single(f.Store.InspectScheduleRecovery("owner"));
        Assert.Equal(occurrence.Revision == 1 ? Fingerprint : ChangedFingerprint, occurrence.ConfigurationFingerprint);
        Assert.All(results.Where(r => r.Occurrence is not null), r => Assert.Equal(occurrence, r.Occurrence));
    }

    [Fact]
    public void VersionOneUpgradePreservesHistoricalIdsRevisionsAndAudit()
    {
        using var f = new Ledger(); var first = f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        string legacyId = $"occ-series-hourly:1:{claim.ScheduledAt.UtcTicks}";
        f.Sql($"""
            BEGIN;
            PRAGMA defer_foreign_keys=ON;
            DROP INDEX schedule_occurrence_instant;
            CREATE UNIQUE INDEX old_revision_key ON schedule_occurrences(schedule_id,revision,scheduled_ticks);
            UPDATE schedule_transitions SET occurrence_id='{legacyId}' WHERE occurrence_id='{claim.Id}';
            UPDATE schedule_occurrences SET id='{legacyId}' WHERE id='{claim.Id}';
            UPDATE schedule_schema SET version=1;
            COMMIT;
            """);
        f.Restart();
        Assert.Equal(4, f.Scalar("SELECT version FROM schedule_schema"));
        Assert.Equal(first, f.Store.GetScheduleRevision("owner", "series-hourly", 1));
        var existing = f.Store.ClaimOccurrence("owner", "series-hourly", 1, claim.ScheduledAt, Fingerprint);
        Assert.Equal(ScheduleClaimStatus.Existing, existing.Status); Assert.Equal(claim with { Id = legacyId }, existing.Occurrence);
        Assert.Single(f.Store.GetOccurrenceTransitions("owner", legacyId));
        // A new schedule ID containing ':1' must not collide with the old revision-bearing ID.
        f.Store.CreateSchedule(Definition("series-hourly:1", task: "other-task"), Fingerprint);
        var fresh = f.Store.ClaimOccurrence("owner", "series-hourly:1", 1, claim.ScheduledAt, Fingerprint);
        Assert.Equal(ScheduleClaimStatus.Claimed, fresh.Status); Assert.NotEqual(legacyId, fresh.Occurrence!.Id);
        f.Restart(); Assert.Equal(2, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
    }

    [Fact]
    public void ConflictingVersionOneHistoryFailsUpgradeWithoutDeletingAnyEvidence()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        f.Store.UpdateSchedule(Definition() with { Trigger = new IntervalTrigger(7200, Anchor) }, ChangedFingerprint);
        f.Sql("""
            DROP INDEX schedule_occurrence_instant;
            UPDATE schedule_schema SET version=1;
            INSERT INTO schedule_occurrences SELECT 'legacy-duplicate',schedule_id,2,scheduled_ticks,
                owner,task,fingerprint,state,claimed_ticks,updated_ticks,NULL,reason FROM schedule_occurrences;
            INSERT INTO schedule_transitions VALUES('legacy-duplicate',1,NULL,'Claimed',0,NULL,NULL);
            """);
        f.Store.Dispose();
        Error("occurrence-identity-conflict", () => new ExecutionHistoryStore(Config(f.Path)));
        Assert.Equal(1, f.Scalar("SELECT version FROM schedule_schema"));
        Assert.Equal(2, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(2, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        Assert.Equal(2, f.Scalar("SELECT count(*) FROM schedule_revisions"));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM sqlite_master WHERE name='schedule_occurrence_instant'"));
    }

    [Fact]
    public void BaseLedgerConnectionsEnforceReceiptForeignKeys()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        using var db = BaseConnection(f.Store);
        using var check = db.CreateCommand(); check.CommandText = "PRAGMA foreign_keys"; Assert.Equal(1L, check.ExecuteScalar());
        check.CommandText = "UPDATE schedule_occurrences SET state='Running',execution_id='exec-missing'";
        var error = Assert.Throws<SqliteException>(() => check.ExecuteNonQuery());
        Assert.Equal(787, error.SqliteExtendedErrorCode);
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
    }

    [Fact]
    public void TransitionPersistenceCanCorrelateExistingReceiptsWithoutEnablingExecution()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        f.Store.Save("owner", new("exec-correlated", "series", "fixture", "execute", "completed", Anchor, Anchor, []));
        using (var db = BaseConnection(f.Store))
        using (var tx = db.BeginTransaction())
        {
            ExecutionHistoryStore.InsertScheduleTransition(db, tx, claim.Id, claim.State, ScheduleOccurrenceState.Blocked,
                Anchor.UtcTicks, ScheduleOccurrenceReason.Busy, "exec-correlated");
            using var read = db.CreateCommand(); read.Transaction = tx;
            read.CommandText = "SELECT execution_id FROM schedule_transitions WHERE sequence=2";
            Assert.Equal("exec-correlated", read.ExecuteScalar());
            tx.Rollback(); // Contract preparation only: no public execution-dependent transition is introduced.
        }
        Error("transition-not-allowed", () => f.Store.TransitionOccurrence("owner", claim.Id, claim.State,
            ScheduleOccurrenceState.Running, ScheduleOccurrenceReason.OperatorResolved));
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
        Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransitionCorrelationRejectsMissingOrOtherOwnersReceipts(bool otherOwner)
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        if (otherOwner) f.Store.Save("other", new("exec-wrong", "series", "fixture", "execute", "completed", Anchor, Anchor, []));
        using var db = BaseConnection(f.Store); using var tx = db.BeginTransaction();
        Error("execution-receipt-not-found", () => ExecutionHistoryStore.InsertScheduleTransition(db, tx, claim.Id,
            claim.State, ScheduleOccurrenceState.Blocked, Anchor.UtcTicks, ScheduleOccurrenceReason.Busy, "exec-wrong"));
        tx.Rollback(); Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Id));
    }

    [Fact]
    public void ReadOnlyPreStageTwoLedgersKeepReceiptAccessButSchedulingRequiresAnUpgrade()
    {
        using var f = new Ledger();
        f.Store.Save("owner", new("exec-before-schedules", "series", "fixture", "execute", "completed", Anchor, Anchor, []));
        f.Sql("DROP TABLE schedule_transitions; DROP TABLE schedule_occurrences; DROP TABLE schedule_revisions; DROP TABLE schedule_definitions; DROP TABLE schedule_schema;");
        f.Store.Dispose();
        using (var reader = new ExecutionHistoryStore(Config(f.Path), readOnly: true))
        {
            Assert.NotNull(reader.Get("owner", "exec-before-schedules"));
            Error("schema-upgrade-required", () => reader.ListSchedules("owner"));
            Error("schema-upgrade-required", () => reader.InspectScheduleRecovery("owner"));
            Assert.Equal(0, f.Scalar("SELECT count(*) FROM sqlite_master WHERE name='schedule_schema'"));
        }
        f.Restart(); Assert.Empty(f.Store.ListSchedules("owner"));
    }

    [Fact]
    public void ReadOnlyVersionOneSchedulesRequireWriterUpgradeWithoutChangingRows()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); f.Claim();
        f.Sql("UPDATE schedule_schema SET version=1");
        using var reader = new ExecutionHistoryStore(Config(f.Path), readOnly: true);
        Error("schema-upgrade-required", () => reader.GetSchedule("owner", "series-hourly"));
        Assert.Equal(1, f.Scalar("SELECT version FROM schedule_schema")); Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
    }

    [Fact]
    public void ActiveOwnerTaskUniquenessIsEnforcedDirectlyBySqlite()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        Assert.Throws<SqliteException>(() => f.Sql("""
            INSERT INTO schedule_definitions SELECT 'second-id',owner,task,revision,created_ticks,modified_ticks,NULL FROM schedule_definitions;
            """));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_definitions"));
    }

    [Fact]
    public void SchedulePaginationIsOwnerScopedAndExcludesTombstones()
    {
        using var f = new Ledger();
        for (int i = 0; i < 5; i++) f.Store.CreateSchedule(Definition("page-" + i, task: "task-" + i), Fingerprint);
        f.Store.CreateSchedule(Definition("other-page", "other"), Fingerprint);
        f.Store.DeleteSchedule("owner", "page-2", 1);
        var first = f.Store.ListSchedules("owner", limit: 2);
        var second = f.Store.ListSchedules("owner", first[^1].Definition.Id, 2);
        Assert.Equal(new[] { "page-0", "page-1", "page-3", "page-4" }, first.Concat(second).Select(x => x.Definition.Id));
        Assert.Empty(f.Store.ListSchedules("owner", second[^1].Definition.Id, 2));
    }

    [Fact]
    public void InterruptedIsUnresolvedAndRequiresAnExplicitFutureAcknowledgement()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        var interrupted = f.Store.TransitionOccurrence("owner", claim.Id, claim.State, ScheduleOccurrenceState.Interrupted, ScheduleOccurrenceReason.ProcessInterrupted);
        f.Restart(); Assert.Equal(interrupted, Assert.Single(f.Store.InspectScheduleRecovery("owner")));
        Error("transition-not-allowed", () => f.Store.TransitionOccurrence("owner", claim.Id, interrupted.State,
            ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.OperatorResolved));
        Assert.Equal(2, f.Store.GetOccurrenceTransitions("owner", claim.Id).Count);
    }

    [Fact]
    public void ExplicitClaimsMayPredateCreationButDoNotCreateBacklogOrExecution()
    {
        using var f = new Ledger(); f.Clock.Now = Anchor.AddDays(2);
        var schedule = f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        Assert.True(claim.ScheduledAt < schedule.CreatedAt); Assert.Equal(ScheduleOccurrenceState.Claimed, claim.State);
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences")); Assert.Equal(0, f.Scalar("SELECT count(*) FROM executions"));
    }

    [Fact]
    public void DeferredForeignKeyCommitFailureRollsBackClaimAndAudit()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        f.Sql("""
            CREATE TABLE commit_guard(id TEXT PRIMARY KEY, receipt TEXT REFERENCES executions(id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TRIGGER reject_claim_commit AFTER INSERT ON schedule_occurrences BEGIN
                INSERT INTO commit_guard VALUES(NEW.id,'exec-nonexistent');
            END;
            """);
        var error = Assert.Throws<SqliteException>(() => f.Claim());
        Assert.Equal(787, error.SqliteExtendedErrorCode);
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM commit_guard"));
        f.Sql("DROP TRIGGER reject_claim_commit"); Assert.NotNull(f.Claim());
    }

    [Fact]
    public async Task AnotherProcessCannotOwnTheScheduleLedgerButCanReadIt()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location); start.ArgumentList.Add("--ledger-process"); start.ArgumentList.Add(f.Path);
        using var child = Process.Start(start)!;
        async Task<string> ReadStatus()
        {
            var line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            using var json = JsonDocument.Parse(Assert.IsType<string>(line)); return json.RootElement.GetProperty("status").GetString()!;
        }
        try
        {
            Assert.Equal("ready", await ReadStatus());
            await child.StandardInput.WriteLineAsync("open"); await child.StandardInput.FlushAsync();
            Assert.Equal("execution-ledger-ownership-unavailable", await ReadStatus());
            await child.StandardInput.WriteLineAsync("open-readonly"); await child.StandardInput.FlushAsync(); Assert.Equal("reader", await ReadStatus());
            await child.StandardInput.WriteLineAsync("exit"); await child.StandardInput.FlushAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); Assert.Equal(0, child.ExitCode);
            Assert.Single(f.Store.ListSchedules("owner"));
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
    }
}
