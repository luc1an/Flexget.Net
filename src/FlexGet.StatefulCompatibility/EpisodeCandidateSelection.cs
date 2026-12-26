using FlexGet.Quality;

namespace FlexGet.StatefulCompatibility
{
    /// <summary>
    /// Read-only candidate grouping after episode history inspection. No task acceptance is emitted.
    /// A positive branch result is only a potential selection; full series tracking remains required.
    /// </summary>
    public static class EpisodeCandidateSelection
    {
        public static EpisodeCandidateSelectionReport Inspect(
            IReadOnlyList<EpisodeDecisionCandidate>? candidates,
            IReadOnlyList<EpisodeHistoryRecord>? history,
            bool complete, bool upgrade, bool propers,
            int maxRecords = 1024, CancellationToken cancellation = default)
        {
            var batch = EpisodeDecisionBatch.Evaluate(candidates, history, complete,
                upgrade, propers, maxRecords, cancellation);
            if (batch.Status != EpisodeDecisionBatchStatus.Inspected)
                return new(batch.Status, []);
            var rows = candidates!;
            var output = new EpisodeCandidateSelectionItem[rows.Count];
            for (var i = 0; i < rows.Count; i++)
                output[i] = new(i + 1, batch.Items[i].DownloadedBranch,
                    EpisodeCandidateSelectionStatus.Blocked);
            // Group only canonical, single-episode identities. Unknown identities never compete.
            foreach (var group in rows.Select((candidate, index) => (candidate, index))
                .Where(pair => pair.candidate.Parsed is { IdType: "ep" or "sequence", SeasonPack: false, Episodes: 1 } &&
                    pair.candidate.Parsed.Identifiers.Count == 1)
                .GroupBy(pair => (pair.candidate.Parsed.Name, pair.candidate.Parsed.IdType, pair.candidate.Parsed.Identifiers[0])))
            {
                if (cancellation.IsCancellationRequested)
                    return new(EpisodeDecisionBatchStatus.Cancelled, []);
                var eligible = group.Where(pair => batch.Items[pair.index].DownloadedBranch is
                    EpisodeDownloadedStatus.AcceptProper or EpisodeDownloadedStatus.AcceptUpgrade).ToArray();
                if (eligible.Length == 0) continue;
                // Prefer quality, then proper count, then stable captured-input order.
                var ordered = eligible.OrderByDescending(pair => pair.candidate.Quality)
                    .ThenByDescending(pair => pair.candidate.ProperCount)
                    .ThenBy(pair => pair.index).ToArray();
                var winner = ordered[0].index;
                output[winner] = output[winner] with { Selection = EpisodeCandidateSelectionStatus.ProvisionalWinner };
                foreach (var pair in ordered.Skip(1))
                    output[pair.index] = output[pair.index] with { Selection = EpisodeCandidateSelectionStatus.CompetingCandidate };
            }
            return new(EpisodeDecisionBatchStatus.Inspected, Array.AsReadOnly(output));
        }
    }

    public enum EpisodeCandidateSelectionStatus { Blocked, ProvisionalWinner, CompetingCandidate }
    public sealed record EpisodeCandidateSelectionItem(int Ordinal, EpisodeDownloadedStatus DownloadedBranch,
        EpisodeCandidateSelectionStatus Selection);
    public sealed record EpisodeCandidateSelectionReport(EpisodeDecisionBatchStatus Status,
        IReadOnlyList<EpisodeCandidateSelectionItem> Items);
}
