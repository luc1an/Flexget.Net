using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;
using System.Diagnostics;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    [Theory]
    [InlineData("before", ScheduleOccurrenceState.Claimed, false)]
    [InlineData("transaction", ScheduleOccurrenceState.Claimed, false)]
    [InlineData("committed", ScheduleOccurrenceState.ReconciliationRequired, true)]
    [InlineData("executing", ScheduleOccurrenceState.ReconciliationRequired, true)]
    [InlineData("effects", ScheduleOccurrenceState.ReconciliationRequired, true)]
    [InlineData("completed", ScheduleOccurrenceState.Finished, true)]
    public async Task KilledDispatchProcessPreservesEachDurableBoundary(string boundary, ScheduleOccurrenceState expected, bool receipt)
    {
        using var f = new Ledger(); f.Store.Dispose();
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
        start.ArgumentList.Add("--schedule-dispatch-crash"); start.ArgumentList.Add(f.Path); start.ArgumentList.Add(boundary);
        using var process = Process.Start(start)!;
        try
        {
            Assert.Equal("boundary", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            f.Restart();
            var occurrence = Assert.Single(f.Store.ListSchedules("owner"));
            var observed = f.Store.GetOccurrence("owner", $"occ2-series-hourly:{Anchor.AddHours(1).UtcTicks}")!;
            Assert.Equal(expected, observed.State);
            Assert.Equal(receipt, f.Store.Get("owner", "scheduled") is not null);
            Assert.Equal(receipt, f.Store.Registration("owner", "scheduled") is not null);
            var count = f.Store.GetOccurrenceTransitions("owner", observed.Id).Count;
            f.Restart(); Assert.Equal(count, f.Store.GetOccurrenceTransitions("owner", observed.Id).Count);
            Assert.Equal(expected, f.Store.GetOccurrence("owner", observed.Id)!.State);
            Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", occurrence.Definition.Id, 1, observed.ScheduledAt, Fingerprint).Status);
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    private static ExecutionRecord DispatchReceipt(string id = "scheduled") =>
        new(id, "series", "snapshot", "execute", "running", Anchor.AddHours(1), null, []);

    private static ScheduleClaimResult DispatchClaim(Ledger f)
    {
        f.Store.CreateSchedule(Definition(), Fingerprint);
        ScheduleGrantFixture.Authorize(f.Store, "owner", "series-hourly");
        f.Clock.Now = Anchor.AddHours(1);
        return f.Store.ClaimOccurrence("owner", "series-hourly", 1, f.Clock.Now, Fingerprint);
    }

    [Fact]
    public void DispatchCommitsReceiptRegistrationOccurrenceAndAuditTogether()
    {
        using var f = new Ledger(); var claim = DispatchClaim(f);
        var running = f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true);
        Assert.Equal(ScheduleOccurrenceState.Running, running.State);
        Assert.Equal("scheduled", running.ExecutionId);
        Assert.Equal("running", f.Store.Get("owner", "scheduled")!.Status);
        Assert.Equal("pending", f.Store.Registration("owner", "scheduled")!.State);
        var audit = f.Store.GetOccurrenceTransitions("owner", running.Id);
        Assert.Equal(2, audit.Count); Assert.Equal("scheduled", audit[1].ExecutionId);
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("registration")]
    [InlineData("state")]
    [InlineData("audit")]
    public void DispatchFailureRollsBackEveryWrite(string boundary)
    {
        using var f = new Ledger(); var claim = DispatchClaim(f);
        string target = boundary switch { "receipt" => "BEFORE INSERT ON executions", "registration" => "BEFORE INSERT ON notification_registrations",
            "state" => "BEFORE UPDATE ON schedule_occurrences", _ => "BEFORE INSERT ON schedule_transitions" };
        f.Sql($"CREATE TRIGGER dispatch_fault {target} BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM executions"));
        Assert.Equal(0, f.Scalar("SELECT count(*) FROM notification_registrations"));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_transitions"));
        Assert.Equal(claim.Occurrence, f.Store.GetOccurrence("owner", claim.Occurrence!.Id));
    }

    [Fact]
    public void CancellationImmediatelyBeforeCommitRollsBackHandoff()
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); using var cancel = new CancellationTokenSource();
        int reads = 0; f.Clock.OnRead = () => { if (++reads == 2) cancel.Cancel(); };
        Assert.Throws<OperationCanceledException>(() => f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true, cancel.Token));
        f.Clock.OnRead = null;
        Assert.Null(f.Store.Get("owner", "scheduled")); Assert.Null(f.Store.Registration("owner", "scheduled"));
        Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Occurrence!.Id));
    }

    [Fact]
    public void ExistingObservationAndDuplicateDispatchCannotAuthorizeExecution()
    {
        using var f = new Ledger(); var claim = DispatchClaim(f);
        var existing = f.Store.ClaimOccurrence("owner", "series-hourly", 1, f.Clock.Now, Fingerprint);
        Assert.Equal(ScheduleClaimStatus.Existing, existing.Status);
        Assert.Throws<ScheduleLedgerException>(() => f.Store.BeginScheduledExecution(new("owner"), existing, Fingerprint, DispatchReceipt(), false));
        f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), false);
        Assert.Throws<ScheduleLedgerException>(() => f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt("duplicate"), false));
        Assert.Null(f.Store.Get("owner", "duplicate")); Assert.Equal(1, f.Scalar("SELECT count(*) FROM executions"));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("revision")]
    [InlineData("fingerprint")]
    [InlineData("owner")]
    [InlineData("receipt-owner")]
    [InlineData("receipt-task")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("instant")]
    public void DispatchRevalidatesDurableEligibility(string scenario)
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); var receipt = DispatchReceipt();
        var owner = new ScheduledExecutionOwner("owner"); string fingerprint = Fingerprint;
        switch (scenario)
        {
            case "disabled": f.Store.UpdateSchedule(Definition() with { Enabled = false }, Fingerprint); break;
            case "deleted": f.Store.DeleteSchedule("owner", "series-hourly", 1); break;
            case "revision": f.Store.UpdateSchedule(Definition() with { Trigger = new IntervalTrigger(7200, Anchor) }, Fingerprint); break;
            case "fingerprint": fingerprint = ChangedFingerprint; break;
            case "owner": owner = new("another"); break;
            case "receipt-owner": f.Store.Save("another", receipt); break;
            case "receipt-task": receipt = receipt with { Task = "other" }; break;
            case "expired": f.Clock.Now = f.Clock.Now.AddMinutes(2); break;
            case "future": f.Clock.Now = f.Clock.Now.AddSeconds(-1); break;
            case "instant": claim = f.Store.ClaimOccurrence("owner", "series-hourly", 1, f.Clock.Now.AddTicks(-1), Fingerprint); break;
        }
        Assert.ThrowsAny<Exception>(() => f.Store.BeginScheduledExecution(owner, claim, fingerprint, receipt, true));
        Assert.Equal(ScheduleOccurrenceState.Claimed, f.Store.GetOccurrence("owner", claim.Occurrence!.Id)!.State);
        Assert.Null(f.Store.Registration("owner", receipt.Id));
    }

    [Theory]
    [InlineData("completed", "submitted", "delivered", false)]
    [InlineData("partial", "failed", "failed", false)]
    [InlineData("reconciliation-required", "reconciliation-required", "delivered", true)]
    [InlineData("completed", "submitted", "interrupted", true)]
    public void FinalizationPersistsKnownAndUncertainOutcomes(string status, string entry, string notification, bool uncertain)
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); var receipt = DispatchReceipt();
        f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, receipt, false);
        var completed = receipt with { Status = status, FinishedAt = f.Clock.Now,
            Entries = [new("E1", "Show", "accepted", entry, "test")],
            Notifications = [new("notify", "email", notification)] };
        var result = f.Store.FinishScheduledExecution("owner", claim.Occurrence!.Id, completed);
        Assert.Equal(uncertain ? ScheduleOccurrenceState.ReconciliationRequired : ScheduleOccurrenceState.Finished, result.State);
        Assert.Equal(status, f.Store.Get("owner", receipt.Id)!.Status);
        Assert.Equal(3, f.Store.GetOccurrenceTransitions("owner", result.Id).Count);
        f.Restart(); Assert.Equal(result.State, f.Store.GetOccurrence("owner", result.Id)!.State);
    }

    [Fact]
    public void FinalizationRollbackLeavesReceiptAndOccurrenceUnfinished()
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); var receipt = DispatchReceipt();
        f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, receipt, false);
        f.Sql("CREATE TRIGGER final_fault BEFORE INSERT ON schedule_transitions BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => f.Store.FinishScheduledExecution("owner", claim.Occurrence!.Id,
            receipt with { Status = "completed", FinishedAt = f.Clock.Now }));
        Assert.Equal("running", f.Store.Get("owner", receipt.Id)!.Status);
        Assert.Equal(ScheduleOccurrenceState.Running, f.Store.GetOccurrence("owner", claim.Occurrence!.Id)!.State);
    }

    [Fact]
    public void ReceiptExistenceNeverProvesCompletionAndAcknowledgementNeverPermitsReplay()
    {
        using var f = new Ledger(); var claim = DispatchClaim(f); var receipt = DispatchReceipt();
        f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, receipt, false);
        Assert.Throws<ScheduleLedgerException>(() => f.Store.FinishScheduledExecution("owner", claim.Occurrence!.Id, receipt));
        f.Restart(); var recovered = f.Store.GetOccurrence("owner", claim.Occurrence!.Id)!;
        Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, recovered.State);
        Assert.Equal(ScheduleLedgerCodes.RecoveryExplicitActionRequired, Assert.Throws<ScheduleLedgerException>(() => f.Store.AcknowledgeScheduledRecovery("owner", recovered.Id, recovered.State)).Code);
        var acknowledged = f.Store.AcknowledgeRecovery("owner", recovered.Id, f.Store.GetRecovery("owner", recovered.Id)!.Version, Guid.NewGuid().ToString("N"), RecoveryAcknowledgementReason.OperatorReview);
        Assert.Equal(recovered.State, f.Store.GetOccurrence("owner", acknowledged.OccurrenceId)!.State);
        Assert.Empty(f.Store.InspectScheduleRecovery("owner"));
        Assert.Equal(ScheduleOccurrenceReason.OperatorAcknowledged, f.Store.GetOccurrenceTransitions("owner", recovered.Id)[^1].Reason);
        var count = f.Store.GetOccurrenceTransitions("owner", recovered.Id).Count;
        f.Restart(); Assert.Equal(count, f.Store.GetOccurrenceTransitions("owner", recovered.Id).Count);
        Assert.Equal(ScheduleClaimStatus.Existing, f.Store.ClaimOccurrence("owner", "series-hourly", 1, Anchor.AddHours(1), Fingerprint).Status);
    }
}
