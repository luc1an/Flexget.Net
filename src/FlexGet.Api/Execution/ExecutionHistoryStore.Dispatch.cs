using System.Text.Json;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution;

public sealed partial class ExecutionHistoryStore : IScheduledExecutionStore
{
    // A bounded dispatch window, never downtime catch-up. Rechecked inside the write transaction.
    internal static readonly TimeSpan DispatchWindow = TimeSpan.FromMinutes(1);

    public ScheduleOccurrence BeginScheduledExecution(ScheduledExecutionOwner owner, ScheduleClaimResult claim,
        string fingerprint, ExecutionRecord receipt, bool notificationsRequired, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (claim.Status != ScheduleClaimStatus.Claimed || claim.Occurrence is not { } expected || expected.Owner != owner.UserId)
            throw ScheduleError(ScheduleLedgerCodes.DispatchClaimInvalid);
        ValidateFingerprint(fingerprint);
        using var lease = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        var occurrence = ReadOccurrence(db, tx, owner.UserId, expected.Id) ?? throw ScheduleError(ScheduleLedgerCodes.OccurrenceNotFound);
        if (occurrence != expected || occurrence.State != ScheduleOccurrenceState.Claimed || occurrence.ExecutionId is not null || occurrence.Reason is not null)
            throw ScheduleError(ScheduleLedgerCodes.StateConflict);
        if (HasRecoveryAcknowledgement(db, tx, owner.UserId, occurrence.Id)) throw ScheduleError(ScheduleLedgerCodes.RecoveryAlreadyAcknowledged);
        var schedule = ReadSchedule(db, tx, owner.UserId, occurrence.ScheduleId) ?? throw ScheduleError(ScheduleLedgerCodes.NotFound);
        if (schedule.DeletedAt is not null || !schedule.Definition.Enabled)
            throw ScheduleError(ScheduleLedgerCodes.DispatchDisabled);
        if (schedule.Definition.Revision != occurrence.Revision || schedule.Definition.Task != occurrence.Task ||
            schedule.ConfigurationFingerprint != fingerprint || occurrence.ConfigurationFingerprint != fingerprint)
            throw ScheduleError(ScheduleLedgerCodes.DispatchConfigurationChanged);
        var now = scheduleClock.GetUtcNow();
        if (occurrence.ScheduledAt > now || now - occurrence.ScheduledAt > DispatchWindow ||
            occurrence.ClaimedAt > now || now - occurrence.ClaimedAt > DispatchWindow || occurrence.ScheduledAt < schedule.CreatedAt)
            throw ScheduleError(ScheduleLedgerCodes.DispatchExpired);
        if (occurrence.ScheduledAt.UtcTicks == 0) throw ScheduleError(ScheduleLedgerCodes.DispatchInstantInvalid);
        var calculated = ScheduleValidation.GetNextOccurrence(schedule.Definition, occurrence.ScheduledAt.AddTicks(-1), cancellation);
        if (!calculated.IsSuccess || calculated.Occurrences.Count != 1 || calculated.Occurrences[0] != occurrence.ScheduledAt)
            throw ScheduleError(ScheduleLedgerCodes.DispatchInstantInvalid);
        if (receipt.Task != occurrence.Task || receipt.Mode != "execute" || receipt.Status != "running" || receipt.FinishedAt is not null)
            throw ScheduleError(ScheduleLedgerCodes.DispatchReceiptInvalid);
        // Revocation, edits and this handoff serialize on the SAME immediate transaction.
        // A prior verifier result or injected authorization service is never durable consent.
        if (!HasStandingGrant(db, tx, owner.UserId, occurrence)) throw ScheduleError(ScheduleLedgerCodes.DispatchUnauthorized);
        // INSERT, never UPSERT: even a receipt owned by this user cannot authorize another dispatch.
        using (var insert = ScheduleCommand(db, tx,
            "INSERT INTO executions(id,owner,body,started) VALUES(@id,@owner,@body,@started)",
            ("@id", receipt.Id), ("@owner", owner.UserId), ("@body", JsonSerializer.Serialize(receipt)), ("@started", receipt.StartedAt.ToString("O"))))
            insert.ExecuteNonQuery();
        using (var authority = ScheduleCommand(db, tx, """
            INSERT INTO schedule_execution_authorizations(execution_id,grant_id,admitted_ticks)
            SELECT @execution,id,@now FROM schedule_grants WHERE owner=@owner AND schedule_id=@schedule AND state='Active'
            """, ("@execution", receipt.Id), ("@now", now.UtcTicks), ("@owner", owner.UserId), ("@schedule", occurrence.ScheduleId)))
            if (authority.ExecuteNonQuery() != 1) throw ScheduleError(ScheduleLedgerCodes.DispatchUnauthorized);
        if (notificationsRequired)
        {
            using var registration = ScheduleCommand(db, tx,
                "INSERT INTO notification_registrations(execution_id,owner,state,expected,updated) VALUES(@id,@owner,@state,'[]',@now)",
                ("@id", receipt.Id), ("@owner", owner.UserId), ("@state", RegistrationStates.Pending), ("@now", now.ToString("O")));
            registration.ExecuteNonQuery();
        }
        var result = ChangeDispatchedOccurrence(db, tx, occurrence, ScheduleOccurrenceState.Running, null, receipt.Id);
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return result;
    }

    private ScheduleOccurrence ChangeDispatchedOccurrence(SqliteConnection db, SqliteTransaction tx,
        ScheduleOccurrence previous, ScheduleOccurrenceState target, ScheduleOccurrenceReason? reason, string executionId)
    {
        long now = ScheduleNow(previous.UpdatedAt.UtcTicks);
        using var update = ScheduleCommand(db, tx,
            "UPDATE schedule_occurrences SET state=@state,updated_ticks=@now,reason=@reason,execution_id=@execution WHERE id=@id AND owner=@owner AND state=@expected",
            ("@state", target.ToString()), ("@now", now), ("@reason", reason?.ToString()), ("@execution", executionId),
            ("@id", previous.Id), ("@owner", previous.Owner), ("@expected", previous.State.ToString()));
        if (update.ExecuteNonQuery() != 1) throw ScheduleError(ScheduleLedgerCodes.StateConflict);
        InsertScheduleTransition(db, tx, previous.Id, previous.State, target, now, reason, executionId);
        return previous with { State = target, UpdatedAt = ScheduleTime(now), Reason = reason, ExecutionId = executionId };
    }

    public ScheduleOccurrence FinishScheduledExecution(string owner, string occurrenceId, ExecutionRecord receipt)
    {
        using var lease = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        var occurrence = ReadOccurrence(db, tx, owner, occurrenceId) ?? throw ScheduleError(ScheduleLedgerCodes.OccurrenceNotFound);
        if (occurrence.State != ScheduleOccurrenceState.Running || occurrence.ExecutionId != receipt.Id || occurrence.Task != receipt.Task)
            throw ScheduleError(ScheduleLedgerCodes.StateConflict);
        if (receipt.FinishedAt is null || receipt.Status is not ("completed" or "partial" or "reconciliation-required"))
            throw ScheduleError(ScheduleLedgerCodes.DispatchOutcomeInvalid);
        using (var write = ScheduleCommand(db, tx, "UPDATE executions SET body=@body WHERE id=@id AND owner=@owner",
            ("@body", JsonSerializer.Serialize(receipt)), ("@id", receipt.Id), ("@owner", owner)))
            if (write.ExecuteNonQuery() != 1) throw ScheduleError(ScheduleLedgerCodes.ExecutionReceiptNotFound);
        bool uncertain = receipt.Status == "reconciliation-required" ||
            receipt.Entries.Any(e => e.Status is not ("submitted" or "already-present" or "native-receipt-present" or "filtered-out" or "skipped" or "blocked" or "failed")) ||
            (receipt.Notifications?.Any(n => n.Status is not ("delivered" or "failed" or "timed-out" or "skipped" or "unsupported")) ?? false);
        using (var notificationEvidence = ScheduleCommand(db, tx, """
            SELECT 1 FROM notification_registrations WHERE execution_id=@id AND owner=@owner AND state IN ('pending','interrupted')
            UNION ALL
            SELECT 1 FROM notification_attempts WHERE execution_id=@id AND owner=@owner AND status IN ('pending','in-progress','interrupted')
            LIMIT 1
            """, ("@id", receipt.Id), ("@owner", owner)))
            uncertain |= notificationEvidence.ExecuteScalar() is not null;
        var result = ChangeDispatchedOccurrence(db, tx, occurrence,
            uncertain ? ScheduleOccurrenceState.ReconciliationRequired : ScheduleOccurrenceState.Finished,
            uncertain ? ScheduleOccurrenceReason.ExecutionUncertain : null, receipt.Id);
        tx.Commit();
        return result;
    }

    public void RequireScheduledReconciliation(string owner, string occurrenceId)
    {
        // This is a new schedule mutation and must respect shutdown admission. If stopping
        // rejects it, leave Running and its receipt intact for audited restart recovery.
        using var lease = AcquireExecutionLease();
        using var db = OpenSchedule();
        using var tx = db.BeginTransaction(deferred: false);
        var occurrence = ReadOccurrence(db, tx, owner, occurrenceId) ?? throw ScheduleError(ScheduleLedgerCodes.OccurrenceNotFound);
        if (occurrence.State == ScheduleOccurrenceState.Running && occurrence.ExecutionId is { } executionId)
            ChangeDispatchedOccurrence(db, tx, occurrence, ScheduleOccurrenceState.ReconciliationRequired, ScheduleOccurrenceReason.ExecutionUncertain, executionId);
        tx.Commit();
    }

    /// <summary>The pre-management signature cannot provide an audit version, retry key or
    /// review reason. Reject explicitly; callers must use IScheduleRecoveryRepository.</summary>
    public ScheduleOccurrence AcknowledgeScheduledRecovery(string owner, string occurrenceId, ScheduleOccurrenceState expected)
    {
        throw ScheduleError(ScheduleLedgerCodes.RecoveryExplicitActionRequired);
    }

    private void RecoverScheduledDispatches(SqliteConnection db)
    {
        using var tx = db.BeginTransaction(deferred: false);
        var running = new List<ScheduleOccurrence>();
        using (var read = ScheduleCommand(db, tx, OccurrenceSelect + " WHERE state='Running'"))
        using (var rows = read.ExecuteReader())
            while (rows.Read()) running.Add(ReadOccurrenceRow(rows));
        foreach (var occurrence in running)
            ChangeDispatchedOccurrence(db, tx, occurrence, ScheduleOccurrenceState.ReconciliationRequired,
                ScheduleOccurrenceReason.ProcessInterrupted, occurrence.ExecutionId!);
        tx.Commit();
    }
}
