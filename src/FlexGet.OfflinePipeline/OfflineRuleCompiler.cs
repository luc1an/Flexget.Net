using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
using FlexGet.TemplateCompiler;

namespace FlexGet.OfflinePipeline
{
    public static class OfflineRuleCompiler
    {
        public static PipelineCompilation Compile(string yaml, string task, CancellationToken cancellation = default)
        {
            var compiled = OfflineTemplateCompiler.Compile(yaml, task, cancellation: cancellation);
            var provenance = Array.AsReadOnly(compiled.Provenance.ToArray());
            if (compiled.Status != CompilationStatus.Success)
                return new(compiled.Status == CompilationStatus.Cancelled ? PipelineStatus.Cancelled :
                    compiled.Status == CompilationStatus.LimitExceeded ? PipelineStatus.LimitExceeded : PipelineStatus.InvalidConfiguration, null, provenance);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var root = compiled.Configuration!;
                if (root.Mapping.Keys.Any(key => key is not ("fixture_data" or "template")) ||
                    !root.Mapping.TryGetValue("fixture_data", out var data)) return Failed();
                var dto = data.ToJson().Deserialize<RulesDto>(new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                    RespectRequiredConstructorParameters = true,
                    MaxDepth = 32
                });
                if (dto is null || dto.Profile != "offline-pipeline-v1" || dto.Series?.Length > 1) return Failed();
                var requirements = dto.Quality?.Select(text => OfflineQuality.ParseRequirements(text, cancellationToken: cancellation)).ToArray() ?? [];
                cancellation.ThrowIfCancellationRequested();
                if (dto.Quality is { Length: 0 } || requirements.Length > 32 || requirements.Any(r => r.Status != QualityStatus.Success)) return Failed();
                string? seriesName = null; SeriesParseOptions? options = null;
                if (dto.Series is { Length: 1 })
                {
                    var s = dto.Series[0];
                    if (s is null || !s.ParseOnly || !s.AllowSeasonless || string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 128 || s.Name.Any(c => c > 127 || char.IsControl(c))) return Failed();
                    var mode = s.IdentifiedBy switch
                    {
                        "auto" => SeriesIdentification.Auto,
                        "ep" => SeriesIdentification.Episode,
                        "date" => SeriesIdentification.Date,
                        "sequence" => SeriesIdentification.Sequence,
                        "id" => SeriesIdentification.CustomId,
                        _ => (SeriesIdentification)(-1)
                    };
                    if (!Enum.IsDefined(mode)) return Failed();
                    if (s.AlternateNames?.Length > 16 || s.AllowGroups?.Length > 16 || s.SpecialIds?.Length > 16) return Failed();
                    options = new(mode, Strings(s.AlternateNames), s.StrictName, Strings(s.AllowGroups), s.AllowSeasonless,
                        s.DateDayfirst, s.DateYearfirst, Strings(s.SpecialIds), s.PreferSpecials, s.AssumeSpecial);
                    seriesName = s.Name;
                }
                ContentRules? content = null;
                if (dto.Content is { } c)
                    content = new(Patterns(c.Require), Patterns(c.RequireAll), Patterns(c.Reject), c.Strict, c.MinFiles, c.MaxFiles);
                string digest = compiled.Configuration!.Digest();
                cancellation.ThrowIfCancellationRequested();
                return new(PipelineStatus.Completed, new(dto.MetainfoQuality, requirements.Select(r => r.Value!).ToArray(),
                    seriesName, options, content, compiled.Provenance.ToArray(), digest), provenance);
            }
            catch (OperationCanceledException) { return new(PipelineStatus.Cancelled, null, provenance); }
            catch (JsonException) { return Failed(); }
            catch (InvalidDataException) { return Failed(); }
            PipelineCompilation Failed() => new(PipelineStatus.InvalidConfiguration, null, provenance);
        }
        private static string[] Patterns(string[]? values)
        {
            var copy = Strings(values, allowEmpty: true).ToArray();
            if (values is { Length: 0 } || copy.Any(s => s.Any(c => c is '[' or ']' or '\\'))) throw new InvalidDataException();
            return copy;
        }
        private static IReadOnlyList<string> Strings(string[]? values, bool allowEmpty = false)
        {
            if (values is null) return Array.AsReadOnly(Array.Empty<string>());
            if (values.Length > 32 || values.Any(s => s is null || s.Length > 128 || s.Any(c => c > 127 || char.IsControl(c)) || (!allowEmpty && string.IsNullOrWhiteSpace(s))))
                throw new InvalidDataException();
            return Array.AsReadOnly((string[])values.Clone());
        }
        private sealed class RulesDto
        {
            public required string Profile { get; init; }
            public bool MetainfoQuality { get; init; } = true;
            public string[]? Quality { get; init; }
            public SeriesDto[]? Series { get; init; }
            public ContentDto? Content { get; init; }
        }
        private sealed class SeriesDto
        {
            public required string Name { get; init; }
            public required bool ParseOnly { get; init; }
            public string IdentifiedBy { get; init; } = "auto";
            public string[]? AlternateNames { get; init; }
            public bool StrictName { get; init; }
            public string[]? AllowGroups { get; init; }
            public bool AllowSeasonless { get; init; } = true;
            public bool? DateDayfirst { get; init; }
            public bool? DateYearfirst { get; init; }
            public string[]? SpecialIds { get; init; }
            public bool PreferSpecials { get; init; }
            public bool AssumeSpecial { get; init; }
        }
        private sealed class ContentDto
        {
            public string[]? Require { get; init; }
            public string[]? RequireAll { get; init; }
            public string[]? Reject { get; init; }
            public bool Strict { get; init; }
            public int? MinFiles { get; init; }
            public int? MaxFiles { get; init; }
        }
    }
}
