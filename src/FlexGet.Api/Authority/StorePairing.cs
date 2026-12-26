using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Authority;

/// <param name="Revision">Of the report that was reviewed.</param>
/// <param name="ExpectedLedger">The identity of the ledger the operator means.</param>
/// <param name="Reconciliation">What was compared outside this application, and what it showed.</param>
internal sealed record PairingAdoption(string RequestId, string Revision, string ExpectedLedger, string Statement, string Reconciliation);

/// <summary>How the execution ledger and the native state store stand to each other.</summary>
/// <param name="State">
/// <c>paired</c>, or why not. Anything but paired refuses every reservation and remote add.
/// </param>
/// <param name="Adoptable">
/// Nothing contradicts and the association is not shown: an installation operator who has
/// reconciled may state that the stores belong together.
/// </param>
internal sealed record PairingStatus(string State, string? Detail, bool Adoptable, string? Installation,
    string? ExpectedLedger, string ActualLedger, string? ExpectedState, string? ActualState, long? LedgerCheckpoint, long? StateCheckpoint)
{
    internal bool Paired => State == StorePairing.Paired;
    /// <summary>What the two stores show of each other; only before they are paired.</summary>
    public PairingReport? Report { get; init; }
}

/// <summary>
/// Binds one execution ledger to one native state store (architecture §43.1). An identity is
/// recorded once and never replaced. An empty store is never paired with a used one, stores
/// that share something are not thereby consistent (§45.2), and a mismatch is never repaired
/// here: it stops submissions until the right files are back.
/// <para>
/// A checkpoint shared by both advances before every remote add, so one store restored from
/// an older backup is told apart. A backup of both, restored together, cannot be: nothing in
/// either knows what was submitted after it was taken.
/// </para>
/// <para>
/// Of an established installation (S4B.2) nothing is paired or adopted: stores found without their
/// identity under a running application are replaced stores.
/// </para>
/// </summary>
internal sealed class StorePairing(IExecutionHistoryStore history, NativeStateStore state, TimeProvider clock,
    ILogger<StorePairing> logger, InstallationIdentity? established = null) : ISubmissionSafety
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    /// <summary>Lets a test stop between the writes of the two stores. Unused by the application.</summary>
    internal Action<string>? Observe { get; set; }
    internal const string Paired = "paired";
    private readonly object gate = new();

    private IPairingLedger Ledger => (IPairingLedger)history;
    private string LedgerId => ((IReleaseLedger)history).ReleaseLedgerId;

    private static string NewId(string prefix) => prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    /// <summary>
    /// Reads how the stores stand and, only where it is safe, completes or establishes the
    /// pairing. Repeating it changes nothing.
    /// </summary>
    private string? reported;

    internal PairingStatus Verify()
    {
        lock (gate)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var status = Read(establish: true);
                Observability.OperationalTelemetry.PairingDuration.Record(watch.Elapsed.TotalSeconds);
                // Said when it changes, not at every submission.
                if (status.State != reported)
                {
                    reported = status.State;
                    Observability.OperationalLog.Write(logger, status.Paired ? Observability.OperationalEvents.PairingVerified
                        : Observability.OperationalEvents.PairingRefused, ("Outcome", status.State));
                }
                return status;
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning("Store pairing could not be verified: {ErrorType}.", e.GetType().Name);
                return new("unreadable", null, false, null, null, "unknown", null, null, null, null);
            }
        }
    }

    private PairingStatus Read(bool establish)
    {
        // Without a ledger that records a pairing nothing can be shown to belong together.
        if (history is not IPairingLedger || history is not IReleaseLedger)
            return new("unreadable", "The ledger records no pairing.", false, null, null, "unknown", null, state.Identity()?.StateId, null, null);
        var row = Ledger.Pairing();
        var identity = state.Identity();
        var ledgerId = LedgerId;
        PairingStatus Status(string value, string? detail = null, bool adoptable = false) => new(value, detail, adoptable,
            row?.Installation ?? identity?.Installation, row?.LedgerId ?? identity?.LedgerId, ledgerId, row?.StateId,
            identity?.StateId, row?.Checkpoint, identity?.Checkpoint);

        if (established is not null && row is null)
            return Status("ledger-missing-or-replaced", "The ledger of this installation was paired and this one is not.");
        if (established is not null && identity is null)
            return Status("state-missing-or-replaced", "The state store of this installation was paired and this one is not.");
        if (row is null && identity is not null)
            return Status("ledger-missing-or-replaced", "The state store was paired and this ledger was not.");
        if (row is not null && row.LedgerId != ledgerId)
            return Status("ledger-mismatch", "The pairing record belongs to another ledger.");

        if (row is { Phase: Paired })
        {
            var (verdict, detail) = Judge(row, identity, ledgerId);
            if (verdict != Paired) return Status(verdict, detail);
            // Stopped between writing the state store and recording that it was written.
            if (identity!.Checkpoint > row.Checkpoint && establish) Ledger.SetCheckpoint(identity.Checkpoint, row.Pending);
            return Status(Paired);
        }

        if (row is not null)
        {
            // Initialization was interrupted. It is completed only for the store it was begun for.
            if (identity is not null && (identity.StateId != row.StateId || identity.Installation != row.Installation || identity.LedgerId != row.LedgerId))
                return Status("state-mismatch", "Pairing was begun with another state store.");
            // An operator who reconciled has answered for what cannot be told, not for what contradicts.
            if (identity is null && Assess() is { Verdict: PairingReport.Inconsistent } found)
                return Status("pairing-evidence-inconsistent", "The state store found now contradicts the ledger.") with { Report = found };
            if (!establish) return Status("pairing-incomplete");
            state.EstablishIdentity(new(row.Installation, row.StateId, row.LedgerId, row.Checkpoint));
            Ledger.CompletePairing();
            return Read(establish: false);
        }

        var ledger = Ledger.PairingFacts();
        var native = state.PairingFacts();
        var report = PairingAssessment.Read(ledger, native, ledgerId);
        PairingStatus Refused(string value, string detail, bool adoptable = false) => Status(value, detail, adoptable) with { Report = report };
        // Empty beside used is a replaced store, not a new installation.
        if (ledger.Protective && !native.Used)
            return Refused("state-empty-beside-used-ledger", "The ledger holds reservations and the state store is empty.");
        if (native.Used && !ledger.Used && ledger.Executions.Count == 0)
            return Refused("ledger-empty-beside-used-state", "The state store has history and the ledger is empty.");
        if (native.Events.Count > 0 && native.Events.All(e => e.LedgerId != ledgerId))
            return Refused("state-of-another-ledger", "The events of the state store were written for another ledger.");
        if (report.Verdict == PairingReport.Inconsistent)
            return Refused("pairing-evidence-inconsistent", "One store refers to what the other does not hold.");
        if (report.Verdict == PairingReport.Insufficient)
            return Refused("pairing-association-unestablished",
                "Nothing contradicts, and the stores are not shown to be consistent. An installation operator has to reconcile them.", true);
        if (!establish) return Status("pairing-incomplete") with { Report = report };
        var automatic = "automatic-" + NewId("");
        Establish(new(automatic, automatic, "application", report.Revision, JsonSerializer.Serialize(report, Json),
            report.Verdict == PairingReport.Unused ? "Neither store had been used." : "Every reference of each store was found in the other.",
            "", clock.GetUtcNow()));
        return Read(establish: false);
    }

    /// <summary>How a completed pairing record and a state store stand to each other.</summary>
    internal static (string State, string? Detail) Judge(PairingRow row, StoreIdentity? identity, string ledgerId) =>
        row.LedgerId != ledgerId ? ("ledger-mismatch", "The pairing record belongs to another ledger.")
        : identity is null ? ("state-missing-or-replaced", "The ledger was paired and this state store was not.")
        : identity.Installation != row.Installation ? ("installation-mismatch", "The stores come from different installations.")
        : identity.StateId != row.StateId || identity.LedgerId != row.LedgerId ? ("state-mismatch", "The ledger is paired with another state store.")
        : identity.Checkpoint < row.Checkpoint
            ? ("state-older-than-ledger", "The state store is behind the checkpoint of the ledger: an older copy was restored.")
        : identity.Checkpoint > row.Pending
            ? ("ledger-older-than-state", "The ledger is behind the checkpoint of the state store: an older copy was restored.")
        : (Paired, null);

    private PairingReport Assess() => PairingAssessment.Read(Ledger.PairingFacts(), state.PairingFacts(), LedgerId);

    private void Establish(PairingAudit audit)
    {
        var row = new PairingRow(NewId("IN"), LedgerId, NewId("ST"), "initializing", 0, 0);
        // The ledger first: a stop between the two leaves an initialization that can be completed.
        Ledger.BeginPairing(row, audit);
        Observe?.Invoke("pairing-begun");
        state.EstablishIdentity(new(row.Installation, row.StateId, row.LedgerId, 0));
        Observe?.Invoke("pairing-state-written");
        Ledger.CompletePairing();
        logger.LogInformation("The execution ledger and the native state store are paired.");
    }

    /// <summary>
    /// An installation operator's statement that two unpaired, used stores belong together,
    /// with what was done to reconcile them. It is offered only where nothing contradicts,
    /// names the report that was reviewed, replaces no identity and removes nothing. It is
    /// recorded as a statement: it proves nothing about what a restore may have lost.
    /// </summary>
    internal PairingStatus Adopt(string operatorId, PairingAdoption request)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new[] { operatorId, request.Revision, request.ExpectedLedger, request.Statement, request.Reconciliation }, Json))));
        lock (gate)
        {
            if (Ledger.PairingAudits().FirstOrDefault(a => a.RequestId == request.RequestId) is { } done)
                return done.RequestDigest == digest ? Read(establish: true) : throw new InvalidOperationException("pairing-request-reused");
            var status = Read(establish: false);
            if (status.Report?.Verdict == PairingReport.Inconsistent) throw new InvalidOperationException("pairing-contradiction-unresolved");
            if (!status.Adoptable || status.Report is not { } report) throw new InvalidOperationException("pairing-not-adoptable");
            if (report.Revision != request.Revision) throw new InvalidOperationException("pairing-evidence-stale");
            if (request.ExpectedLedger != LedgerId) throw new InvalidOperationException("pairing-store-identity-differs");
            Establish(new(request.RequestId, digest, operatorId, report.Revision, JsonSerializer.Serialize(report, Json),
                request.Statement, request.Reconciliation, clock.GetUtcNow()));
            return Read(establish: false);
        }
    }

    /// <summary>Reads how the stores stand without establishing anything.</summary>
    internal PairingStatus Inspect()
    {
        lock (gate) return Read(establish: false);
    }

    /// <summary>How the pairing came to be, newest last.</summary>
    internal IReadOnlyList<PairingAudit> History() => history is IPairingLedger ? Ledger.PairingAudits() : [];

    string? ISubmissionSafety.Refusal()
    {
        var status = Verify();
        return status.Paired ? OutstandingSeriesAuthority() : "database-pairing-" + status.State;
    }

    /// <summary>
    /// Why per-series authority state an earlier build left, in either store, stops every
    /// acquisition (S2A), or null: a protected or suspended series, an unfinished transition, a
    /// claimed name or a freeze marker. This build cannot honour it and never discards it.
    /// </summary>
    internal string? OutstandingSeriesAuthority()
    {
        try
        {
            return (history as IPairingLedger)?.OutstandingSeriesAuthority()
                ?? (state.FrozenSeries().Count > 0 ? "series-authority-outstanding" : null);
        }
        catch (SqliteException) { return "series-authority-evidence-unavailable"; }
    }

    void ISubmissionSafety.BeforeSend() => Advance();

    /// <summary>Advances the shared checkpoint: ledger intent, state store, ledger record.</summary>
    internal void Advance()
    {
        lock (gate)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var row = Ledger.Pairing() ?? throw new InvalidOperationException("database-pairing-missing");
            var next = Math.Max(row.Pending, row.Checkpoint) + 1;
            Ledger.SetCheckpoint(row.Checkpoint, next);
            Observe?.Invoke("checkpoint-pending-written");
            state.SetCheckpoint(next);
            Observe?.Invoke("checkpoint-state-written");
            Ledger.SetCheckpoint(next, next);
            Observability.OperationalTelemetry.CheckpointDuration.Record(watch.Elapsed.TotalSeconds);
        }
    }
}
