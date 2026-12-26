using FlexGet.Quality;

namespace FlexGet.StatefulCompatibility
{
    /// <summary>
    /// Narrow selected-method projection of FlexGet 3.22.6 process_series downloaded branch.
    /// Requires already-scoped, complete episode history and a single candidate. It does not
    /// evaluate episode tracking, targets, qualities lists, timeframes, or learning.
    /// </summary>
    public static class EpisodeDownloadedDecision
    {
        public static EpisodeDownloadedResult Evaluate(EpisodeHistoryReport? history, QualityValue? candidateQuality,
            int properCount, bool upgrade, bool propers)
        {
            if (history is null || history.Status != EpisodeHistoryStatus.Inspected ||
                candidateQuality is null || properCount < 0 || history.Identifiers is null ||
                history.Identifiers.Count != 1 || history.Matches is null)
                return new(EpisodeDownloadedStatus.Unsupported);
            // Public reports may be constructed without passing through the inspector.
            if (history.Matches.Any(m => m is null || m.Quality is null ||
                !StateRuleCompiler.Id(m.RecordId) || m.ProperCount < 0))
                return new(EpisodeDownloadedStatus.Unsupported);
            if (history.Matches.Select(m => m.RecordId).Distinct(StringComparer.Ordinal).Count() != history.Matches.Count)
                return new(EpisodeDownloadedStatus.AmbiguousHistory);
            var downloaded = history.Matches.Where(m => m.Downloaded).ToArray();
            // No-history acceptance requires series tracking and is intentionally out of scope.
            if (downloaded.Length == 0) return new(EpisodeDownloadedStatus.TrackingRequired);
            if (downloaded.GroupBy(m => m.Quality).Any(g => g.Count() > 1))
                return new(EpisodeDownloadedStatus.AmbiguousHistory);
            // process_propers accepts a newer proper before removing downloaded qualities.
            var same = downloaded.SingleOrDefault(m => m.Quality.Equals(candidateQuality));
            if (propers && same is not null && properCount > same.ProperCount)
                return new(EpisodeDownloadedStatus.AcceptProper);
            if (same is not null) return new(EpisodeDownloadedStatus.RejectDownloadedQuality);
            if (!upgrade) return new(EpisodeDownloadedStatus.RejectAlreadyDownloaded);
            var best = downloaded.Select(m => m.Quality).Max()!;
            if (candidateQuality.CompareTo(best) < 0)
                return new(EpisodeDownloadedStatus.RejectWorseQuality);
            return new(EpisodeDownloadedStatus.AcceptUpgrade);
        }
    }

    public enum EpisodeDownloadedStatus
    {
        Unsupported, TrackingRequired, AmbiguousHistory, AcceptProper,
        RejectDownloadedQuality, RejectAlreadyDownloaded, RejectWorseQuality, AcceptUpgrade
    }

    public sealed record EpisodeDownloadedResult(EpisodeDownloadedStatus Status);
}
