using FlexGet.Core.Execution;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
using System.Globalization;

namespace FlexGet.StatefulCompatibility
{
    public sealed record EpisodeAcceptanceOptions(bool Upgrade = false, bool Propers = true);

    /// <summary>
    /// Complete history of ONE series, including non-downloaded releases. Never production state.
    /// <para>
    /// The releases of one episode are in the order the source holds them. It matters when one
    /// quality was downloaded more than once: the last such release gives the proper count a
    /// candidate has to exceed.
    /// </para>
    /// </summary>
    public sealed class EpisodeAcceptanceSnapshot(string seriesName, bool complete, bool beginAbsent,
        bool seasonPacksAbsent, IEnumerable<EpisodeHistoryRecord> releases, string? beginIdentifier = null, string identification = "ep")
    {
        public string Identification { get; } = identification;
        public string SeriesName { get; } = seriesName;
        public bool Complete { get; } = complete;
        public bool BeginAbsent { get; } = beginAbsent;
        public string? BeginIdentifier { get; } = beginIdentifier;
        public bool SeasonPacksAbsent { get; } = seasonPacksAbsent;
        public IReadOnlyList<EpisodeHistoryRecord> Releases { get; } = Array.AsReadOnly(releases.Take(4097).ToArray());

        /// <summary>
        /// Releases held beside the history, with no position among its releases: what the
        /// application itself handed to a download client.
        /// </summary>
        public IReadOnlyList<EpisodeHistoryRecord> Handoffs { get; private init; } = [];

        /// <summary>Episodes for which a handoff may exist that cannot be established.</summary>
        public IReadOnlySet<string> Unestablished { get; private init; } = new HashSet<string>();

        /// <summary>The source was read and has no such series: an empty history, not an unread one.</summary>
        public bool Unlisted { get; init; }

        /// <summary>
        /// For an unlisted series, the latest season handed off before this evaluation's own
        /// execution; null when none was.
        /// </summary>
        public int? HandedSeason { get; private init; }

        public EpisodeAcceptanceSnapshot With(IEnumerable<EpisodeHistoryRecord> handoffs, IEnumerable<string> unestablished,
            int? handedSeason = null) =>
            new(SeriesName, Complete, BeginAbsent, SeasonPacksAbsent, Releases, BeginIdentifier, Identification)
            {
                Handoffs = Array.AsReadOnly(handoffs.ToArray()), Unestablished = unestablished.ToHashSet(StringComparer.Ordinal),
                Unlisted = Unlisted, HandedSeason = handedSeason
            };

        public EpisodeAcceptanceSnapshot WithBegin(string begin) =>
            new(SeriesName, Complete, false, SeasonPacksAbsent, Releases, begin, Identification)
            { Handoffs = Handoffs, Unestablished = Unestablished, Unlisted = Unlisted, HandedSeason = HandedSeason };

        public override string ToString() => nameof(EpisodeAcceptanceSnapshot);
    }

    public sealed record EpisodeAcceptanceItem(string Id, EntryState Decision, StateReason Reason);
    public sealed record EpisodeAcceptanceResult(StateStatus Status, IReadOnlyList<EpisodeAcceptanceItem> Items);

    /// <summary>
    /// Pinned process_series/process_propers projection, in supplied filter-entry order.
    /// Exactly one episode per evaluation. Evidence inspection remains a separate operation.
    /// </summary>
    public static class EpisodeAcceptanceEvaluator
    {
        public static EpisodeAcceptanceResult Evaluate(IReadOnlyList<EpisodeDecisionCandidate>? candidates,
            EpisodeAcceptanceSnapshot? snapshot, EpisodeAcceptanceOptions? options,
            int maxRecords = 1024, CancellationToken cancellation = default)
        {
            EpisodeAcceptanceResult Fail(StateStatus status) => new(status, []);
            if (cancellation.IsCancellationRequested) return Fail(StateStatus.Cancelled);
            if (candidates is null || snapshot is null || options is null || maxRecords is < 0 or > 4096 ||
                candidates.Count is < 1 or > 256 || candidates.Any(c => c is null || c.Parsed is null || c.Quality is null ||
                    !StateRuleCompiler.Id(c.Id) || c.ProperCount is < 0 or > 100) ||
                candidates.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != candidates.Count)
                return Fail(StateStatus.InvalidInput);
            if (snapshot.Releases.Count > maxRecords) return Fail(StateStatus.LimitExceeded);
            if (!snapshot.Complete) return Fail(StateStatus.MissingState);
            bool sequence = snapshot.Identification == "sequence";
            if (snapshot.Identification is not ("ep" or "sequence") ||
                (!snapshot.BeginAbsent && !ValidBegin(snapshot)) ||
                (snapshot.BeginAbsent && snapshot.BeginIdentifier is not null) || !snapshot.SeasonPacksAbsent || string.IsNullOrEmpty(snapshot.SeriesName) ||
                snapshot.SeriesName.Length > 128 || snapshot.SeriesName.Any(c => c > 127 || char.IsControl(c)))
                return Fail(StateStatus.Unsupported);
            var first = candidates[0].Parsed;
            if (candidates.Any(c => c.Parsed.Name != snapshot.SeriesName || c.Parsed.Special ||
                c.Parsed.IdType != snapshot.Identification || c.Parsed.SeasonPack || c.Parsed.Episodes != 1 ||
                c.Parsed.Identifiers.Count != 1 || c.Parsed.Identifiers[0] != first.Identifiers[0]))
                return Fail(StateStatus.Unsupported);
            // Several downloads of one quality are ordinary history, not a contradiction.
            var inspected = EpisodeHistoryInspection.Inspect(first, snapshot.Releases, true, maxRecords, cancellation,
                repeatedDownloadsAmbiguous: false);
            if (inspected.Status != EpisodeHistoryStatus.Inspected)
                return Fail(inspected.Status switch
                {
                    EpisodeHistoryStatus.Cancelled => StateStatus.Cancelled,
                    EpisodeHistoryStatus.AmbiguousHistory => StateStatus.AmbiguousState,
                    EpisodeHistoryStatus.UnsupportedIdentity => StateStatus.Unsupported,
                    _ => StateStatus.InvalidInput
                });
            var legacy = inspected.Matches.Where(r => r.Downloaded).ToArray();
            var handed = snapshot.Handoffs.Where(r => r.Identifier == first.Identifiers[0]).ToArray();
            var downloaded = legacy.Select(r => r.Quality).Concat(handed.Select(r => r.Quality)).ToArray();
            // Complete ep-only history is enough to establish the latest entity's type
            // and presence. The selected tracking branch does not compare its number
            // to the candidate: absent explicit begin, its temporary bound is S01E01.
            if (!sequence && snapshot.Releases.Any(r => !TryCanonicalEpisode(r.Identifier, out _, out _)))
                return Fail(StateStatus.Unsupported);
            var states = candidates.Select(c => new EpisodeAcceptanceItem(c.Id, EntryState.Undecided, StateReason.None)).ToArray();
            // process_series checks explicit begin before quality/proper/download branches (712–717).
            if (snapshot.BeginIdentifier is { } begin && IsBefore(first, begin))
                return new(StateStatus.Completed, states.Select(s => s with { Decision = EntryState.Rejected, Reason = StateReason.BeforeBegin }).ToArray());
            // Whether this episode was handed off is not known, so nothing is decided about it.
            if (snapshot.Unestablished.Contains(first.Identifiers[0]))
                return new(StateStatus.Completed, Array.AsReadOnly(states));
            var remaining = new List<int>();
            var bestPropers = candidates.Select((c, i) => (c, i)).GroupBy(p => p.c.Quality)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.c.ProperCount).First().i);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (cancellation.IsCancellationRequested) return Fail(StateStatus.Cancelled);
                if (candidates[i].ProperCount < candidates[bestPropers[candidates[i].Quality]].ProperCount)
                    states[i] = states[i] with { Decision = EntryState.Rejected, Reason = StateReason.Nuked };
                else remaining.Add(i);
            }
            // process_propers maps each downloaded quality to one proper count, and the last
            // release of that quality overwrites the earlier ones. That is not the highest one
            // when an original was downloaded after its proper. A handoff has no position
            // among the history releases, so a proper has to exceed both the count the history
            // gives and every handed-off count: no order between the two is needed.
            if (options.Propers)
                foreach (var i in bestPropers.Values)
                {
                    int? held = legacy.LastOrDefault(r => r.Quality.Equals(candidates[i].Quality))?.ProperCount;
                    foreach (var release in handed.Where(r => r.Quality.Equals(candidates[i].Quality)))
                        held = Math.Max(held ?? release.ProperCount, release.ProperCount);
                    if (held is not null && candidates[i].ProperCount > held)
                    { states[i] = states[i] with { Decision = EntryState.Accepted, Reason = StateReason.Proper }; remaining.Remove(i); }
                }
            foreach (var i in remaining.ToArray())
                if (downloaded.Any(quality => quality.Equals(candidates[i].Quality)))
                { Reject(i, StateReason.QualityDownloaded); }
            if (downloaded.Length > 0)
            {
                if (options.Upgrade)
                {
                    var best = downloaded.Max()!;
                    foreach (var i in remaining.ToArray())
                        if (candidates[i].Quality.CompareTo(best) < 0) Reject(i, StateReason.WorseQuality);
                    if (remaining.Count > 0) states[remaining[0]] = states[remaining[0]] with { Decision = EntryState.Accepted, Reason = StateReason.Upgrade };
                }
                else foreach (var i in remaining.ToArray()) Reject(i, StateReason.AlreadyDownloaded);
            }
            else if (remaining.Count > 0)
            {
                if ((snapshot.Releases.Any(r => r.Downloaded) || snapshot.Handoffs.Count > 0) &&
                    IsBefore(first, sequence ? "1" : "S01E01"))
                    foreach (var i in remaining.ToArray()) Reject(i, StateReason.TrackingBeforeDefaultBegin);
                else states[remaining[0]] = states[remaining[0]] with { Decision = EntryState.Accepted, Reason = StateReason.FirstMatch };
            }
            if (cancellation.IsCancellationRequested) return Fail(StateStatus.Cancelled);
            return new(StateStatus.Completed, Array.AsReadOnly(states));

            void Reject(int i, StateReason reason)
            { states[i] = states[i] with { Decision = EntryState.Rejected, Reason = reason }; remaining.Remove(i); }
        }

        internal static bool ValidBegin(EpisodeAcceptanceSnapshot snapshot) =>
            snapshot.Identification == "sequence" ? SequenceIdentifier.IsCanonical(snapshot.BeginIdentifier, begin: true)
                : TryCanonicalEpisode(snapshot.BeginIdentifier!, out _, out _);

        public static bool IsBefore(SeriesIdentity candidate, string begin)
        {
            if (candidate.IdType == "sequence")
                return candidate.Sequence < SequenceIdentifier.Number(begin);
            return candidate.IdType == "ep" && TryCanonicalEpisode(begin, out var season, out var number) &&
                (candidate.Season < season || candidate.Season == season && candidate.Episode < number);
        }

        internal static bool TryCanonicalEpisode(string identifier, out int season, out int episode)
        {
            season = episode = 0;
            if (identifier is null || identifier.Length is < 6 or > 24 || identifier[0] != 'S') return false;
            int marker = identifier.IndexOf('E', 1);
            return marker > 1 && int.TryParse(identifier.AsSpan(1, marker - 1), NumberStyles.None, CultureInfo.InvariantCulture, out season) &&
                int.TryParse(identifier.AsSpan(marker + 1), NumberStyles.None, CultureInfo.InvariantCulture, out episode) &&
                identifier == string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{episode:00}");
        }
    }
}
