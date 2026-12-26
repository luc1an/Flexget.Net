using FlexGet.StatefulCompatibility;

namespace FlexGet.DecisionPreview
{
    /// <summary>
    /// Separate, read-only diagnostic projection. This never authorizes a task decision,
    /// modifies the normal preview pipeline, or enables the unsupported full series plugin.
    /// </summary>
    public static class EpisodeHistoryPreview
    {
        public static EpisodeHistoryPreviewReport Inspect(
            IReadOnlyList<EpisodeDecisionCandidate>? candidates,
            IReadOnlyList<EpisodeHistoryRecord>? records,
            bool complete, bool upgrade, bool propers,
            int maxRecords = 1024, CancellationToken cancellation = default)
        {
            var result = EpisodeDecisionBatch.Evaluate(candidates, records, complete,
                upgrade, propers, maxRecords, cancellation);
            // Do not leak caller-provided candidate or record identifiers.
            return new(result.Status,
                result.Items.Select((item, index) => new EpisodeHistoryPreviewItem(
                    "E" + (index + 1), item.DownloadedBranch, item.HistoryStatus,
                    false)).ToArray());
        }
    }

    public sealed record EpisodeHistoryPreviewItem(string EntryId,
        EpisodeDownloadedStatus DownloadedBranch,
        EpisodeHistoryStatus HistoryStatus, bool FinalTaskDecision);

    public sealed record EpisodeHistoryPreviewReport(EpisodeDecisionBatchStatus Status,
        IReadOnlyList<EpisodeHistoryPreviewItem> Entries);
}
