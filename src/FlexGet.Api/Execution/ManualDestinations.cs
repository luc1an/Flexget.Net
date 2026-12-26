namespace FlexGet.Api.Execution
{
    public sealed class ManualDestinations
    {
        public static readonly string[] Kinds = ["SeriesEpisode", "SeriesSeasonPack", "Movie", "Unknown"];
        public static string Category(string kind) => kind switch
        {
            "SeriesEpisode" or "SeriesSeasonPack" => "Series",
            "Movie" => "Movies",
            "Unknown" => "Other",
            _ => throw new ExecutionProblem("manual-category-invalid", 400)
        };
        public static string? Resolve(string? root, string? kind, TorrentClassification classification, int? sequenceYear = null)
        {
            // A sequence release has no season; pinned FlexGet puts it under the current UTC year.
            int? season = classification.Season ?? (classification.SequenceNumber is null ? null : sequenceYear);
            if (root is null || kind is not ("SeriesEpisode" or "SeriesSeasonPack") ||
                string.IsNullOrWhiteSpace(classification.Series) || season is null)
                return root;

            // Treat the detected series name as one directory, never as a path.
            string series = SanitizeSeriesName(classification.Series);
            if (series.Length == 0 || series is "." or "..")
                throw new ExecutionProblem("manual-destination-invalid");
            string destination = root.TrimEnd('/') + "/" + series + "/S" + season.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (destination.Length > 4096)
                throw new ExecutionProblem("manual-destination-invalid");
            return destination;
        }
        /// <summary>
        /// The deterministic series name sanitization. A series name is one directory name, never
        /// a path, so every separator and reserved character becomes an underscore.
        /// </summary>
        public static string SanitizeSeriesName(string value)
        {
            string series = new(value.Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '_' : c).ToArray());
            return series.Trim().TrimEnd('.');
        }

        public static ManualDestination[] Read(IConfiguration configuration) => new[]
        {
            "Series",
            "Movies",
            "Other"
        }.Select(category =>
        {
            string? path = configuration["FLEXGET_TRANSMISSION_" + category.ToUpperInvariant() + "_DIR"];
            if (string.IsNullOrWhiteSpace(path))
                return new ManualDestination(category, null);
            if (path.Length > 4096 || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Any(char.IsControl) || path.Contains('\\') || path.Contains("://", StringComparison.Ordinal) || path.Contains("{{", StringComparison.Ordinal) || path.Contains("{%", StringComparison.Ordinal) || path.Split('/').Any(p => p is "." or ".."))
                throw new ExecutionProblem("manual-destination-invalid");
            return new ManualDestination(category, path.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/");
        }).ToArray();
    }
}
