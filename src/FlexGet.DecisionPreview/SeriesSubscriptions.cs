using System.Globalization;
using System.Text.RegularExpressions;
using FlexGet.OfflinePipeline;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using FlexGet.TemplateCompiler;

namespace FlexGet.DecisionPreview
{
    /// <summary>Closed normalization of actual expanded series configuration. No YAML substitution.</summary>
    internal static class SeriesSubscriptions
    {
        /// <summary>
        /// Compiles the configured series subscriptions. The verified identities of the imported
        /// library resolve an implicit <c>identified_by: auto</c> to the identification the series
        /// actually uses; a name without a verified identity keeps the automatic mode.
        /// </summary>
        internal static CompiledSeriesRule[] Compile(ConfigurationValue value,
            IReadOnlyDictionary<string, LegacySeriesIdentity>? identities, CancellationToken cancellation)
        {
            var declarations = new List<(string Name, Dictionary<string, ConfigurationValue> Settings)>();
            if (value.Kind == ConfigurationValueKind.Sequence) ReadList(value, new Dictionary<string, ConfigurationValue>());
            else if (value.Kind == ConfigurationValueKind.Mapping)
            {
                var groups = value.Mapping;
                var defaults = groups.TryGetValue("settings", out var settings) ? Mapping(settings) : new Dictionary<string, ConfigurationValue>();
                foreach (var (group, list) in groups.Where(p => p.Key != "settings"))
                {
                    // Upstream quality-named groups inject target semantics; keep them blocked.
                    if (!Regex.IsMatch(group, "^[A-Za-z_][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant) || OfflineQuality.ParseRequirements(group).Status == QualityStatus.Success) Fail();
                    var shared = defaults.TryGetValue(group, out var item) ? Mapping(item) : new Dictionary<string, ConfigurationValue>();
                    ReadList(list, shared);
                }
            }
            else Fail();
            if (declarations.Count is < 1 or > 256 || declarations.Select(d => Normalize(d.Name)).Distinct(StringComparer.Ordinal).Count() != declarations.Count) Fail();
            var output = new List<CompiledSeriesRule>();
            // Python combine_series_lists sorts reverse alphabetically before metadata matching.
            foreach (var (name, options) in declarations.OrderByDescending(d => d.Name, StringComparer.Ordinal))
            {
                cancellation.ThrowIfCancellationRequested();
                if (options.Keys.Any(k => k is not ("identified_by" or "parse_only" or "alternate_name" or "exact" or "from_group" or "date_dayfirst" or "date_yearfirst" or "upgrade" or "propers" or "quality" or "begin" or "season_packs"))) Fail();
                var mode = options.TryGetValue("identified_by", out var id) ? Text(id) : "auto";
                bool parseOnly = Bool(options, "parse_only", false);
                if (!parseOnly && mode is not ("ep" or "auto" or "sequence")) Fail();
                var identified = mode switch
                {
                    "auto" => SeriesIdentification.Auto,
                    "ep" => SeriesIdentification.Episode,
                    "date" => SeriesIdentification.Date,
                    "sequence" => SeriesIdentification.Sequence,
                    "id" => SeriesIdentification.CustomId,
                    _ => (SeriesIdentification)(-1)
                };
                // An implicit identification is decided by the verified identity of the series.
                if (mode == "auto" && identities?.TryGetValue(name, out var identity) == true)
                    identified = identity.Identification switch
                    {
                        "ep" => SeriesIdentification.Episode,
                        "sequence" => SeriesIdentification.Sequence,
                        _ => identified
                    };
                if (!Enum.IsDefined(identified)) Fail();
                if (options.TryGetValue("season_packs", out var packs) && (packs.Kind != ConfigurationValueKind.Boolean || packs.BooleanValue != false)) Fail();
                string? begin = null;
                if (options.TryGetValue("begin", out var boundary))
                {
                    if (identified == SeriesIdentification.Sequence || identified == SeriesIdentification.Auto && boundary.Kind == ConfigurationValueKind.Integer)
                    {
                        var raw = boundary.Kind == ConfigurationValueKind.Integer
                            ? boundary.IntegerValue!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : Text(boundary);
                        if (SequenceIdentifier.Number(raw) is not > 0) Fail();
                        begin = SequenceIdentifier.Number(raw)!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        begin = Text(boundary);
                        // The first pass has no verified identity yet.
                        if (!Canonical(begin) && !(identified == SeriesIdentification.Auto && SequenceIdentifier.Number(begin) is > 0)) Fail();
                    }
                }
                QualityRequirements? quality = null;
                if (options.TryGetValue("quality", out var q))
                { var parsed = OfflineQuality.ParseRequirements(Text(q), cancellationToken: cancellation); if (parsed.Status != QualityStatus.Success) Fail(); quality = parsed.Value!; }
                bool exact = Bool(options, "exact", false);
                if (!options.ContainsKey("exact") && declarations.Any(d => d.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) && !d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) exact = true;
                var parser = new SeriesParseOptions(identified, Strings(options, "alternate_name"), exact, Strings(options, "from_group"),
                    DateDayFirst: Optional(options, "date_dayfirst"), DateYearFirst: Optional(options, "date_yearfirst"));
                output.Add(new(name, parser, parseOnly ? null : new(Bool(options, "upgrade", false), Bool(options, "propers", true)), quality, begin, !parseOnly && mode == "auto"));
            }
            return output.ToArray();

            void ReadList(ConfigurationValue list, IReadOnlyDictionary<string, ConfigurationValue> shared)
            {
                if (list.Kind != ConfigurationValueKind.Sequence || list.Items.Count > 256) Fail();
                foreach (var item in list.Items)
                {
                    cancellation.ThrowIfCancellationRequested(); string name; var options = new Dictionary<string, ConfigurationValue>(shared);
                    if (item.Kind == ConfigurationValueKind.String) name = Text(item);
                    else
                    {
                        if (item.Kind != ConfigurationValueKind.Mapping || item.Mapping.Count != 1) Fail();
                        var pair = item.Mapping.Single(); name = pair.Key;
                        foreach (var (key, setting) in Mapping(pair.Value))
                        {
                            // Non-scalar overlapping group merges require a separate verified merge profile.
                            if (options.TryGetValue(key, out var inherited) && (setting.Kind is ConfigurationValueKind.Sequence or ConfigurationValueKind.Mapping || inherited.Kind is ConfigurationValueKind.Sequence or ConfigurationValueKind.Mapping)) Fail();
                            options[key] = setting;
                        }
                    }
                    if (name.Length is < 1 or > 128 || name.Any(c => c > 127 || char.IsControl(c))) Fail();
                    declarations.Add((name, options)); if (declarations.Count > 256) Fail();
                }
            }
        }
        internal static string Normalize(string name) => string.Join(" ", new string(name.ToLowerInvariant().Replace("&amp;", " and ").Replace("&", " and ")
            .Where(c => c is not ('\'' or '\\')).Select(c => "_./-,[]():".Contains(c) ? ' ' : c).ToArray()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        private static bool Canonical(string s) => Regex.IsMatch(s, "^S[0-9]{2,}E[0-9]{2,}$", RegexOptions.CultureInvariant) &&
            int.TryParse(s.AsSpan(1, s.IndexOf('E') - 1), out var season) && int.TryParse(s.AsSpan(s.IndexOf('E') + 1), out var episode) && s == string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{episode:00}");
        private static IReadOnlyDictionary<string, ConfigurationValue> Mapping(ConfigurationValue v) { if (v.Kind != ConfigurationValueKind.Mapping) Fail(); return v.Mapping; }
        private static string Text(ConfigurationValue v) { if (v.Kind != ConfigurationValueKind.String) Fail(); return v.StringValue!; }
        private static bool Bool(IReadOnlyDictionary<string, ConfigurationValue> d, string key, bool fallback)
        { if (!d.TryGetValue(key, out var v)) return fallback; if (v.Kind != ConfigurationValueKind.Boolean) Fail(); return v.BooleanValue!.Value; }
        private static bool? Optional(IReadOnlyDictionary<string, ConfigurationValue> d, string key) => d.ContainsKey(key) ? Bool(d, key, false) : null;
        private static string[] Strings(IReadOnlyDictionary<string, ConfigurationValue> d, string key)
        {
            if (!d.TryGetValue(key, out var v)) return [];
            var result = v.Kind == ConfigurationValueKind.Sequence ? v.Items.Select(Text).ToArray() : [Text(v)];
            if (result.Length > 16 || result.Any(s => s.Length is < 1 or > 128 || s.Any(c => c > 127 || char.IsControl(c)))) Fail(); return result;
        }
        private static void Fail() => throw new InvalidDataException("Unsupported series subscription configuration.");
    }
}
