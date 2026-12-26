using FlexGet.Quality;

namespace FlexGet.Api.Simulation
{
    /// <summary>
    /// The presentation order of the release candidates in a simulation report or in an
    /// execution preview. A mode never changes a candidate identity, an eligibility
    /// decision, a reason or a provenance trail: it only decides the sequence of the
    /// entries. The candidate identifier stays the 1-based source position.
    /// </summary>
    public static class CandidateOrdering
    {
        /// <summary>
        /// The order of the Python FlexGet 3.22.6 compatible pipeline: the RSS source
        /// order of the feed items. Upstream keeps the feed document order with the
        /// default <c>all_entries: true</c> setting.
        /// </summary>
        public const string PythonCompatible = "python-compatible";

        /// <summary>
        /// Descending parsed quality, then descending proper count, then the source
        /// position. This is the presentation order of the upstream <c>best_quality</c>
        /// filter, applied to the whole report.
        /// </summary>
        public const string QualityFirst = "quality-first";

        /// <summary>The mode that a request receives when it does not name one.</summary>
        public const string Default = PythonCompatible;

        /// <summary>
        /// The ranking evidence of one candidate. The quality is the value that the
        /// pipeline already parsed; the proper count is the value that the series
        /// parser already produced. Neither is redefined here.
        /// </summary>
        public sealed record Rank(QualityValue? Quality, int ProperCount);

        /// <summary>Whether the value is one of the supported mode identifiers.</summary>
        public static bool IsKnown(string? mode) => mode is PythonCompatible or QualityFirst;

        /// <summary>
        /// Resolves the requested mode. An absent mode is the default; an unknown mode
        /// is a client error and never falls back to a default silently.
        /// </summary>
        public static string Resolve(string? mode) => mode switch
        {
            null or "" => Default,
            PythonCompatible => PythonCompatible,
            QualityFirst => QualityFirst,
            _ => throw new SimulationProblem(400, "ordering-mode-not-supported")
        };

        /// <summary>
        /// Orders the candidates. The input is the source order and the rank evidence
        /// uses the same index. The result contains every candidate exactly once and
        /// never drops a rejected, blocked or unsupported candidate.
        /// </summary>
        public static SimulationEntry[] Order(SimulationEntry[] source, Rank[] ranks, string mode)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(ranks);
            if (source.Length != ranks.Length)
                throw new ArgumentException("The ranking evidence must describe every candidate.", nameof(ranks));
            if (mode == PythonCompatible) return source;
            if (mode != QualityFirst)
                throw new ArgumentException("The ordering mode is not supported.", nameof(mode));
            return source
                .Select((entry, index) => (entry, index))
                // A candidate without a known quality is unranked and listed last, so it
                // stays visible next to the ranked candidates.
                .OrderBy(pair => Ranked(ranks[pair.index]) ? 0 : 1)
                // Only the ranked candidates are compared by quality and by proper count.
                // The unranked candidates keep their relative source order.
                .ThenByDescending(pair => Ranked(ranks[pair.index]) ? ranks[pair.index].Quality : null)
                .ThenByDescending(pair => Ranked(ranks[pair.index]) ? ranks[pair.index].ProperCount : 0)
                // Equal ranking values keep the relative source order.
                .ThenBy(pair => pair.entry.SourceIndex)
                .Select(pair => pair.entry)
                .ToArray();
        }

        /// <summary>Whether the candidate has a quality that carries a known rank.</summary>
        private static bool Ranked(Rank rank) => rank.Quality is { IsKnown: true };
    }
}
