using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.State;

namespace FlexGet.Api.Import
{
    /// <summary>
    /// The digest of the evidence of one source series that episode acceptance depends on. It
    /// is a function of an extraction alone, so a later copy of the source can be compared with
    /// what was imported. It is not the fingerprint of the database file.
    /// <para>
    /// Format 1 is a sequence of values, each written as the number of its UTF-8 bytes, a
    /// colon and the bytes, or as <c>~</c> when absent. Every list is preceded by its length:
    /// </para>
    /// <code>
    /// "flexget.net/series-evidence/1"
    /// normalized name, stored identification, identification, begin identifier
    /// aliases      normalized, ordinal order
    /// episodes     identifier, distinct, ordinal order
    /// releases     ascending legacy release id: id, identifier, quality, proper count,
    ///              downloaded (0 or 1), title digest
    /// season packs downloaded packs by season: season, then the list of the ids of their
    ///              downloaded season releases, ascending
    /// </code>
    /// <para>
    /// Tasks, row timestamps, undownloaded seasons and the exact spelling of a name are not
    /// part of it.
    /// </para>
    /// </summary>
    internal static class SeriesEvidenceDigest
    {
        internal const int Format = 1;
        private const string Marker = "flexget.net/series-evidence/1";

        /// <returns>
        /// Null unless the evidence is complete, its identification is supported and every
        /// release has a title digest. No digest ever claims more than was read.
        /// </returns>
        internal static string? Compute(LegacySeriesEvidence evidence)
        {
            if (evidence.Status != LegacyExtractionStatus.Complete
                || !NativeIdentification.SupportsHistory(evidence.Identification)) return null;
            var releases = LegacySeriesImporter.Occurrences(evidence);
            if (releases.Any(release => release.TitleDigest is null)) return null;

            var text = new StringBuilder();
            void Value(string? value)
            {
                if (value is null) text.Append('~');
                else text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
            }
            void Number(long value) => Value(value.ToString(CultureInfo.InvariantCulture));
            void List<T>(IReadOnlyCollection<T> items, Action<T> write)
            {
                Number(items.Count);
                foreach (var item in items) write(item);
            }

            Value(Marker);
            Value(evidence.NormalizedName);
            Value(evidence.StoredIdentification);
            Value(evidence.Identification);
            Value(evidence.BeginIdentifier);
            List(evidence.Aliases.Select(alias => alias.Normalized).Order(StringComparer.Ordinal).ToArray(), Value);
            List(evidence.Episodes.Select(episode => episode.Identifier).Distinct().Order(StringComparer.Ordinal).ToArray(), Value);
            List(releases, release =>
            {
                Number(release.SourceReleaseId);
                Value(release.Identifier);
                Value(release.Quality);
                Number(release.ProperCount);
                Number(release.Downloaded ? 1 : 0);
                Value(release.TitleDigest);
            });
            List(evidence.Seasons.Where(season => season.PackDownloaded).OrderBy(season => season.Season).ToArray(), season =>
            {
                Number(season.Season);
                List(season.DownloadedReleaseIds.Order().ToArray(), Number);
            });
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
    }
}
