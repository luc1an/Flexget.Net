using FlexGet.Quality;
using FlexGet.SeriesParsing;

namespace FlexGet.StatefulCompatibility
{
    /// <summary>
    /// Pure, bounded episode-history decision projection for already-scoped single-episode candidates.
    /// It does not resolve series configuration, tracking, file existence or production state.
    /// </summary>
    public static class EpisodeDecisionBatch
    {
        public static EpisodeDecisionBatchResult Evaluate(
            IReadOnlyList<EpisodeDecisionCandidate>? candidates,
            IReadOnlyList<EpisodeHistoryRecord>? records,
            bool complete, bool upgrade, bool propers, int maxRecords = 1024,
            CancellationToken cancellation = default)
        {
            if (cancellation.IsCancellationRequested)
                return new(EpisodeDecisionBatchStatus.Cancelled, []);
            if (candidates is null || records is null || candidates.Count is < 1 or > 256 ||
                maxRecords is < 0 or > 4096 || records.Count > maxRecords ||
                candidates.Any(c => c is null || c.Parsed is null || c.Quality is null ||
                    c.ProperCount < 0 || string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 64) ||
                candidates.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != candidates.Count)
                return new(EpisodeDecisionBatchStatus.InvalidInput, []);
            if (!complete)
                return new(EpisodeDecisionBatchStatus.MissingHistory, []);

            var output = new List<EpisodeDecisionItem>(candidates.Count);
            foreach (var candidate in candidates)
            {
                if (cancellation.IsCancellationRequested)
                    return new(EpisodeDecisionBatchStatus.Cancelled, []);
                var inspection = EpisodeHistoryInspection.Inspect(candidate.Parsed, records, complete,
                    maxRecords, cancellation);
                if (inspection.Status == EpisodeHistoryStatus.Cancelled)
                    return new(EpisodeDecisionBatchStatus.Cancelled, []);
                if (inspection.Status != EpisodeHistoryStatus.Inspected)
                {
                    output.Add(new(candidate.Id, EpisodeDownloadedStatus.Unsupported, inspection.Status));
                    continue;
                }
                var decision = EpisodeDownloadedDecision.Evaluate(inspection, candidate.Quality,
                    candidate.ProperCount, upgrade, propers);
                output.Add(new(candidate.Id, decision.Status, inspection.Status));
            }
            // A candidate's downloaded-branch result does not settle selection among
            // competing candidates. Never expose Accept* as a final batch acceptance.
            return new(EpisodeDecisionBatchStatus.Inspected, output.AsReadOnly());
        }
    }

    public sealed record EpisodeDecisionCandidate(string Id, SeriesIdentity Parsed,
        QualityValue Quality, int ProperCount);

    public enum EpisodeDecisionBatchStatus { Inspected, MissingHistory, InvalidInput, Cancelled }

    public sealed record EpisodeDecisionItem(string Id, EpisodeDownloadedStatus DownloadedBranch,
        EpisodeHistoryStatus HistoryStatus);

    public sealed record EpisodeDecisionBatchResult(EpisodeDecisionBatchStatus Status,
        IReadOnlyList<EpisodeDecisionItem> Items);
}
