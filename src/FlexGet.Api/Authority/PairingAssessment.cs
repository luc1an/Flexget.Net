using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.State;

namespace FlexGet.Api.Authority;

/// <summary>One thing found about two unpaired stores, with how often.</summary>
internal sealed record PairingFinding(string Code, int Count, string Meaning);

/// <summary>
/// What two stores that were never paired show of each other (architecture §45.2). It reads
/// both completely and is only made before pairing; no submission path computes it.
/// </summary>
/// <param name="Verdict">
/// <c>unused</c>: neither holds anything. <c>verified</c>: everything one refers to is in the
/// other, and something does refer. <c>inconsistent</c>: something refers to what the other
/// does not hold. <c>insufficient</c>: nothing contradicts and the association is not shown.
/// </param>
/// <param name="Revision">Changes with whatever was found, so a reviewed report can be named.</param>
internal sealed record PairingReport(string Verdict, PairingFinding[] Contradictions, PairingFinding[] Gaps,
    IReadOnlyDictionary<string, int> Counts, string Revision)
{
    internal const string Unused = "unused", Verified = "verified", Inconsistent = "inconsistent", Insufficient = "insufficient";

    /// <summary>What no report can say, shown with every one of them.</summary>
    public string Limitation { get; } = "Agreement does not show that nothing was lost. Two stores restored together from " +
        "one earlier backup agree with each other and know nothing of what was submitted after it.";
}

internal static class PairingAssessment
{
    internal static PairingReport Read(LedgerPairingFacts ledger, StatePairingFacts native, string ledgerId)
    {
        var contradictions = new List<PairingFinding>();
        var gaps = new List<PairingFinding>();
        void Against(string code, int count, string meaning) { if (count > 0) contradictions.Add(new(code, count, meaning)); }
        void Gap(string code, int count, string meaning) { if (count > 0) gaps.Add(new(code, count, meaning)); }

        var intents = ledger.Intents.ToDictionary(i => (i.ExecutionId, i.EntryId));
        var observations = ledger.Observations.ToHashSet();
        var mine = native.Events.Where(e => e.LedgerId == ledgerId).ToArray();
        bool Sighting(PairingEvent e) => e.Kind is "discovered" or "rediscovered";

        // ---- what the state store refers to ----
        var others = native.Events.Select(e => e.LedgerId).Concat(native.Checkpoints.Select(c => c.LedgerId))
            .Where(id => id != ledgerId).Distinct(StringComparer.Ordinal).Count();
        Against("events-of-another-ledger", others, "The state store holds events or checkpoints written for another ledger.");
        Against("handoff-without-intent", mine.Count(e => !Sighting(e) && !intents.ContainsKey((e.ExecutionId, e.EntryId))),
            "Submission outcomes are recorded in the state store that the ledger cannot account for.");
        Against("discovery-without-observation", mine.Count(e => Sighting(e) && !observations.Contains((e.ExecutionId, e.EntryId))),
            "Discoveries are recorded in the state store that the ledger does not hold.");
        Against("state-ahead-of-ledger", mine.Count(e => e.Sequence > (Sighting(e) ? ledger.LastObservation : ledger.LastIntent)) +
            native.Checkpoints.Count(c => c.LedgerId == ledgerId && c.Sequence > ledger.LastObservation),
            "The state store has read further into the ledger than the ledger goes.");
        Against("receipt-unknown-to-ledger", native.Receipts.Count(r => !ledger.Executions.Contains(r)),
            "Releases are remembered from executions the ledger does not hold.");
        Against("retirement-without-disposition", native.Retirements.Count(r => !ledger.Dispositions.Contains(r)),
            "A source generation was retired by a decision the ledger does not hold.");
        Against("freeze-marker-without-authority", native.Markers.Count(m => !ledger.Authorities.Contains(m)),
            "A series is frozen under an authority transition the ledger does not hold.");

        // ---- what the ledger refers to ----
        Against("import-run-missing-in-state", ledger.CompletedImports.Count(r => !native.ImportRuns.Contains(r)),
            "The ledger audits imports the state store does not hold.");
        Against("retirement-missing-in-state", ledger.AppliedRetirements.Count(d => !native.Retirements.Contains(d)),
            "The ledger records a generation retirement the state store does not hold.");
        Against("intent-without-protection", ledger.Intents.Count(i => i.State != IntentOutcome.NotSubmittedState &&
                i.Recovered != "not-happened" && !ledger.Held.Contains((i.ExecutionId, i.EntryId))),
            "Submissions that may have happened have neither a reservation nor a proper claim.");

        // ---- what cannot be told ----
        var events = native.Events.Where(e => e.LedgerId == ledgerId && !Sighting(e)).Select(e => (e.ExecutionId, e.EntryId)).ToHashSet();
        Gap("handoff-not-projected", ledger.Intents.Count(i => i.State == IntentOutcome.HandedOffState && i.Projectable &&
            !events.Contains((i.ExecutionId, i.EntryId))), "Confirmed submissions have no event in the state store.");
        var sighted = mine.Where(Sighting).Select(e => (e.ExecutionId, e.EntryId)).ToHashSet();
        Gap("discovery-not-projected", ledger.Observations.Count(o => !sighted.Contains(o)),
            "Discoveries of the ledger have no event in the state store.");
        Gap("import-run-without-audit", native.ImportRuns.Count(r => !ledger.AuditedImports.Contains(r)),
            "Imports of the state store are not audited in the ledger.");

        // An import alone says the stores saw one import, not that they stayed together.
        var positive = mine.Count(e => Sighting(e) ? observations.Contains((e.ExecutionId, e.EntryId))
            : intents.ContainsKey((e.ExecutionId, e.EntryId))) + native.Receipts.Count(ledger.Executions.Contains);
        if (positive == 0 && (ledger.Used || native.Used))
            gaps.Add(new("no-submission-evidence-shared", 1,
                "No event or remembered release of the state store leads back to an execution of the ledger."));

        var verdict = !ledger.Used && !native.Used ? PairingReport.Unused
            : contradictions.Count > 0 ? PairingReport.Inconsistent
            : gaps.Count > 0 ? PairingReport.Insufficient : PairingReport.Verified;
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal)
        {
            ["ledgerExecutions"] = ledger.Executions.Count,
            ["ledgerIntents"] = ledger.Intents.Count,
            ["ledgerHeldEntries"] = ledger.Held.Count,
            ["ledgerObservations"] = ledger.Observations.Count,
            ["ledgerImports"] = ledger.AuditedImports.Count,
            ["stateSeries"] = native.Series,
            ["stateEvents"] = native.Events.Count,
            ["stateRememberedExecutions"] = native.Receipts.Count,
            ["stateImports"] = native.ImportRuns.Count,
            ["sharedReferences"] = positive
        };
        var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            verdict, ledgerId, contradictions, gaps, counts, ledger.LastIntent, ledger.LastObservation
        }))));
        return new(verdict, [.. contradictions], [.. gaps], counts, revision);
    }
}
