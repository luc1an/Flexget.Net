using System.Globalization;
using System.Text.RegularExpressions;
using FlexGet.Quality;
using FlexGet.SeriesParsing;

namespace FlexGet.Api.Execution
{
    public sealed record TorrentClassification(string Kind, string Title, string? Series, int? Season, int? Episode, int? Year, string? Quality, string Confidence, string Explanation, string Source)
    {
        /// <summary>The number of a verified release of a sequence series, which has no season or episode.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? SequenceNumber { get; init; }
    }
    public sealed record ManualSubmissionMetadata(string DetectedKind, string SelectedKind, string Title, string? Series, int? Season, int? Episode, int? Year, string? Quality, string Confidence, string Explanation, string DestinationCategory, bool UserSelected, string Source)
    {
        /// <inheritdoc cref="TorrentClassification.SequenceNumber"/>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? SequenceNumber { get; init; }
    }
    /// <summary>Conservative filename evidence, not a movie database or a second series parser.</summary>
    public sealed class TorrentClassifier
    {
        private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        {
            ".avi",
            ".mkv",
            ".mp4",
            ".mpg",
            ".m4v",
            ".ts",
            ".wmv",
            ".webm"
        };
        private static readonly Regex YearToken = new(@"(?:^|[ ._\-(\[])(?<year>(?:19|20)\d{2})(?=$|[ ._\-)\]])", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        private static readonly Regex DateToken = new(@"(?<!\d)(?:19|20)\d{2}[._-]\d{1,2}[._-]\d{1,2}(?!\d)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        public TorrentClassification Classify(ITorrentPayload payload, CancellationToken cancellation, DateOnly? referenceDate = null)
        {
            var date = referenceDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
            string source = payload.Metainfo is null ? payload.DisplayName is null ? "none" : "magnet-display-name" : "torrent-metadata";
            var root = Name(payload.DisplayName, date, cancellation);
            var files = VideoNames(payload).Select(f => Name(f, date, cancellation)).Where(c => c.Kind != "Unknown").ToArray();
            var evidence = new[]
            {
                root
            }.Concat(files).Where(c => c.Kind != "Unknown").ToArray();
            if (evidence.Length == 0)
                return root with
                {
                    Source = source,
                    Confidence = "none",
                    Explanation = source == "none" ? "no-display-name-or-metadata" : "unrecognized-or-ambiguous-name"
                };
            var pack = evidence.FirstOrDefault(c => c.Kind == "SeriesSeasonPack");
            bool compatiblePack = pack is not null && evidence.All(c => (c.Kind is "SeriesEpisode" or "SeriesSeasonPack") && Equal(c.Title, pack.Title) && c.Season == pack.Season);
            string Identity(TorrentClassification c) => c.Kind + ":" + c.Title.ToLowerInvariant() + ":" + c.Season + ":" + c.Episode + ":" + c.Year;
            if (!compatiblePack && evidence.Select(Identity).Distinct(StringComparer.Ordinal).Count() != 1)
                return new("Unknown", "Ambiguous torrent", null, null, null, null, root.Quality, "none", "conflicting-or-multiple-media-identities", source);
            var selected = compatiblePack ? pack! : files.FirstOrDefault() ?? root;
            string? quality = files.Select(c => c.Quality).FirstOrDefault(q => q is not null) ?? root.Quality;
            return selected with
            {
                Quality = quality,
                Confidence = source == "magnet-display-name" ? "low" : selected.Kind == "Movie" ? "medium" : "high",
                Explanation = source == "magnet-display-name" ? "magnet-display-name-unverified" : selected.Kind == "Movie" ? "movie-title-and-year-pattern" : compatiblePack ? "season-pack-with-compatible-filenames" : "native-series-parser-match",
                Source = source
            };
        }

        /// <summary>The names of the video files of a payload, without their folders.</summary>
        internal static IEnumerable<string> VideoNames(ITorrentPayload payload) => (payload.Files ?? [])
            .Where(f => Video.Contains(Path.GetExtension(f))).Select(f => f[(f.LastIndexOf('/') + 1)..]);

        internal static string WithoutExtension(string name) => Video.Contains(Path.GetExtension(name)) ||
            name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ? name[..name.LastIndexOf('.')] : name;

        private static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static string Clean(string value) => Regex.Replace(Regex.Replace(value, "[._]+", " "), @"\s+", " ").Trim(' ', '-', '(', ')', '[', ']');
        internal static TorrentClassification Name(string? original, DateOnly date, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(original) || original.Length > 512 || original.Any(char.IsControl) || original.Contains("://", StringComparison.Ordinal) || original.Contains("magnet:", StringComparison.OrdinalIgnoreCase))
                return new("Unknown", "Unidentified torrent", null, null, null, null, null, "none", "unrecognized-or-ambiguous-name", "none");
            string name = WithoutExtension(original);
            var quality = OfflineQuality.ParseTitle(name, cancellationToken: cancellation).Value?.Name;
            if (quality == "unknown")
                quality = null;
            var unknown = new TorrentClassification("Unknown", Clean(name), null, null, null, null, quality, "none", "unrecognized-or-ambiguous-name", "none");
            var parsed = OfflineSeriesParser.Parse(name, options: new(IdentifiedBy: SeriesIdentification.Episode, AllowSeasonless: false, ReferenceDate: date), cancellation: cancellation);
            if (parsed.Value is { IdType: "ep", Season: not null, Special: false } series && (series.SeasonPack || series.Episodes == 1))
                return new(series.SeasonPack ? "SeriesSeasonPack" : "SeriesEpisode", Clean(series.Name), Clean(series.Name), series.Season, series.SeasonPack ? null : series.Episode, null, quality, "high", "native-series-parser-match", "none");
            if (parsed.Value is { IdType: "ep" })
                return unknown;
            if (parsed.Status is not (SeriesParseStatus.Success or SeriesParseStatus.NoMatch))
                return unknown;
            try
            {
                if (DateToken.IsMatch(name))
                    return unknown;
                foreach (Match match in YearToken.Matches(name))
                {
                    int year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
                    string title = Clean(name[..match.Index]);
                    if (year is > 1930 && year <= date.Year && title.Length > 0)
                        return new("Movie", title, null, null, null, year, quality, "medium", "movie-title-and-year-pattern", "none");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return unknown;
            }

            return unknown;
        }
    }
}
