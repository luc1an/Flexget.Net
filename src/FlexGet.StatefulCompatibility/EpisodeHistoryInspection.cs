using FlexGet.SeriesParsing;

namespace FlexGet.StatefulCompatibility
{
    /// <summary>
    /// Pure episode-history evidence inspection. This is NOT a series acceptance evaluator.
    /// It does not infer begin/latest, season-pack completion, upgrade or learning semantics.
    /// </summary>
    public static class EpisodeHistoryInspection
    {
        /// <param name="repeatedDownloadsAmbiguous">
        /// Whether two downloads of one quality end the inspection. The acceptance evaluator
        /// passes false, because it follows the pinned release order. The narrower downloaded
        /// branch projection does not, and keeps the default.
        /// </param>
        /// <returns>The matching releases keep the order of <paramref name="records"/>.</returns>
        public static EpisodeHistoryReport Inspect(SeriesIdentity? candidate,
            IReadOnlyList<EpisodeHistoryRecord>? records, bool complete, int maxRecords = 1024,
            CancellationToken cancellation = default, bool repeatedDownloadsAmbiguous = true)
        {
            if (cancellation.IsCancellationRequested)
                return new(EpisodeHistoryStatus.Cancelled, [], []);
            if (maxRecords is < 0 or > 4096 || records is null || records.Count > maxRecords)
                return new(EpisodeHistoryStatus.InvalidInput, [], []);
            if (!complete)
                return new(EpisodeHistoryStatus.MissingHistory, [], []);
            if (candidate is null || candidate.IdType is not ("ep" or "sequence") || candidate.SeasonPack ||
                candidate.Episodes != 1 || candidate.Season is null || candidate.Episode is null ||
                candidate.Identifiers.Count != 1)
                return new(EpisodeHistoryStatus.UnsupportedIdentity, [], []);
            var key = candidate.Identifiers[0];
            var matched = new List<EpisodeHistoryRecord>();
            foreach (var record in records)
            {
                if (cancellation.IsCancellationRequested)
                    return new(EpisodeHistoryStatus.Cancelled, [], []);
                if (record is null || record.Quality is null || record.Identifier is null || record.RecordId is null ||
                    !StateRuleCompiler.Id(record.RecordId) || record.ProperCount < 0 ||
                    record.Identifier.Length is < 1 or > 64 || !(candidate.IdType == "sequence" ? SequenceIdentifier.IsCanonical(record.Identifier) : ValidEpisodeIdentifier(record.Identifier)))
                    return new(EpisodeHistoryStatus.InvalidInput, [], []);
                if (record.Identifier == key) matched.Add(record);
            }
            if (records.Select(r => r.RecordId).Distinct(StringComparer.Ordinal).Count() != records.Count)
                return new(EpisodeHistoryStatus.AmbiguousHistory, [], []);
            if (repeatedDownloadsAmbiguous && matched.Where(r => r.Downloaded)
                .GroupBy(r => r.Quality).Any(g => g.Count() > 1))
                return new(EpisodeHistoryStatus.AmbiguousHistory, [], []);
            return new(EpisodeHistoryStatus.Inspected, [key],
                matched.Select(r => new EpisodeHistoryMatch(r.RecordId, r.Downloaded, r.ProperCount, r.Quality)).ToArray());
        }

        internal static bool ValidEpisodeIdentifier(string identifier)
        {
            // Canonical single-episode identifier; do not normalize arbitrary history keys.
            if (identifier.Length < 6 || identifier[0] != 'S') return false;
            var e = identifier.IndexOf('E', 1);
            if (e < 2 || e == identifier.Length - 1) return false;
            return identifier.AsSpan(1, e - 1).IndexOfAnyExceptInRange('0', '9') < 0 &&
                identifier.AsSpan(e + 1).IndexOfAnyExceptInRange('0', '9') < 0;
        }
    }

    public enum EpisodeHistoryStatus
    {
        Inspected, MissingHistory, UnsupportedIdentity, AmbiguousHistory, InvalidInput, Cancelled
    }

    public sealed record EpisodeHistoryRecord(string RecordId, string Identifier,
        FlexGet.Quality.QualityValue Quality, int ProperCount, bool Downloaded);

    public sealed record EpisodeHistoryMatch(string RecordId, bool Downloaded, int ProperCount,
        FlexGet.Quality.QualityValue Quality);

    public sealed record EpisodeHistoryReport(EpisodeHistoryStatus Status,
        IReadOnlyList<string> Identifiers, IReadOnlyList<EpisodeHistoryMatch> Matches);
}
