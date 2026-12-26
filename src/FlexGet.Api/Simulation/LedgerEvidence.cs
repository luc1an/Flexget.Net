using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Execution;
using FlexGet.DecisionPreview;
using FlexGet.StatefulCompatibility;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Simulation
{
    /// <summary>
    /// What this application itself did, put beside the imported history for one evaluation.
    /// Nothing of the imported history is changed, and no history release is made up: confirmed
    /// handoffs are held releases of their own, with no position among the imported ones.
    /// </summary>
    internal static class LedgerEvidence
    {
        private const int HandoffLimit = 100_000;

        /// <summary>
        /// The episodes manual submissions were classified as, when the submission was or may have
        /// been made (production maintenance M4). A manual classification is never verified release
        /// evidence, so it is never history either: it only makes the episode's acquisition
        /// unestablished, which leaves the episode undecided for automatic submission. A definitely
        /// failed manual submission is not one: that episode stays eligible.
        /// </summary>
        public static IReadOnlyList<(string Series, string Episode)> ManualEpisodes(IEnumerable<ExecutionRecord> receipts) =>
            [.. receipts.Where(r => r.Origin == "manual").SelectMany(r => r.Entries)
                .Where(e => e.Manual is { Series.Length: > 0, Season: { } , Episode: { } } or { Series.Length: > 0, SequenceNumber: { } } &&
                    e.Status is "submitted" or "already-present" or "acquiring" or "submitting" or "reconciliation-required")
                .Select(e => (e.Manual!.Series!, e.Manual.SequenceNumber ?? $"S{e.Manual.Season!.Value:00}E{e.Manual.Episode!.Value:00}"))
                .Distinct()];

        /// <summary>The histories of the plan with the confirmed handoffs of each series.</summary>
        /// <param name="execution">The execution being evaluated, whose own handoffs move no baseline.</param>
        /// <param name="manual">Episodes manual submissions were classified as (<see cref="ManualEpisodes"/>).</param>
        public static SyntheticState WithHandoffs(SyntheticState state, IReadOnlyList<ConfirmedHandoff> handoffs,
            LegacySeriesIdentities.Resolution identities, string? execution = null, IReadOnlyList<(string Series, string Episode)>? manual = null)
        {
            var histories = state.SeriesHistories.ToList();
            if (state.EpisodeAcceptance is { } single) histories.Add(single);
            if (handoffs.Count == 0 && (manual is null || manual.Count == 0) || histories.Count == 0) return state;

            string Canonical(string name) => identities.Rows.GetValueOrDefault(name)?.CanonicalName ?? name;
            var held = histories.ToDictionary(h => h.SeriesName, _ => new List<EpisodeHistoryRecord>(), StringComparer.Ordinal);
            var unknown = histories.ToDictionary(h => h.SeriesName, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
            var seasons = new Dictionary<string, int>(StringComparer.Ordinal);
            // Evidence numbered in another way than the history: neither can be read as the other.
            var mixed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var handoff in handoffs)
            {
                var recorded = handoff.CanonicalSeries ?? handoff.ConfiguredSeries;
                if (recorded is null) continue;
                var names = new[] { handoff.ConfiguredSeries, handoff.CanonicalSeries }.OfType<string>().ToArray();
                var exact = histories.Where(h => string.Equals(Canonical(h.SeriesName), recorded, StringComparison.OrdinalIgnoreCase)).ToArray();
                var near = histories.Where(h => names.Any(name => string.Equals(name, h.SeriesName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, Canonical(h.SeriesName), StringComparison.OrdinalIgnoreCase))).ToArray();
                var quality = handoff.Quality is null ? null : LegacyHistory.StoredQuality(handoff.Quality);
                foreach (var history in exact.Concat(near).Where(h => AcquisitionIdentity.Contradicts(h.Identification, handoff.Episode)))
                    mixed.Add(history.SeriesName);
                // Several configured names of one library series are that series. A history that
                // shares a name without being it makes the identity ambiguous.
                if (exact.Length > 0 && near.All(exact.Contains) && quality is not null &&
                    handoff.ProperCount is { } proper && handoff.TitleDigest is not null)
                    foreach (var history in exact)
                    {
                        held[history.SeriesName].Add(new("L" + handoff.Sequence, handoff.Episode, quality, proper, true));
                        if (history.Unlisted && (execution is null || handoff.Execution != execution) && Season(handoff.Episode) is { } season)
                            seasons[history.SeriesName] = Math.Max(season, seasons.GetValueOrDefault(history.SeriesName));
                    }
                else
                    // It may be a download of this episode, and what it is cannot be told.
                    foreach (var history in exact.Concat(near).Distinct())
                        unknown[history.SeriesName].Add(handoff.Episode);
            }

            foreach (var (series, episode) in manual ?? [])
                foreach (var history in histories.Where(h => string.Equals(series, h.SeriesName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(series, Canonical(h.SeriesName), StringComparison.OrdinalIgnoreCase)))
                {
                    unknown[history.SeriesName].Add(episode);
                    if (AcquisitionIdentity.Contradicts(history.Identification, episode)) mixed.Add(history.SeriesName);
                }

            EpisodeAcceptanceSnapshot Apply(EpisodeAcceptanceSnapshot h)
            {
                if (held[h.SeriesName].Count == 0 && unknown[h.SeriesName].Count == 0) return h;
                if (mixed.Contains(h.SeriesName)) return new(h.SeriesName, false, true, true, [], identification: h.Identification);
                return h.With(handoffs: held[h.SeriesName], unestablished: unknown[h.SeriesName],
                    handedSeason: seasons.TryGetValue(h.SeriesName, out var season) ? season : null);
            }

            return new(state.Version, state.Complete, state.Seen, state.Failures, state.Existing, state.Releases, state.Episodes,
                state.EpisodeAcceptance is null ? null : Apply(state.EpisodeAcceptance), state.SeriesHistories.Select(Apply));
        }

        private static int? Season(string episode) => episode.StartsWith('S') && episode.IndexOf('E') is > 1 and var marker &&
            int.TryParse(episode.AsSpan(1, marker - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var season)
            ? season : null;

        /// <summary>The handoffs to the Transmission endpoint of this task, or none when it has none.</summary>
        public static IReadOnlyList<ConfirmedHandoff> Handoffs(IExecutionEvidence ledger, IConfiguration configuration,
            ConfigurationValue task, string owner)
        {
            string endpoint;
            try
            {
                if (!task.Mapping.ContainsKey("transmission")) return [];
                endpoint = ledger.Identity(TransmissionSettings.ReadCandidate(configuration, task).Settings.Endpoint.GetLeftPart(UriPartial.Authority));
            }
            // Without a usable endpoint nothing can be submitted, so there is nothing to add.
            catch (Exception e) when (e is ExecutionProblem or IOException or UnauthorizedAccessException) { return []; }
            var handoffs = ledger.ConfirmedHandoffs(owner, endpoint, HandoffLimit + 1);
            // A part of the evidence is never read as all of it.
            if (handoffs.Count > HandoffLimit) throw new SimulationProblem(422, "confirmed-handoff-limit");
            return handoffs;
        }

        /// <summary>
        /// What identifies one release for a remembered content rejection: the title and the
        /// original address, as pinned FlexGet remembers it.
        /// </summary>
        public static string ReleaseKey(IExecutionEvidence ledger, FlexGet.Rss.RssEntry entry) => ReleaseKey(ledger, entry.Title,
            entry.Fields.TryGetValue("original_url", out var original) ? original.Text ?? entry.Url : entry.Url);

        public static string ReleaseKey(IExecutionEvidence ledger, string title, string url) =>
            ledger.Identity("content-rejection:" + title.Length + ":" + title + url);

        /// <summary>The digest of the expanded task. Any change of it forgets the task's rejections.</summary>
        public static string ConfigurationDigest(ConfigurationValue task)
        {
            var text = new StringBuilder();
            Write(task);
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

            void Write(ConfigurationValue value)
            {
                text.Append((int)value.Kind).Append(':');
                Scalar(value.StringValue);
                Scalar(value.IntegerValue?.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Scalar(value.FloatValue?.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                Scalar(value.BooleanValue?.ToString());
                text.Append('{');
                foreach (var pair in value.Mapping.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                { Scalar(pair.Key); Write(pair.Value); }
                text.Append('}').Append('[');
                foreach (var item in value.Items) Write(item);
                text.Append(']');
            }

            // Length prefixed, so no value can read as another structure.
            void Scalar(string? value) => text.Append(value?.Length ?? -1).Append(';').Append(value);
        }
    }
}
