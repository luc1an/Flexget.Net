using FlexGet.Core.Execution;
using FlexGet.DecisionPreview;
using FlexGet.OfflinePipeline;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;

namespace FlexGet.Api.Simulation
{
    internal sealed record SqliteAssessment(string Status, string DownloadedQuality, string Upgrade, int? DownloadedCount, bool SourceRejected = false, string? RejectionCode = null);

    /// <summary>Independent SQLite facts about one candidate. No filesystem access.</summary>
    internal static class SqliteEvidence
    {
        internal static SqliteAssessment Inspect(SeriesIdentity? identity, CompiledSeriesRule? rule, EpisodeAcceptanceSnapshot? history,
            bool sourceStable, CancellationToken cancellation)
        {
            if (rule?.Acceptance is null || identity is null) return new("not-evaluated", "unknown", "unknown", null);
            if (history is null) return new("unavailable", "unknown", "unknown", null);
            if (!sourceStable || !history.Complete || history.Identification != identity.IdType) return new("incomplete", "unknown", "unknown", null);
            // The same history rules as the decision below.
            var inspected = EpisodeHistoryInspection.Inspect(identity, history.Releases, true, 4096, cancellation,
                repeatedDownloadsAmbiguous: false);
            if (inspected.Status != EpisodeHistoryStatus.Inspected)
                return new(inspected.Status == EpisodeHistoryStatus.AmbiguousHistory ? "ambiguous" : "unsupported", "unknown", "unknown", null);
            var downloaded = inspected.Matches.Where(r => r.Downloaded).ToArray();
            var relation = downloaded.Length == 0 ? "none" : downloaded.Any(r => r.Quality.CompareTo(identity.Quality) >= 0) ? "equivalent-or-better" : "lower-only";
            var decision = EpisodeAcceptanceEvaluator.Evaluate([new("candidate", identity, identity.Quality, identity.ProperCount)], history, rule.Acceptance, 4096, cancellation);
            string upgrade = "unknown";
            if (decision.Status == StateStatus.Completed)
                upgrade = decision.Items.Single().Reason switch
                {
                    StateReason.Proper => "proper-replacement",
                    StateReason.Upgrade => "allowed",
                    StateReason.QualityDownloaded => "duplicate",
                    StateReason.WorseQuality => "not-improvement",
                    StateReason.AlreadyDownloaded => "disabled",
                    StateReason.BeforeBegin or StateReason.TrackingBeforeDefaultBegin => "before-begin",
                    _ => downloaded.Length == 0 ? "not-needed" : "unknown"
                };
            var item = decision.Status == StateStatus.Completed ? decision.Items.Single() : null;
            return new("complete", relation, upgrade, downloaded.Length, item?.Decision == EntryState.Rejected, item is null ? null : "Episode" + item.Reason);
        }
    }
}
