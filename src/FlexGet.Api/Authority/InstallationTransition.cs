using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.State;

namespace FlexGet.Api.Authority;

/// <param name="Action"><c>activate</c> or <c>rollback</c>.</param>
/// <param name="PythonStopped">The operator states that Python FlexGet no longer executes. Nothing here can verify it.</param>
/// <param name="BackupsTaken">The operator states that both stores and the library were backed up. Nothing here can verify it.</param>
/// <param name="AcknowledgeSeenRemoval">The acknowledgement of exactly the imported seen records that left the library, if any did.</param>
internal sealed record InstallationTransitionRequest(string Action, bool PythonStopped, bool BackupsTaken, bool Confirm,
    string? AcknowledgeSeenRemoval = null);

/// <summary>
/// The installation's transition from the Python library to native execution (S1D). One
/// operation, under the execution gate, with the library imported a final time inside it. The
/// authority is recorded in the ledger before anything else changes: <c>activating</c> suspends
/// every execution until the transition ends, so a stop at any point leaves execution suspended,
/// never ambiguous. A refused transition returns to <c>legacy</c>. Nothing is certified: what the
/// operator states is recorded as a statement.
/// </summary>
internal static class InstallationTransition
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The recorded authority, and what it is in effect.</summary>
    internal static object Read(IServiceProvider services)
    {
        var ledger = (ExecutionHistoryStore)services.GetRequiredService<IExecutionHistoryStore>();
        var record = ledger.InstallationAuthority();
        var recorded = record?.Authority ?? ExecutionHistoryStore.LegacyAuthority;
        var pairing = services.GetRequiredService<StorePairing>().Inspect();
        string? library;
        using (var lease = services.GetRequiredService<ImportedSources>().Acquire()) library = lease.DatabasePath;
        var outstanding = services.GetRequiredService<StorePairing>().OutstandingSeriesAuthority();
        var (effective, reason) = recorded switch
        {
            // S2A: per-series authority an earlier build left stops everything until it is settled
            // with that build: this one cannot honour it and never discards it.
            _ when outstanding is not null => ("suspended", outstanding),
            ExecutionHistoryStore.ActivatingAuthority => ("suspended", "activation-not-finished"),
            ExecutionHistoryStore.NativeAuthority when !pairing.Paired => ("suspended", "database-pairing-" + pairing.State),
            ExecutionHistoryStore.NativeAuthority => ("native", null),
            _ when string.IsNullOrWhiteSpace(library) || !File.Exists(library) => ("suspended", "python-library-unavailable"),
            _ => ("legacy", (string?)null)
        };
        return new
        {
            authority = effective, reason, recorded, since = record?.Recorded, @operator = record?.Operator,
            transition = record is null ? (object?)null : JsonDocument.Parse(record.Body).RootElement.Clone()
        };
    }

    internal static async Task<object> Transition(string owner, string operatorId, InstallationTransitionRequest request,
        IServiceProvider services, CancellationToken cancellation)
    {
        if (!request.Confirm) throw new AuthorityProblem("transition-confirmation-required", 400);
        var gate = services.GetRequiredService<ExecutionGate>();
        // No execution, manual addition or reconciliation runs while authority changes.
        if (!await gate.Semaphore.WaitAsync(0, cancellation)) throw new AuthorityProblem("execution-busy");
        try
        {
            return request.Action switch
            {
                "activate" => await Task.Run(() => Activate(owner, operatorId, request, services, cancellation), CancellationToken.None),
                "rollback" => Rollback(operatorId, services),
                _ => throw new AuthorityProblem("transition-action-unknown", 400)
            };
        }
        finally { gate.Semaphore.Release(); }
    }

    /// <summary>Lets a test act while an activation is between its import and its final boundary. Unused by the application.</summary>
    internal static Action<string>? Observe { get; set; }

    /// <summary>The configuration's digest, read through the same bound as every evaluation (S2A).</summary>
    private static string? Digest(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try { return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Simulation.RssSimulations.BoundedFile(path, TaskYamlMetadata.MaximumBytes))); }
        catch (Simulation.SimulationProblem) { throw new AuthorityProblem("transition-configuration-size-limit"); }
    }

    private static object Activate(string owner, string operatorId, InstallationTransitionRequest request, IServiceProvider services,
        CancellationToken cancellation)
    {
        if (!request.PythonStopped || !request.BackupsTaken) throw new AuthorityProblem("transition-statements-required", 400);
        var ledger = (ExecutionHistoryStore)services.GetRequiredService<IExecutionHistoryStore>();
        var state = services.GetRequiredService<NativeStateStore>();
        var pairing = services.GetRequiredService<StorePairing>();
        // Refused before anything is recorded: a native installation never returns to legacy here.
        if (ledger.InstallationAuthority()?.Authority == ExecutionHistoryStore.NativeAuthority)
            throw new AuthorityProblem("installation-already-native");

        // What makes the transition unsafe now. Nothing is recorded when any of it holds.
        var unsafeNow = new List<string>();
        if (ledger.UnsettledOccurrences() > 0) unsafeNow.Add("schedules-not-quiescent");
        if (ledger.UnsettledSubmissions() > 0) unsafeNow.Add("submissions-unresolved");
        if (pairing.Verify() is { Paired: false } status) unsafeNow.Add("database-pairing-" + status.State);
        if (pairing.OutstandingSeriesAuthority() is { } outstanding) unsafeNow.Add(outstanding);
        if (unsafeNow.Count > 0) throw new AuthorityProblem("transition-unsafe:" + string.Join(',', unsafeNow));

        // From here every execution and acquisition is suspended until this transition ends.
        ledger.RecordInstallationAuthority(ExecutionHistoryStore.ActivatingAuthority, operatorId, JsonSerializer.Serialize(new { step = "begun" }, Json));
        try
        {
            var sources = services.GetRequiredService<ImportedSources>();
            string? library, configuration;
            string sourceKind;
            using (var lease = sources.Acquire())
                (library, configuration, sourceKind) = (lease.DatabasePath, Digest(lease.ConfigurationPath), sources.ActiveSource);
            SeriesImportView? import = null;
            NativeSharedHistory? shared = null;
            // S1D.1: a library that is configured is imported, or the transition is refused: one that is
            // missing, unreadable or invalid is never a fresh installation.
            if (!string.IsNullOrWhiteSpace(library))
            {
                if (!File.Exists(library)) throw new AuthorityProblem("transition-python-library-unavailable");
                // The final import of the library, after the operator stated Python has stopped.
                import = services.GetRequiredService<SeriesImportService>().Import(owner, cancellation, request.AcknowledgeSeenRemoval).Import;
                if (import.State is not (SeriesImportState.Completed or SeriesImportState.Partial))
                    throw new AuthorityProblem("transition-final-import-" + import.State);
                shared = state.SharedHistory(owner);
                if (shared is not { Usable: true, SeenState: LegacySharedHistory.Imported, FailureState: LegacySharedHistory.Imported })
                {
                    var regression = import.RunId is null ? null : state.ImportConflicts(owner, import.RunId)
                        .FirstOrDefault(conflict => conflict.Kind == SourceContinuity.SharedHistoryRegressed);
                    throw new AuthorityProblem("transition-shared-history-" + (regression is not null ? "regressed:" + regression.Detail : "incomplete"));
                }
            }
            // No library configured: fresh only when no account of the installation ever imported one.
            else if (state.AnyImportEvidence()) throw new AuthorityProblem("transition-python-library-unavailable");
            Observe?.Invoke("imported");

            // S1D.1: the final boundary, under the source lease, so no source upload or configuration
            // save can land until the authority is recorded. Executions take the gate, which this holds,
            // before the lease; uploads and saves take only the lease: no cycle.
            using (var lease = sources.Acquire())
            {
                if (lease.DatabasePath != library || Digest(lease.ConfigurationPath) != configuration)
                    throw new AuthorityProblem("transition-source-changed");
                if (import is not null)
                {
                    var blockers = new List<string>();
                    using var current = Simulation.LegacyDatabaseSnapshot.Capture(library!, blockers, cancellation);
                    if (current?.Fingerprint != import.SourceFingerprint) throw new AuthorityProblem("transition-source-changed");
                }
                if (ledger.UnsettledSubmissions() > 0) throw new AuthorityProblem("transition-unsafe:submissions-unresolved");
                // A ledger restored from before this point is told apart from this one.
                pairing.Advance();
                var boundary = ledger.IntentWatermark();
                var report = Report(owner, state, ledger, import, shared, sourceKind, request, boundary, cancellation, lease);
                ledger.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, operatorId, JsonSerializer.Serialize(report, Json), owner, boundary);
                return report;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Refused or failed: back to the library, which nothing native acquired beside.
            try { ledger.RecordInstallationAuthority(ExecutionHistoryStore.LegacyAuthority, operatorId,
                JsonSerializer.Serialize(new { activated = false, refusal = e is AuthorityProblem ? e.Message : "transition-failed" }, Json)); }
            catch (Exception) when (e is not OutOfMemoryException) { /* stays activating: suspended */ }
            throw e is AuthorityProblem ? e : new AuthorityProblem("transition-failed", 503);
        }
    }

    /// <summary>
    /// Returns execution to the Python library, only while that loses nothing: no submission
    /// intent beyond the boundary recorded at activation (S1D.1). Otherwise the native evidence
    /// would be unknown to the library.
    /// </summary>
    private static object Rollback(string operatorId, IServiceProvider services)
    {
        var ledger = (ExecutionHistoryStore)services.GetRequiredService<IExecutionHistoryStore>();
        var current = ledger.InstallationAuthority();
        if (current is null || current.Authority == ExecutionHistoryStore.LegacyAuthority) throw new AuthorityProblem("installation-already-legacy");
        if (current.Authority == ExecutionHistoryStore.NativeAuthority && ledger.IntentWatermark() > (current.Boundary ?? 0))
            throw new AuthorityProblem("rollback-would-lose-native-acquisitions");
        ledger.RecordInstallationAuthority(ExecutionHistoryStore.LegacyAuthority, operatorId,
            JsonSerializer.Serialize(new { rolledBack = true, from = current.Authority }, Json));
        return new { authority = ExecutionHistoryStore.LegacyAuthority };
    }

    /// <summary>The one transition result: what was imported, what stays withheld and what is outstanding.</summary>
    private static object Report(string owner, NativeStateStore state, ExecutionHistoryStore ledger, SeriesImportView? import,
        NativeSharedHistory? shared, string sourceKind, InstallationTransitionRequest request, long boundary, CancellationToken cancellation, ImportedSources.Lease sourceLease)
    {
        var inventory = Recovery.ConflictInventory.Read(state, ledger, ledger, owner, null, () => null, cancellation, sourceLease);
        // S2A: the same inputs native execution reads each series with, at the boundary being recorded.
        var inputs = Simulation.RssSimulations.NativeInputs(state, ledger, owner, boundary, null, cancellation, sourceLease);
        var withheld = new List<object>();
        var series = state.ListSeries(owner, cancellation);
        foreach (var item in series)
        {
            var refusal = item.HistoryState is not (NativeHistoryState.Complete or NativeHistoryState.InitializedEmpty)
                ? "history-" + item.HistoryState.ToString().ToLowerInvariant()
                : UnifiedReleaseHistory.Read(state, inputs, owner, item.Id, cancellation).Refusals.FirstOrDefault()?.Code;
            if (refusal is not null) withheld.Add(new { series = item.CanonicalName, reason = refusal });
        }
        var intents = ledger.SubmissionIntents(owner);
        // An established episode or movie keeps its own protection and needs no decision.
        var established = intents.Where(i => i is { Kind: "manual" } && (i.Episode is not null || i.Classification == "movie"))
            .Select(i => ConflictKeys.Manual(i.ExecutionId, i.EntryId)).ToHashSet(StringComparer.Ordinal);
        return new
        {
            activated = true,
            authority = ExecutionHistoryStore.NativeAuthority,
            // S1D.1: one account's history was imported; native execution is limited to it.
            executionOwner = owner,
            accountRestriction = "native-execution-limited-to-execution-owner",
            acquisitionBoundary = boundary,
            historicalSource = import is null ? null : new { kind = sourceKind, fingerprint = import.SourceFingerprint, importRun = import.RunId, generation = import.GenerationId },
            series = new { total = series.Count, executable = series.Count - withheld.Count, withheld = withheld.Count, imported = import?.Summary?.Series },
            withheld,
            sharedHistory = shared is null ? null : new { seen = shared.SeenState, retry = shared.FailureState, shared.SeenRows, shared.FailureRows, shared.RefusedRows },
            acquisitions = new
            {
                // Manual additions nothing classified and no operator resolved: each withholds every series
                // until resolved through recovery.
                unattributedManual = inventory.Conflicts.Where(c => c.Type == "manual-submission" && !c.Resolved && !established.Contains(c.Key))
                    .Select(c => c.Key).ToArray(),
                // Established episodes and movies: protected by their own reservation, nothing to decide.
                establishedManual = established.Order(StringComparer.Ordinal).ToArray(),
                uncertain = intents.Count(i => i.State == IntentOutcome.UncertainState)
            },
            statements = new { pythonStopped = request.PythonStopped, backupsTaken = request.BackupsTaken, verified = false },
            seenRemovalAcknowledged = request.AcknowledgeSeenRemoval
        };
    }
}
