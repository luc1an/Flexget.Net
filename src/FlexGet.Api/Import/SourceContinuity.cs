using FlexGet.Api.State;

namespace FlexGet.Api.Import
{
    /// <summary>
    /// What one source says about the releases already stored for an owner. It is pure: it
    /// writes nothing and decides nothing about a series' history.
    /// <para>
    /// Release ids are only comparable within one database, and nothing in a database names it.
    /// The stored releases are therefore the only evidence that a source is a later state of
    /// the one they came from.
    /// </para>
    /// </summary>
    internal sealed class SourceContinuity
    {
        internal const string ReusedReleaseId = "source-release-id-reused";
        internal const string ReplacedSource = "source-replaced";

        private readonly ILookup<long, NativeStoredRelease> stored;

        internal SourceContinuity(IReadOnlyList<NativeStoredRelease> releases)
        {
            stored = releases.ToLookup(release => release.SourceReleaseId);
            SeriesWithReleases = releases.Select(release => release.SeriesId).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>The native series that hold stored releases.</summary>
        internal IReadOnlySet<string> SeriesWithReleases { get; }

        /// <summary>
        /// Whether a source release id is stored for another series only. Such an id no longer
        /// denotes one release.
        /// </summary>
        internal bool HeldByAnotherSeries(string? seriesId, long sourceReleaseId) =>
            stored[sourceReleaseId].Any() && !stored[sourceReleaseId].Any(release => release.SeriesId == seriesId);

        /// <summary>
        /// Why the release ids of a source cannot be compared with the stored ones, or null.
        /// A release that merely left the source is not a reason: the ids that remain still
        /// denote what they did.
        /// </summary>
        /// <param name="source">Every series of the source with the native series its name resolves to.</param>
        internal string? Contradiction(IEnumerable<(string? SeriesId, LegacySeriesEvidence Evidence)> source)
        {
            var survived = false;
            foreach (var (seriesId, evidence) in source)
                foreach (var release in LegacySeriesImporter.Occurrences(evidence))
                {
                    if (HeldByAnotherSeries(seriesId, release.SourceReleaseId)) return ReusedReleaseId;
                    foreach (var held in stored[release.SourceReleaseId].Where(held => held.SeriesId == seriesId))
                    {
                        if (held.Identifier != release.Identifier || held.Quality != release.Quality
                            || held.ProperCount != release.ProperCount
                            || held.TitleDigest is not null && release.TitleDigest is not null
                                && held.TitleDigest != release.TitleDigest) return ReusedReleaseId;
                        survived = true;
                    }
                }
            return stored.Count > 0 && !survived ? ReplacedSource : null;
        }

        internal const string SharedHistoryRegressed = "shared-history-regressed";

        /// <summary>
        /// The seen records of an import by what they say (S1D): the task, scope, time and every
        /// field of one record, never its Python row ids, which Python reuses. A field without a
        /// record is its own record.
        /// </summary>
        internal static HashSet<string> SeenIdentities(IEnumerable<SharedSeenRow> rows) =>
            [.. rows.GroupBy(row => row.Record is { } record ? "R" + record : "F" + row.FieldId).Select(record => Digest(
                string.Join("\u001e", record.Select(row => string.Join("\u001f", row.Record is null ? "orphan" : "", row.Feed, row.Local?.ToString(),
                    row.Added, row.Field, row.ValueHash, row.Refusal)).Order(StringComparer.Ordinal))))];

        /// <summary>What an operator acknowledges when imported seen records left the source: exactly these.</summary>
        internal static string Acknowledgement(IEnumerable<string> missing) =>
            "seen-removal:" + Digest(string.Join("\n", missing.Order(StringComparer.Ordinal)))[..32];

        private static string Digest(string text) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

        /// <summary>
        /// Why a source's seen and retry history is not a later state of the imported one, or null
        /// (S1C.1, S1D). Python only adds seen records unless one is deliberately forgotten: every
        /// imported record must still be in the source, compared by what it says, unless an
        /// operator acknowledged exactly the records that left (<paramref name="acknowledged"/>).
        /// A failure may leave the source (a retry succeeded, or it expired) and its count may grow
        /// or start again later; the same failure with a lower count and no later retry time is one
        /// the library already had beyond.
        /// </summary>
        /// <returns>Null, or the refusal and, for records that left, the acknowledgement that would accept them.</returns>
        internal static (string Code, string? Acknowledgement, int Missing)? SharedContradiction(IReadOnlyList<SharedSeenRow> importedSeen,
            IReadOnlyList<SharedFailureRow> importedFailures, SharedHistoryExtract source, string? acknowledged = null)
        {
            if (importedSeen.Count > 0 && source.SeenState == LegacySharedHistory.Imported)
            {
                var present = SeenIdentities(source.Seen);
                var missing = SeenIdentities(importedSeen).Where(identity => !present.Contains(identity)).ToArray();
                if (missing.Length > 0 && Acknowledgement(missing) is var token && token != acknowledged)
                    return (SharedHistoryRegressed, token, missing.Length);
            }
            var current = source.Failures.Where(row => row.Refusal is null).ToLookup(row => (row.Title, row.UrlHash));
            foreach (var held in importedFailures.Where(row => row.Refusal is null))
                foreach (var row in current[(held.Title, held.UrlHash)])
                    if (row.Count < held.Count && string.CompareOrdinal(row.RetryAt ?? "", held.RetryAt ?? "") <= 0)
                        return (SharedHistoryRegressed, null, 0);
            return null;
        }
    }
}
