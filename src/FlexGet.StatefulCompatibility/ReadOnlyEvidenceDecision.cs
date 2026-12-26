using FlexGet.Core.Execution;

namespace FlexGet.StatefulCompatibility
{
    /// <summary>Reconciles verified offline evidence, never gathers it or performs effects.</summary>
    public static class ReadOnlyEvidenceDecision
    {
        public static EntryState Decide(bool sqliteComplete, bool knownStagesComplete, bool otherRulesBlocked,
            bool verifiedSourceRejection, bool potentialAcceptance, bool filesystemConfigured, bool filesystemVerified)
        {
            if (!sqliteComplete || !knownStagesComplete || otherRulesBlocked) return EntryState.Undecided;
            // exists_series only rejects accepted entries; it cannot rescue a verified rejection.
            if (verifiedSourceRejection) return EntryState.Rejected;
            if (potentialAcceptance && (!filesystemConfigured || filesystemVerified)) return EntryState.Accepted;
            return EntryState.Undecided;
        }
    }
}
