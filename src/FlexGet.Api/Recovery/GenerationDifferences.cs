using FlexGet.Api.Configuration;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery
{
    /// <summary>
    /// What differs between the stored history and the active copy of the library, per series,
    /// for an operator who has to decide about a source generation. Releases are told apart by
    /// what they are, since the ids of another source say nothing. Titles are compared by their
    /// digest and never shown. The lists are samples; every count is of the whole.
    /// </summary>
    internal static class GenerationDifferences
    {
        private const int MaximumSeries = 50;
        private const int MaximumSamples = 10;

        /// <summary>The active copy as one extraction under its lease, or null when it cannot be read.</summary>
        internal static LegacyExtraction? Extract(ImportedSources sources, CancellationToken cancellation)
        {
            try
            {
                using var lease = sources.Acquire();
                if (lease.DatabasePath is null || !File.Exists(lease.DatabasePath)) return null;
                return LegacySeriesExtractor.Extract(lease.DatabasePath, cancellation);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            { return null; }
        }

        internal static object Read(NativeStateStore state, string owner, LegacyExtraction? current, CancellationToken cancellation)
        {
            if (current?.SourceFingerprint is null) return new { comparison = "source-unavailable" };
            if (!LegacySeriesImporter.Trusted(current)) return new { comparison = "source-not-reliable" };
            var found = current.Series.ToLookup(s => s.NormalizedName, StringComparer.Ordinal);
            var stored = state.ListSeries(owner, cancellation);
            var rows = new List<(string Id, object View)>();
            foreach (var series in stored.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                cancellation.ThrowIfCancellationRequested();
                var titles = state.ReleaseTitleDigests(owner, series.Id, cancellation);
                var before = state.ReleaseOccurrences(owner, series.Id, cancellation)
                    .Select(r => new NativeSourceOccurrence(r.SourceReleaseId, r.Identifier, r.Quality, r.ProperCount, r.Downloaded,
                        titles.GetValueOrDefault(r.SourceReleaseId))).ToList();
                var matches = found[series.NormalizedName].ToArray();
                var after = matches.SelectMany(LegacySeriesImporter.Occurrences).ToList();

                static bool Same(NativeSourceOccurrence a, NativeSourceOccurrence b) => a.Identifier == b.Identifier &&
                    a.Quality == b.Quality && a.ProperCount == b.ProperCount &&
                    (a.TitleDigest is null || b.TitleDigest is null || a.TitleDigest == b.TitleDigest);

                int unchanged = 0, renumbered = 0, withdrawn = 0, marked = 0;
                var withdrawnSamples = new List<object>();
                void Flags(NativeSourceOccurrence was, NativeSourceOccurrence now)
                {
                    if (was.Downloaded && !now.Downloaded) { withdrawn++; Sample(withdrawnSamples, was); }
                    if (!was.Downloaded && now.Downloaded) marked++;
                }
                // The same release under the same id first, then the same release under another.
                var byId = after.GroupBy(r => r.SourceReleaseId).ToDictionary(g => g.Key, g => g.First());
                var left = new List<NativeSourceOccurrence>();
                var taken = new HashSet<NativeSourceOccurrence>(ReferenceEqualityComparer.Instance);
                foreach (var was in before)
                    if (byId.TryGetValue(was.SourceReleaseId, out var now) && Same(was, now))
                    { unchanged++; taken.Add(now); Flags(was, now); }
                    else left.Add(was);
                var free = after.Where(r => !taken.Contains(r))
                    .GroupBy(r => (r.Identifier, r.Quality, r.ProperCount)).ToDictionary(g => g.Key, g => g.ToList());
                var missing = new List<NativeSourceOccurrence>();
                foreach (var was in left)
                {
                    var candidates = free.GetValueOrDefault((was.Identifier, was.Quality, was.ProperCount));
                    var index = candidates?.FindIndex(now => Same(was, now)) ?? -1;
                    if (index < 0) { missing.Add(was); continue; }
                    renumbered++;
                    Flags(was, candidates![index]);
                    taken.Add(candidates[index]);
                    candidates.RemoveAt(index);
                }
                var added = after.Where(r => !taken.Contains(r)).ToList();
                var held = before.Select(r => r.SourceReleaseId).ToHashSet();
                var reused = left.Count(was => byId.TryGetValue(was.SourceReleaseId, out var now) && !Same(was, now));

                var aliases = state.SeriesAliases(owner, series.Id, cancellation).Select(a => a.Normalized)
                    .Where(a => a != series.NormalizedName).ToHashSet(StringComparer.Ordinal);
                var present = matches.SelectMany(m => m.Aliases).Select(a => a.Normalized)
                    .Where(a => a != series.NormalizedName).ToHashSet(StringComparer.Ordinal);
                var aliasesRemoved = matches.Length == 0 ? [] : aliases.Except(present).Order(StringComparer.Ordinal).ToArray();
                var aliasesAdded = present.Except(aliases).Order(StringComparer.Ordinal).ToArray();

                if (matches.Length == 1 && missing.Count == 0 && added.Count == 0 && renumbered == 0 && withdrawn == 0 &&
                    marked == 0 && aliasesRemoved.Length == 0 && aliasesAdded.Length == 0) continue;
                rows.Add((series.Id, new
                {
                    id = series.Id, name = series.CanonicalName, inSource = matches.Length, stored = before.Count, inCurrent = after.Count,
                    unchanged, sameReleaseOtherId = renumbered, idReusedForAnother = reused,
                    missing = missing.Count, missingDownloaded = missing.Count(r => r.Downloaded),
                    missingPropers = missing.Count(r => r.ProperCount > 0),
                    added = added.Count, addedDownloaded = added.Count(r => r.Downloaded),
                    addedPropers = added.Count(r => r.ProperCount > 0),
                    addedUnderStoredId = added.Count(r => held.Contains(r.SourceReleaseId)),
                    downloadedWithdrawn = withdrawn, downloadedMarked = marked,
                    missingSamples = Samples(missing), addedSamples = Samples(added), withdrawnSamples,
                    aliasesAdded = aliasesAdded.Take(MaximumSamples), aliasesRemoved = aliasesRemoved.Take(MaximumSamples)
                }));
            }
            var known = stored.Select(s => s.NormalizedName).ToHashSet(StringComparer.Ordinal);
            return new
            {
                comparison = "compared", seriesWithDifferences = rows.Count,
                seriesOnlyInSource = current.Series.Count(s => !known.Contains(s.NormalizedName)),
                series = rows.Take(MaximumSeries).Select(r => r.View).ToArray()
            };
        }

        private static void Sample(List<object> into, NativeSourceOccurrence r)
        {
            if (into.Count < MaximumSamples)
                into.Add(new { sourceId = r.SourceReleaseId, episode = r.Identifier, r.Quality, r.ProperCount, r.Downloaded });
        }

        private static List<object> Samples(List<NativeSourceOccurrence> releases)
        {
            var result = new List<object>();
            // Downloaded releases first: they are what a decision can lose.
            foreach (var release in releases.OrderByDescending(r => r.Downloaded).ThenBy(r => r.SourceReleaseId).Take(MaximumSamples))
                Sample(result, release);
            return result;
        }
    }
}
