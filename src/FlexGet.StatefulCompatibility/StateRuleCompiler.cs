using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Quality;

namespace FlexGet.StatefulCompatibility
{
    public static class StateRuleCompiler
    {
        public static StateCompilation Compile(string json, CancellationToken cancellation = default)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (json is null || Encoding.UTF8.GetByteCount(json) > 65536) return new(StateStatus.InvalidInput, null);
                using (var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 }))
                    if (!Unique(parsed.RootElement)) return Invalid();
                var d = JsonSerializer.Deserialize<RuleDto>(json, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                    MaxDepth = 16
                });
                if (d is null || d.Profile != "synthetic-state-v1" || !Id(d.Task) || d.EarlyOrder is not ("seen-first" or "retry-first")) return Invalid();
                var fields = d.Seen?.Fields ?? ["title", "url", "original_url"];
                if (fields.Length is < 1 or > 16 || fields.Any(f => !Id(f) || f is "quality" or "series_parser" or "content_files") || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length) return Invalid();
                if (d.ExistsPolicy is not (null or "any" or "different" or "better")) return Invalid();
                var r = d.RetryFailed;
                if (r is not null && (r.MaxRetries is < 0 or > 100 || r.RetrySeconds is < 0 or > 2592000)) return Invalid();
                var s = d.SeriesDate;
                if (s is not null && !Id(s.SeriesKey)) return Invalid();
                var q = s?.Quality is null ? null : OfflineQuality.ParseRequirements(s.Quality, cancellationToken: cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (q is not null && q.Value is null) return new(StateStatus.Unsupported, null);
                return new(StateStatus.Completed, new(d.Task, d.Seen is not null, d.Seen?.Local ?? false, (string[])fields.Clone(),
                    d.SeenMovies is not null, d.SeenMovies?.Strict ?? false, d.SeenMovies?.Local ?? false, r is not null,
                    r?.MaxRetries ?? 3, r?.RetrySeconds ?? 3600, r?.ExponentialBackoff ?? true, d.EarlyOrder, d.ExistsPolicy,
                    s is not null, s?.SeriesKey, s?.Upgrade ?? false, s?.Propers ?? true, q?.Value, d.ProposeLearning));
            }
            catch (OperationCanceledException) { return new(StateStatus.Cancelled, null); }
            catch (JsonException) { return Invalid(); }
            static StateCompilation Invalid() => new(StateStatus.InvalidInput, null);
        }
        internal static bool Id(string? value) => value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        private static bool Unique(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count() && value.EnumerateObject().All(p => Unique(p.Value)),
            JsonValueKind.Array => value.EnumerateArray().All(Unique),
            _ => true
        };
        private sealed class RuleDto
        {
            public required string Profile { get; init; }
            public required string Task { get; init; }
            public required string EarlyOrder { get; init; }
            public SeenDto? Seen { get; init; }
            public MovieDto? SeenMovies { get; init; }
            public RetryDto? RetryFailed { get; init; }
            public string? ExistsPolicy { get; init; }
            public SeriesDto? SeriesDate { get; init; }
            public bool ProposeLearning { get; init; }
        }
        private sealed class SeenDto { public bool Local { get; init; } public string[]? Fields { get; init; } }
        private sealed class MovieDto { public bool Strict { get; init; } public bool Local { get; init; } }
        private sealed class RetryDto { public required int MaxRetries { get; init; } public required int RetrySeconds { get; init; } public required bool ExponentialBackoff { get; init; } }
        private sealed class SeriesDto { public required string SeriesKey { get; init; } public bool Upgrade { get; init; } public bool Propers { get; init; } = true; public string? Quality { get; init; } }
    }
}
