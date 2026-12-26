using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private static ScheduleOccurrence UncertainRecovery(Ledger f)
    {
        var claim = DispatchClaim(f); var receipt = DispatchReceipt() with
        { Entries = [new("E1", "PRIVATE-title", "accepted", "submitting", "PRIVATE-reason", new string('a', 40))] };
        f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, receipt, true);
        f.Store.Save("owner", receipt with { Status = "reconciliation-required" });
        f.Store.SaveIntent("owner", new(receipt.Id, "entries.0", "email", "E1", f.Clock.Now));
        f.Store.SaveAttempt("owner", new(receipt.Id, "entries.0", "email", "E1", "in-progress", "PRIVATE-code", "PRIVATE-payload", f.Clock.Now));
        Assert.True(f.Store.Reserve([f.Store.Identity("reserved-one"), f.Store.Identity("reserved-two")], receipt.Id, "E1", new string('a', 40), "https://PRIVATE-credential@host/secret"));
        f.Store.RequireScheduledReconciliation("owner", claim.Occurrence!.Id);
        return f.Store.GetOccurrence("owner", claim.Occurrence.Id)!;
    }

    [Fact]
    public void HistoryRemovalProtectsScheduledRecoveryEvenAfterAcknowledgement()
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f);
        var item = f.Store.GetRecovery("owner", occurrence.Id)!;
        f.Store.AcknowledgeRecovery("owner", occurrence.Id, item.Version, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview);
        var receipt = f.Store.Get("owner", "scheduled")!;
        f.Store.Save("owner", receipt with
        {
            Status = "completed",
            FinishedAt = f.Clock.Now,
            Entries = [receipt.Entries[0] with { Status = "submitted" }]
        });
        Assert.False(f.Store.DescribeRemoval("owner", f.Store.Get("owner", "scheduled")!).CanRemove);
        Assert.Equal(409, Assert.Throws<ExecutionProblem>(() => f.Store.Remove("owner", "scheduled")).Status);
        Assert.NotNull(f.Store.GetRecovery("owner", occurrence.Id)!.Receipt);
        Assert.True(f.Store.HasIdentity(f.Store.Identity("reserved-one")));
    }

    [Fact]
    public void RecoverySnapshotIsBoundedOwnerScopedAndContainsOnlySafeEvidence()
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f);
        var item = Assert.Single(f.Store.ListActiveRecovery("owner"));
        Assert.Equal(occurrence, item.Occurrence); Assert.Equal(3, item.Version);
        Assert.Equal(ScheduleOccurrenceReason.ExecutionUncertain, item.ReconciliationReason);
        Assert.True(item.Active); Assert.True(item.CanAcknowledge); Assert.Null(item.Receipt!.FinishedAt);
        Assert.Equal("reconciliation-required", item.Receipt.Status);
        Assert.Equal(2, item.ReservationCount); Assert.Equal("in-progress", Assert.Single(item.NotificationStatuses).Status);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(item));
        var reserved = Assert.Single(f.Store.ListRecoveryReservations("owner", occurrence.Id));
        Assert.Equal("E1", reserved.EntryId); Assert.Equal(new string('a', 40), reserved.InfoHash); Assert.Null(reserved.EndpointIdentity);
        Assert.Equal(2, reserved.IdentityCount); Assert.Empty(f.Store.ListRecoveryReservations("owner", occurrence.Id, "E1"));
        Assert.Empty(f.Store.ListActiveRecovery("other")); Assert.Null(f.Store.GetRecovery("other", occurrence.Id));
        Assert.Null(f.Store.GetExecutionRecovery("other", "scheduled")); Assert.Empty(f.Store.ListRecoveryAudit("other", occurrence.Id));
        Assert.Empty(f.Store.ListRecoveryReservations("other", occurrence.Id));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.ListActiveRecovery("owner", limit: 101));
    }

    [Fact]
    public void AcknowledgementRetiresWithoutRewritingAnyOutcomeAndRetriesAreIdempotent()
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f); var before = f.Store.GetRecovery("owner", occurrence.Id)!;
        string receipt = JsonSerializer.Serialize(f.Store.Get("owner", "scheduled"));
        string notifications = JsonSerializer.Serialize(f.Store.Attempts("owner", "scheduled"));
        string key = Guid.NewGuid().ToString("N");
        var ack = f.Store.AcknowledgeRecovery("owner", occurrence.Id, before.Version, key, RecoveryAcknowledgementReason.InvestigatingExternally);
        Assert.Equal(ack, f.Store.AcknowledgeRecovery("owner", occurrence.Id, before.Version, key, RecoveryAcknowledgementReason.InvestigatingExternally));
        Assert.Equal("owner", ack.Actor); Assert.Equal(4, ack.AuditVersion);
        Assert.Empty(f.Store.ListActiveRecovery("owner")); Assert.Empty(f.Store.InspectScheduleRecovery("owner"));
        Assert.Equal(occurrence, f.Store.GetOccurrence("owner", occurrence.Id));
        Assert.Equal(receipt, JsonSerializer.Serialize(f.Store.Get("owner", "scheduled")));
        Assert.Equal(notifications, JsonSerializer.Serialize(f.Store.Attempts("owner", "scheduled")));
        Assert.True(f.Store.HasIdentity(f.Store.Identity("reserved-one"))); Assert.True(f.Store.HasIdentity(f.Store.Identity("reserved-two")));
        var historical = f.Store.GetRecovery("owner", occurrence.Id)!;
        Assert.False(historical.Active); Assert.False(historical.CanAcknowledge); Assert.Equal(ack, historical.Acknowledgement);
        Assert.Equal(before.RecoveryAt, historical.RecoveryAt); Assert.Equal(before.ReconciliationReason, historical.ReconciliationReason);
        Assert.Equal(4, f.Store.GetOccurrenceTransitions("owner", occurrence.Id).Count);
        Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, Assert.Single(f.Store.ListRecoveryAudit("owner", occurrence.Id, 3)).To);
        for (int i = 0; i < 2; i++)
        {
            f.Restart(); Assert.Empty(f.Store.ListActiveRecovery("owner"));
            Assert.Equal(ack, f.Store.GetRecovery("owner", occurrence.Id)!.Acknowledgement);
            Assert.Equal(4, f.Store.GetOccurrenceTransitions("owner", occurrence.Id).Count);
            Assert.Equal("reconciliation-required", f.Store.Get("owner", "scheduled")!.Status);
            Assert.Contains(f.Store.Attempts("owner", "scheduled"), a => a.Status == "interrupted");
            Assert.True(f.Store.HasIdentity(f.Store.Identity("reserved-one")));
        }
    }

    [Theory]
    [InlineData(ScheduleOccurrenceState.Claimed, true)]
    [InlineData(ScheduleOccurrenceState.Interrupted, true)]
    [InlineData(ScheduleOccurrenceState.ReconciliationRequired, true)]
    [InlineData(ScheduleOccurrenceState.Running, false)]
    [InlineData(ScheduleOccurrenceState.Finished, false)]
    [InlineData(ScheduleOccurrenceState.Skipped, false)]
    [InlineData(ScheduleOccurrenceState.Blocked, false)]
    public void OnlyQuiescentUnresolvedStatesCanBeAcknowledged(ScheduleOccurrenceState state, bool allowed)
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); string id = claim.Occurrence!.Id;
        if (state is ScheduleOccurrenceState.Running or ScheduleOccurrenceState.Finished or ScheduleOccurrenceState.ReconciliationRequired)
        {
            var receipt = DispatchReceipt(); f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, receipt, false);
            if (state == ScheduleOccurrenceState.Finished) f.Store.FinishScheduledExecution("owner", id, receipt with { Status = "completed", FinishedAt = f.Clock.Now });
            if (state == ScheduleOccurrenceState.ReconciliationRequired) f.Store.RequireScheduledReconciliation("owner", id);
        }
        else if (state != ScheduleOccurrenceState.Claimed) f.Store.TransitionOccurrence("owner", id, ScheduleOccurrenceState.Claimed, state, ScheduleOccurrenceReason.ProcessInterrupted);
        var snapshot = f.Store.GetRecovery("owner", id)!;
        if (allowed)
        {
            f.Store.AcknowledgeRecovery("owner", id, snapshot.Version, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview);
            Assert.Equal(state, f.Store.GetOccurrence("owner", id)!.State); Assert.Empty(f.Store.ListActiveRecovery("owner"));
            if (state == ScheduleOccurrenceState.Claimed)
            {
                Assert.Equal(ScheduleLedgerCodes.RecoveryAlreadyAcknowledged, Assert.Throws<ScheduleLedgerException>(() =>
                    f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true)).Code);
                Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", "series-hourly", 1, f.Clock.Now, Fingerprint).Status);
            }
        }
        else Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, snapshot.Version, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview));
    }

    [Fact]
    public void InvalidStaleOrMismatchedRetryRequestsNeverWriteAudit()
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f); string id = occurrence.Id; string key = Guid.NewGuid().ToString("N");
        Assert.Equal(ScheduleLedgerCodes.StateConflict, Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, 2, key, RecoveryAcknowledgementReason.OperatorReview)).Code);
        Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("other", id, 3, key, RecoveryAcknowledgementReason.OperatorReview));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, 3, key, RecoveryAcknowledgementReason.LegacyOperatorAcknowledgement));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, 3, "not-a-guid", RecoveryAcknowledgementReason.OperatorReview));
        Assert.Equal(3, f.Store.GetOccurrenceTransitions("owner", id).Count);
        f.Store.AcknowledgeRecovery("owner", id, 3, key, RecoveryAcknowledgementReason.OperatorReview);
        Assert.Equal(ScheduleLedgerCodes.RecoveryRequestConflict, Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, 3, key, RecoveryAcknowledgementReason.NoReplayRequested)).Code);
        Assert.Equal(ScheduleLedgerCodes.RecoveryAlreadyAcknowledged, Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, 3, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview)).Code);
        Assert.Equal(4, f.Store.GetOccurrenceTransitions("owner", id).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentAcknowledgementsProduceOneDurableEvent(bool sameKey)
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f); string key = Guid.NewGuid().ToString("N");
        string Attempt(string request)
        {
            try { f.Store.AcknowledgeRecovery("owner", occurrence.Id, 3, request, RecoveryAcknowledgementReason.OperatorReview); return "acknowledged"; }
            catch (ScheduleLedgerException error) { return error.Code; }
        }
        var results = await Task.WhenAll(Task.Run(() => Attempt(key)), Task.Run(() => Attempt(sameKey ? key : Guid.NewGuid().ToString("N"))));
        Assert.Equal(sameKey ? 2 : 1, results.Count(r => r == "acknowledged"));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_recovery_acknowledgements")); Assert.Equal(4, f.Store.GetOccurrenceTransitions("owner", occurrence.Id).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcknowledgementRacingDispatchCannotRetireAnActiveExecution(bool admissionFirst)
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); string id = claim.Occurrence!.Id;
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); using var secondEntered = new ManualResetEventSlim(); int reads = 0;
        f.Clock.OnRead = () => { if (Interlocked.Increment(ref reads) == (admissionFirst ? 2 : 1)) { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(15))); } };
        Task? first = null; Task? second = null;
        try
        {
            first = admissionFirst ? Task.Run(() => f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), false))
                : Task.Run(() => f.Store.AcknowledgeRecovery("owner", id, 1, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            second = Task.Run(() =>
            {
                secondEntered.Set();
                if (admissionFirst) Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeRecovery("owner", id, 1, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview));
                else Assert.Equal(ScheduleLedgerCodes.RecoveryAlreadyAcknowledged, Assert.Throws<ScheduleLedgerException>(() => f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), false)).Code);
            });
            Assert.True(secondEntered.Wait(TimeSpan.FromSeconds(10))); release.Set(); await Task.WhenAll(first, second);
        }
        finally { release.Set(); if (first is not null) await first; if (second is not null) await second; f.Clock.OnRead = null; }
        Assert.Equal(admissionFirst ? ScheduleOccurrenceState.Running : ScheduleOccurrenceState.Claimed, f.Store.GetOccurrence("owner", id)!.State);
        Assert.Equal(admissionFirst, f.Store.GetRecovery("owner", id)!.Active);
    }

    [Theory]
    [InlineData("schedule_recovery_acknowledgements")]
    [InlineData("schedule_transitions")]
    public void FailedAcknowledgementRollsBackRetirementAndAuditTogether(string table)
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f);
        f.Sql($"CREATE TRIGGER failed_ack BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'test'); END");
        Assert.Throws<SqliteException>(() => f.Store.AcknowledgeRecovery("owner", occurrence.Id, 3, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview));
        Assert.True(f.Store.GetRecovery("owner", occurrence.Id)!.Active); Assert.Equal(3, f.Store.GetOccurrenceTransitions("owner", occurrence.Id).Count);
    }

    [Fact]
    public void VersionThreeLegacyAcknowledgementMigratesWithoutInventingAnActorOrAudit()
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f); long acknowledged = f.Clock.Now.AddMinutes(1).UtcTicks;
        f.Sql($"UPDATE schedule_occurrences SET reason='OperatorAcknowledged',updated_ticks={acknowledged}; " +
            $"INSERT INTO schedule_transitions VALUES('{occurrence.Id}',4,'ReconciliationRequired','ReconciliationRequired',{acknowledged},'OperatorAcknowledged','scheduled'); " +
            "DROP TABLE schedule_recovery_acknowledgements; UPDATE schedule_schema SET version=3");
        using (var read = new ExecutionHistoryStore(Config(f.Path), readOnly: true))
        {
            Assert.NotNull(read.Get("owner", "scheduled")); Assert.Throws<ScheduleLedgerException>(() => read.GetRecovery("owner", occurrence.Id));
            Assert.Equal(3, f.Scalar("SELECT version FROM schedule_schema"));
        }
        for (int i = 0; i < 2; i++)
        {
            f.Restart(); Assert.Equal(4, f.Scalar("SELECT version FROM schedule_schema")); Assert.Empty(f.Store.ListActiveRecovery("owner"));
            var old = f.Store.GetRecovery("owner", occurrence.Id)!;
            Assert.Null(old.Acknowledgement!.Actor); Assert.Null(old.Acknowledgement.RequestId);
            Assert.Equal(RecoveryAcknowledgementReason.LegacyOperatorAcknowledgement, old.Acknowledgement.Reason);
            Assert.Equal(ScheduleOccurrenceReason.ExecutionUncertain, old.ReconciliationReason);
            Assert.Equal(occurrence.UpdatedAt, old.RecoveryAt);
            Assert.Equal(4, f.Store.GetOccurrenceTransitions("owner", occurrence.Id).Count);
            Assert.True(f.Store.HasIdentity(f.Store.Identity("reserved-one")));
        }
    }

    [Fact]
    public void RecoveryMigrationFailurePreservesVersionThreeEvidence()
    {
        using var f = new Ledger(); var occurrence = UncertainRecovery(f);
        f.Sql("DROP TABLE schedule_recovery_acknowledgements; CREATE TABLE schedule_recovery_acknowledgements(wrong_column TEXT); UPDATE schedule_schema SET version=3");
        Assert.Throws<SqliteException>(() => f.Restart()); Assert.Equal(3, f.Scalar("SELECT version FROM schedule_schema"));
        Assert.Equal(3, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        f.Sql("DROP TABLE schedule_recovery_acknowledgements"); f.Restart(); Assert.True(f.Store.GetRecovery("owner", occurrence.Id)!.Active);
    }

    [Fact]
    public void RevokingInvalidatedConsentIsTerminalObservationWithoutNewAudit()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var granted = Grant(f);
        f.Store.UpdateSchedule(Definition() with { Trigger = new IntervalTrigger(7200, Anchor) }, Fingerprint);
        var invalidated = Assert.Single(f.Store.ListScheduleGrants("owner", "series-hourly"));
        Assert.Equal(ScheduleGrantState.Invalidated, invalidated.State);
        Assert.Equal(invalidated, f.Store.RevokeScheduleGrant("owner", "series-hourly", granted.Id, 999));
        Assert.Equal(2, f.Store.GetScheduleAuthority("owner", "series-hourly").Version);
        Assert.Equal(2, f.Store.ListGrantTransitions("owner", "series-hourly").Count);
        var fresh = Grant(f, version: 2, revision: 2);
        Assert.Equal(invalidated, f.Store.RevokeScheduleGrant("owner", "series-hourly", granted.Id, 0));
        Assert.Equal(fresh, f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
    }
}
