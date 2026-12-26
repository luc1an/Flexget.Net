using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Notifications;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    internal const string Fingerprint = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ChangedFingerprint = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    internal static DateTimeOffset Anchor => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    internal static ScheduleDefinition Definition(string id = "series-hourly", string owner = "owner", string task = "series") =>
        new(id, task, owner, true, 1, new IntervalTrigger(3600, Anchor));
    internal static IConfiguration Config(string path) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["FLEXGET_EXECUTION_DB"] = path }).Build();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Anchor;
        public Action? OnRead;
        public override DateTimeOffset GetUtcNow() { OnRead?.Invoke(); return Now; }
    }
    private sealed class Ledger : IDisposable
    {
        private readonly ApiFixture fixture = new();
        public string Path => System.IO.Path.Combine(fixture.DirectoryPath, "schedules.sqlite");
        public Clock Clock { get; } = new();
        public ExecutionHistoryStore Store;
        public Ledger() => Store = new(Config(Path), timeProvider: Clock);
        public void Restart() { Store.Dispose(); Store = new(Config(Path), timeProvider: Clock); }
        public void Sql(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA foreign_keys=ON; " + sql; cmd.ExecuteNonQuery();
        }
        public long Scalar(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!;
        }
        public ScheduleOccurrence Claim(int hour = 1) => Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(hour), Fingerprint).Occurrence!;
        public void Dispose() { Store.Dispose(); fixture.Dispose(); }
    }
    private static void Error(string code, Action action) => Assert.Equal("schedule-" + code, Assert.Throws<ScheduleLedgerException>(action).Code);

    [Fact]
    public void ApplicationResolvesOneSharedLedgerForExecutionAndSchedules()
    {
        using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory();
        Assert.Same(factory.Services.GetRequiredService<IExecutionHistoryStore>(), factory.Services.GetRequiredService<IScheduleRepository>());
    }

    [Fact]
    public void EmptyLedgerCreatesOnlyNativeScheduleTablesAndIsIdempotent()
    {
        using var f = new Ledger();
        Assert.Empty(f.Store.ListSchedules("owner"));
        Assert.Equal(4, f.Scalar("SELECT version FROM schedule_schema"));
        f.Restart(); f.Restart();
        Assert.Equal(5, f.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('schedule_schema','schedule_definitions','schedule_revisions','schedule_occurrences','schedule_transitions')"));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM sqlite_master WHERE name='apscheduler_jobs'"));
    }

    [Fact]
    public void IntervalDefinitionsRoundTripAllFieldsAcrossRestart()
    {
        using var f = new Ledger();
        var created = f.Store.CreateSchedule(Definition(), Fingerprint);
        Assert.Equal(Definition(), created.Definition);
        Assert.Equal(Anchor, created.CreatedAt); Assert.Equal(Anchor, created.ModifiedAt); Assert.Null(created.DeletedAt);
        f.Restart();
        Assert.Equal(created, f.Store.GetSchedule("owner", created.Definition.Id));
        Assert.Equal(Fingerprint, Assert.Single(f.Store.ListSchedules("owner")).ConfigurationFingerprint);
        Assert.Null(f.Store.GetSchedule("other", created.Definition.Id));
    }

    [Fact]
    public void CronTimezonesAndExpressionsRemainExact()
    {
        using var f = new Ledger();
        var definition = Definition() with { Trigger = new CronTrigger("15 9-17/4 * * *", "Europe/Bucharest") };
        f.Store.CreateSchedule(definition, Fingerprint); f.Restart();
        Assert.Equal(definition, f.Store.GetSchedule("owner", definition.Id)!.Definition);
    }

    [Fact]
    public void UpdatesAdvanceRevisionAtomicallyAndKeepHistoricalSnapshots()
    {
        using var f = new Ledger(); var first = f.Store.CreateSchedule(Definition(), Fingerprint); var occurrence = f.Claim();
        f.Clock.Now = Anchor.AddDays(1);
        var next = f.Store.UpdateSchedule(first.Definition with { Trigger = new IntervalTrigger(7200, Anchor) }, ChangedFingerprint);
        Assert.Equal(2, next.Definition.Revision); Assert.Equal(first.CreatedAt, next.CreatedAt); Assert.Equal(f.Clock.Now, next.ModifiedAt);
        Assert.Equal(first, f.Store.GetScheduleRevision("owner", first.Definition.Id, 1));
        Assert.Equal(occurrence, f.Store.GetOccurrence("owner", occurrence.Id));
        Error("revision-conflict", () => f.Store.UpdateSchedule(first.Definition, Fingerprint));
        Assert.Equal(next, f.Store.GetSchedule("owner", first.Definition.Id));
    }

    [Fact]
    public void UnchangedUpdatesPreserveRevisionAndIntervalPhaseLikePython()
    {
        using var f = new Ledger(); var first = f.Store.CreateSchedule(Definition(), Fingerprint);
        f.Clock.Now = Anchor.AddDays(7);
        Assert.Equal(first, f.Store.UpdateSchedule(first.Definition, Fingerprint));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_revisions"));
        var expected = Anchor.AddDays(7).AddHours(1);
        Assert.Equal(expected, Assert.Single(new ScheduleEvaluator().GetNextOccurrence(f.Store.GetSchedule("owner", first.Definition.Id)!.Definition, f.Clock.Now).Occurrences));
    }

    [Fact]
    public void OneLiveDefinitionPerOwnerAndTaskButOwnerPartitionsRemainIndependent()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        Error("already-exists", () => f.Store.CreateSchedule(Definition("other-id"), Fingerprint));
        Error("already-exists", () => f.Store.CreateSchedule(Definition(task: "other-task"), Fingerprint));
        f.Store.CreateSchedule(Definition("other-owner", "other"), Fingerprint);
        f.Store.CreateSchedule(Definition("other-task", task: "other-task"), Fingerprint);
        Assert.Equal(2, f.Store.ListSchedules("owner").Count); Assert.Single(f.Store.ListSchedules("other"));
    }

    [Fact]
    public void IdentityCannotBeRenamedThroughAnUpdate()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        Error("identity-immutable", () => f.Store.UpdateSchedule(Definition(task: "renamed"), Fingerprint));
        Error("not-found", () => f.Store.UpdateSchedule(Definition(owner: "other"), Fingerprint));
        Assert.Equal(Definition(), f.Store.GetSchedule("owner", "series-hourly")!.Definition);
    }

    [Fact]
    public void DisableAndReenableUseFreshRevisionsWithoutRewritingClaims()
    {
        using var f = new Ledger(); var first = f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        var disabled = f.Store.UpdateSchedule(first.Definition with { Enabled = false }, Fingerprint);
        Assert.Equal(ScheduleClaimStatus.Disabled, f.Store.ClaimOccurrence("owner", "series-hourly", 2, Anchor.AddHours(2), Fingerprint).Status);
        Assert.Equal(ScheduleClaimStatus.RevisionConflict, f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(2), Fingerprint).Status);
        Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", "series-hourly", 1, claim.ScheduledAt, Fingerprint).Status);
        var enabled = f.Store.UpdateSchedule(disabled.Definition with { Enabled = true }, Fingerprint);
        Assert.Equal(3, enabled.Definition.Revision);
        var fresh = f.Store.ClaimOccurrence("owner", "series-hourly", 3, claim.ScheduledAt, Fingerprint);
        Assert.Equal(ScheduleClaimStatus.Existing, fresh.Status); Assert.Equal(claim, fresh.Occurrence);
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
    }

    [Fact]
    public void DeleteIsATombstoneAndNewIdentityCanReplaceTheLiveTaskBinding()
    {
        using var f = new Ledger(); var first = f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        var deleted = f.Store.DeleteSchedule("owner", "series-hourly", 1);
        Assert.Equal(2, deleted.Definition.Revision); Assert.False(deleted.Definition.Enabled); Assert.NotNull(deleted.DeletedAt);
        Assert.Null(f.Store.GetSchedule("owner", "series-hourly")); Assert.Empty(f.Store.ListSchedules("owner"));
        Assert.Equal(deleted, f.Store.GetSchedule("owner", "series-hourly", true));
        Assert.Equal(first, f.Store.GetScheduleRevision("owner", "series-hourly", 1));
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
        Assert.Equal(ScheduleClaimStatus.Deleted, f.Store.ClaimOccurrence("owner", "series-hourly", 2, Anchor.AddHours(2), Fingerprint).Status);
        Error("deleted", () => f.Store.UpdateSchedule(deleted.Definition with { Enabled = true }, Fingerprint));
        Error("already-exists", () => f.Store.CreateSchedule(Definition(), Fingerprint));
        f.Store.CreateSchedule(Definition("replacement"), Fingerprint);
        Assert.Equal("replacement", Assert.Single(f.Store.ListSchedules("owner")).Definition.Id);
    }

    [Fact]
    public void ClaimsHaveDeterministicScheduleAndTickIdentityAndNoExecutionReceipt()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        Assert.Equal($"occ2-series-hourly:{Anchor.AddHours(1).UtcTicks.ToString(CultureInfo.InvariantCulture)}", claim.Id);
        Assert.Equal(ScheduleOccurrenceState.Claimed, claim.State); Assert.Null(claim.ExecutionId);
        Assert.Equal("owner", claim.Owner); Assert.Equal("series", claim.Task); Assert.Equal(Fingerprint, claim.ConfigurationFingerprint);
        Assert.Equal(Anchor, claim.ClaimedAt); Assert.Equal(claim.ClaimedAt, claim.UpdatedAt);
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM executions"));
        var audit = Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Id));
        Assert.Null(audit.From); Assert.Equal(ScheduleOccurrenceState.Claimed, audit.To); Assert.Equal(1, audit.Sequence);
        f.Restart();
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
        Assert.Equal(claim, f.Store.ClaimOccurrence("owner", "series-hourly", 1, claim.ScheduledAt, Fingerprint).Occurrence);
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_transitions"));
    }

    [Fact]
    public async Task ConcurrentDuplicateClaimsCreateOneOccurrenceAndOneAudit()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(1), Fingerprint))));
        Assert.Single(results, x => x.Status == ScheduleClaimStatus.Claimed);
        Assert.Equal(11, results.Count(x => x.Status == ScheduleClaimStatus.Existing));
        Assert.Single(results.Select(x => x.Occurrence!.Id).Distinct());
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_transitions"));
    }

    [Fact]
    public async Task DistinctOccurrencesCanBeReservedWithoutAuthorizingExecution()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(hour => Task.Run(() => f.Claim(hour))));
        Assert.Equal(8, results.Select(r => r.Id).Distinct().Count());
        Assert.All(results, r => { Assert.Equal(ScheduleOccurrenceState.Claimed, r.State); Assert.Null(r.ExecutionId); });
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM executions"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimRacingWithUpdateOrDeleteHasOneSerializableOutcome(bool delete)
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        var claim = Task.Run(() => f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(1), Fingerprint));
        var update = Task.Run(() => delete ? f.Store.DeleteSchedule("owner", "series-hourly", 1)
            : f.Store.UpdateSchedule(Definition() with { Enabled = false }, Fingerprint));
        await Task.WhenAll(claim, update);
        var claimed = await claim;
        Assert.Equal(2, (await update).Definition.Revision);
        Assert.Contains(claimed.Status, new[] { ScheduleClaimStatus.Claimed, delete ? ScheduleClaimStatus.Deleted : ScheduleClaimStatus.RevisionConflict });
        Assert.Equal(claimed.Status == ScheduleClaimStatus.Claimed ? 1 : 0, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        if (claimed.Occurrence is { } occurrence) Assert.Equal(1, occurrence.Revision);
    }

    [Fact]
    public async Task ConcurrentUpdatesRejectOneStaleRevision()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        async Task<string> Update() => await Task.Run(() =>
        {
            try { f.Store.UpdateSchedule(Definition() with { Enabled = false }, Fingerprint); return "updated"; }
            catch (ScheduleLedgerException e) { return e.Code; }
        });
        var results = await Task.WhenAll(Update(), Update());
        Assert.Contains("updated", results); Assert.Contains("schedule-revision-conflict", results);
        Assert.Equal(2, f.Scalar("SELECT count(*) FROM schedule_revisions"));
    }

    [Theory]
    [InlineData(ScheduleOccurrenceState.Skipped)]
    [InlineData(ScheduleOccurrenceState.Blocked)]
    [InlineData(ScheduleOccurrenceState.Interrupted)]
    public void PreExecutionTransitionsAreAuditedAndNeverReclaimed(ScheduleOccurrenceState target)
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        var changed = f.Store.TransitionOccurrence("owner", claim.Id, ScheduleOccurrenceState.Claimed, target, ScheduleOccurrenceReason.Cancelled);
        Assert.Equal(target, changed.State); Assert.Equal(ScheduleOccurrenceReason.Cancelled, changed.Reason);
        Assert.Equal(2, f.Store.GetOccurrenceTransitions("owner", claim.Id).Count);
        f.Restart();
        Assert.Equal(changed, f.Store.ClaimOccurrence("owner", "series-hourly", 1, claim.ScheduledAt, Fingerprint).Occurrence);
        Error("transition-not-allowed", () => f.Store.TransitionOccurrence("owner", claim.Id, target, ScheduleOccurrenceState.Claimed, ScheduleOccurrenceReason.OperatorResolved));
    }

    [Theory]
    [InlineData(ScheduleOccurrenceState.Running)]
    [InlineData(ScheduleOccurrenceState.Finished)]
    [InlineData(ScheduleOccurrenceState.ReconciliationRequired)]
    [InlineData(ScheduleOccurrenceState.Claimed)]
    public void StageTwoCannotCrossTheExecutionBoundary(ScheduleOccurrenceState target)
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        Error("transition-not-allowed", () => f.Store.TransitionOccurrence("owner", claim.Id, claim.State, target, ScheduleOccurrenceReason.OperatorResolved));
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
        Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Id));
    }

    [Fact]
    public void OwnerIsolationAppliesToClaimsAuditAndRecovery()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        Assert.Null(f.Store.GetOccurrence("other", claim.Id)); Assert.Empty(f.Store.GetOccurrenceTransitions("other", claim.Id));
        Assert.Empty(f.Store.InspectScheduleRecovery("other"));
        Assert.Equal(ScheduleClaimStatus.NotFound, f.Store.ClaimOccurrence("other", "series-hourly", 1, claim.ScheduledAt, Fingerprint).Status);
        Error("occurrence-not-found", () => f.Store.TransitionOccurrence("other", claim.Id, claim.State, ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Cancelled));
    }

    [Fact]
    public void ClaimRejectsUnknownDisabledStaleAndChangedFingerprintInputs()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        Assert.Equal(ScheduleClaimStatus.NotFound, f.Store.ClaimOccurrence("owner", "missing", 1, Anchor, Fingerprint).Status);
        Assert.Equal(ScheduleClaimStatus.RevisionConflict, f.Store.ClaimOccurrence("owner", "series-hourly", 2, Anchor, Fingerprint).Status);
        Assert.Equal(ScheduleClaimStatus.FingerprintConflict, f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor, ChangedFingerprint).Status);
        var claim = f.Claim();
        Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", "series-hourly", 1, claim.ScheduledAt, ChangedFingerprint).Status);
        Error("claim-invalid", () => f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.ToOffset(TimeSpan.FromHours(2)), Fingerprint));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
    }

    [Fact]
    public void RecoveryInspectionIsReadOnlyStableAndDistinguishesStates()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        var claims = Enumerable.Range(1, 7).Select(f.Claim).ToArray();
        // Seed every state to exercise inspection and Stage 3 restart recovery.
        var states = Enum.GetValues<ScheduleOccurrenceState>();
        for (int i = 0; i < states.Length; i++)
        {
            if (states[i] == ScheduleOccurrenceState.Claimed) continue;
            string? execution = states[i] is ScheduleOccurrenceState.Running or ScheduleOccurrenceState.Finished or ScheduleOccurrenceState.ReconciliationRequired ? "exec-recovery-" + i : null;
            if (execution is not null) f.Store.Save("owner", new(execution, "series", "fixture", "execute", "completed", Anchor, Anchor, []));
            f.Sql($"UPDATE schedule_occurrences SET state='{states[i]}',execution_id={(execution is null ? "NULL" : "'" + execution + "'")} WHERE id='{claims[i].Id}';" +
                $"INSERT INTO schedule_transitions VALUES('{claims[i].Id}',2,'Claimed','{states[i]}',{Anchor.UtcTicks},NULL,{(execution is null ? "NULL" : "'" + execution + "'")});");
        }
        f.Restart();
        var expected = new[] { ScheduleOccurrenceState.Claimed, ScheduleOccurrenceState.ReconciliationRequired, ScheduleOccurrenceState.Interrupted, ScheduleOccurrenceState.ReconciliationRequired };
        var first = f.Store.InspectScheduleRecovery("owner");
        Assert.Equal(expected.Order(), first.Select(o => o.State).Order());
        Assert.Contains(first, o => o.State == ScheduleOccurrenceState.Claimed && o.ExecutionId is null);
        f.Restart(); Assert.Equal(first, f.Store.InspectScheduleRecovery("owner"));
        Assert.Equal(7, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(14, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        Assert.All(claims, c => Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", "series-hourly", 1, c.ScheduledAt, Fingerprint).Status));
    }

    [Fact]
    public void ClaimAndAuditRollbackTogetherOnInsertFailure()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        f.Sql("CREATE TRIGGER reject_audit BEFORE INSERT ON schedule_transitions BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(() => f.Claim());
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        f.Sql("DROP TRIGGER reject_audit"); Assert.NotNull(f.Claim());
    }

    [Fact]
    public void DefinitionRevisionAndHeadRollbackTogether()
    {
        using var f = new Ledger(); var first = f.Store.CreateSchedule(Definition(), Fingerprint);
        f.Sql("CREATE TRIGGER reject_head BEFORE UPDATE ON schedule_definitions BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(() => f.Store.UpdateSchedule(first.Definition with { Enabled = false }, ChangedFingerprint));
        Assert.Equal(first, f.Store.GetSchedule("owner", first.Definition.Id));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_revisions"));
    }

    [Fact]
    public void StateAndAuditRollbackTogetherOnAuditFailure()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        f.Sql("CREATE TRIGGER reject_audit BEFORE INSERT ON schedule_transitions BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(() => f.Store.TransitionOccurrence("owner", claim.Id, claim.State, ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskMissing));
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
        Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Id));
    }

    [Fact]
    public void CancellationBeforeCommitRollsBackTheClaimAndItsAudit()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        using var cancellation = new CancellationTokenSource(); f.Clock.OnRead = cancellation.Cancel;
        Assert.Throws<OperationCanceledException>(() => f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor, Fingerprint, cancellation.Token));
        f.Clock.OnRead = null;
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM schedule_occurrences")); Assert.Empty(f.Store.InspectScheduleRecovery("owner"));
        Assert.NotNull(f.Claim());
    }

    [Fact]
    public void PreCancelledOperationsDoNotMutateStorage()
    {
        using var f = new Ledger(); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => f.Store.CreateSchedule(Definition(), Fingerprint, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => f.Store.GetSchedule("owner", "id", cancellation: cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => f.Store.InspectScheduleRecovery("owner", cancellation: cancellation.Token));
        Assert.Empty(f.Store.ListSchedules("owner"));
    }

    [Fact]
    public void SchemaUpgradePreservesExecutionReservationsAndNotificationAttempts()
    {
        using var f = new Ledger();
        var record = new ExecutionRecord("exec-existing", "series", "fixture", "execute", "completed", Anchor, Anchor, []);
        f.Store.Save("owner", record); Assert.True(f.Store.Reserve(["identity"], record.Id, "E1", "hash", "endpoint"));
        f.Store.SaveIntent("owner", new(record.Id, "task-1", "email", null, Anchor));
        f.Store.SaveAttempt("owner", new(record.Id, "task-1", "email", null, "delivered", StartedAt: Anchor, FinishedAt: Anchor));
        // This is an actual pre-Stage-2 database: remove the new empty tables, retain M4/M6 data.
        f.Sql("DROP TABLE schedule_transitions; DROP TABLE schedule_occurrences; DROP TABLE schedule_revisions; DROP TABLE schedule_definitions; DROP TABLE schedule_schema;");
        f.Restart();
        Assert.Equal(record.Id, f.Store.Get("owner", record.Id)!.Id); Assert.True(f.Store.HasIdentity("identity"));
        Assert.Equal("delivered", Assert.Single(f.Store.Attempts("owner", record.Id)).Status);
        f.Store.CreateSchedule(Definition(), Fingerprint); f.Restart();
        Assert.Equal("delivered", Assert.Single(f.Store.Attempts("owner", record.Id)).Status);
        Assert.Single(f.Store.ListSchedules("owner"));
    }

    [Fact]
    public void UnsupportedSchemaVersionsFailClosedWithoutChangingExecutionData()
    {
        using var f = new Ledger(); f.Sql("UPDATE schedule_schema SET version=99"); f.Store.Dispose();
        Assert.Throws<InvalidDataException>(() => new ExecutionHistoryStore(Config(f.Path)));
        Assert.Equal(99, f.Scalar("SELECT version FROM schedule_schema"));
        f.Sql("UPDATE schedule_schema SET version=1"); f.Restart(); Assert.Empty(f.Store.ListSchedules("owner"));
    }

    [Fact]
    public void ReadsAndMutationsRespectExistingOwnershipAndDisposal()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        using var read = new ExecutionHistoryStore(Config(f.Path), readOnly: true);
        Assert.Single(read.ListSchedules("owner"));
        Assert.Equal("execution-ledger-read-only", Assert.Throws<ExecutionProblem>(() => read.ClaimOccurrence("owner", "series-hourly", 1, Anchor, Fingerprint)).Message);
        Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(Config(f.Path)));
        f.Store.Dispose(); Assert.Throws<ObjectDisposedException>(() => f.Store.GetSchedule("owner", "series-hourly"));
        Assert.Throws<ExecutionProblem>(() => f.Store.CreateSchedule(Definition("new"), Fingerprint));
    }

    [Fact]
    public void RecoveryPaginationDoesNotLoseOrRepeatUnresolvedClaims()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        for (int i = 1; i <= 5; i++) f.Claim(i);
        var first = f.Store.InspectScheduleRecovery("owner", limit: 2);
        var second = f.Store.InspectScheduleRecovery("owner", first[^1].Id, 2);
        var third = f.Store.InspectScheduleRecovery("owner", second[^1].Id, 2);
        Assert.Equal(5, first.Concat(second).Concat(third).Select(x => x.Id).Distinct().Count());
        Error("page-limit-invalid", () => f.Store.InspectScheduleRecovery("owner", limit: 101));
        Error("page-limit-invalid", () => f.Store.ListSchedules("owner", limit: 0));
    }

    [Theory]
    [InlineData("secret-token")]
    [InlineData("")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void FingerprintsMustBeCanonicalHashesRatherThanConfigurationOrSecrets(string fingerprint)
    {
        using var f = new Ledger(); Error("fingerprint-invalid", () => f.Store.CreateSchedule(Definition(), fingerprint));
        Assert.Empty(f.Store.ListSchedules("owner"));
    }

    [Fact]
    public void PythonReferenceVectorsSurviveNativePersistenceWithoutPythonTables()
    {
        using var f = new Ledger();
        using var json = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "scheduling-reference.json")));
        var root = json.RootElement;
        Assert.Equal("3.22.6", root.GetProperty("flexget").GetString()); Assert.Equal("3.11.3", root.GetProperty("apscheduler").GetString());
        Assert.True(root.GetProperty("unchangedJobPreserved").GetBoolean()); Assert.True(root.GetProperty("changedJobReplaced").GetBoolean());
        Assert.True(root.GetProperty("disabledStopsScheduler").GetBoolean());
        var evaluator = new ScheduleEvaluator(); int index = 0;
        foreach (var vector in root.GetProperty("vectors").EnumerateArray())
        {
            DateTimeOffset Parse(string key) => DateTimeOffset.Parse(vector.GetProperty(key).GetString()!, CultureInfo.InvariantCulture);
            ScheduleTrigger trigger = vector.GetProperty("kind").GetString() == "interval"
                ? new IntervalTrigger(vector.GetProperty("seconds").GetInt64(), Parse("anchor"))
                : new CronTrigger(vector.GetProperty("expression").GetString()!, vector.GetProperty("timezone").GetString()!);
            var id = "python-" + index++; f.Store.CreateSchedule(Definition(id, task: id) with { Trigger = trigger }, Fingerprint);
            f.Restart(); var stored = f.Store.GetSchedule("owner", id)!;
            var result = evaluator.GetUpcomingOccurrences(stored.Definition, Parse("reference"), 3);
            Assert.True(result.IsSuccess);
            Assert.Equal(vector.GetProperty("expected").EnumerateArray().Select(x => DateTimeOffset.Parse(x.GetString()!, CultureInfo.InvariantCulture)), result.Occurrences);
        }
        Assert.Equal(6, index);
    }

    [Fact]
    public async Task AbruptProcessTerminationPreservesAnUnexecutedClaimWithoutRecoveryReplay()
    {
        using var f = new Ledger(); f.Store.Dispose();
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
        start.ArgumentList.Add("--schedule-claim-crash"); start.ArgumentList.Add(f.Path);
        using var process = Process.Start(start)!;
        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var committed = JsonSerializer.Deserialize<ScheduleClaimResult>(Assert.IsType<string>(line))!;
            Assert.Equal(ScheduleClaimStatus.Claimed, committed.Status);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var timer = Stopwatch.StartNew();
            while (true)
            {
                try { f.Restart(); break; }
                catch (ExecutionProblem error) when (error.Message == "execution-ledger-ownership-unavailable" && timer.Elapsed < TimeSpan.FromSeconds(10))
                { await Task.Delay(20); }
            }
            var recovered = Assert.Single(f.Store.InspectScheduleRecovery("owner"));
            Assert.Equal(committed.Occurrence, recovered); Assert.Equal(ScheduleOccurrenceState.Claimed, recovered.State);
            Assert.Null(recovered.ExecutionId); Assert.Equal(0, f.Scalar("SELECT count(*) FROM executions"));
            f.Restart();
            Assert.Equal(recovered, Assert.Single(f.Store.InspectScheduleRecovery("owner")));
            Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", "series-hourly", 1, recovered.ScheduledAt, Fingerprint).Status);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }

    [Fact]
    public void DatabaseConstraintsRejectDuplicateOccurrenceKeysEvenWhenThePublicIdDiffers()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); f.Claim();
        Assert.Throws<SqliteException>(() => f.Sql("""
            INSERT INTO schedule_occurrences SELECT 'different-id',schedule_id,revision,scheduled_ticks,owner,task,fingerprint,
                state,claimed_ticks,updated_ticks,execution_id,reason FROM schedule_occurrences;
            """));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
    }

    [Fact]
    public void DatabaseStateConstraintsRequireAReceiptReferenceForExecutionDependentStates()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); f.Claim();
        Assert.Throws<SqliteException>(() => f.Sql("UPDATE schedule_occurrences SET state='Running'"));
        Assert.Equal(ScheduleOccurrenceState.Claimed, Assert.Single(f.Store.InspectScheduleRecovery("owner")).State);
    }

    [Fact]
    public void SchemaDdlRollsBackIfInitializationFailsPartWayThrough()
    {
        using var f = new Ledger();
        f.Sql("DROP TABLE schedule_transitions; DROP TABLE schedule_occurrences; DROP TABLE schedule_revisions; DROP TABLE schedule_definitions; DROP TABLE schedule_schema; CREATE TABLE schedule_occurrences(wrong_column TEXT);");
        f.Store.Dispose();
        Assert.Throws<SqliteException>(() => new ExecutionHistoryStore(Config(f.Path)));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM sqlite_master WHERE name IN ('schedule_schema','schedule_definitions','schedule_revisions')"));
        f.Sql("DROP TABLE schedule_occurrences"); f.Restart();
        Assert.Equal(4, f.Scalar("SELECT version FROM schedule_schema"));
    }

    [Fact]
    public async Task ShutdownRejectsNewScheduleClaimsWhileExistingExecutionDrains()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        using var active = f.Store.AcquireExecutionLease();
        var shutdown = Task.Run(f.Store.Dispose);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => f.Store.IsStopping, TimeSpan.FromSeconds(10)));
            Assert.Equal("execution-ledger-stopping", Assert.Throws<ExecutionProblem>(() => f.Claim()).Message);
        }
        finally { active.Dispose(); await shutdown.WaitAsync(TimeSpan.FromSeconds(10)); }
    }
}
