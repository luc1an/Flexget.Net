using System.Text.RegularExpressions;
using FlexGet.OfflinePipeline;
using FlexGet.Quality;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using FlexGet.TemplateCompiler;
using FlexGet.Core.Execution;

namespace FlexGet.DecisionPreview
{
    internal sealed record PreviewPlan(CompiledPipeline Pipeline, CompiledStateRules StateRules, RssOptions Rss,
        IReadOnlyList<PreviewIssue> Issues, IReadOnlyList<PluginCapability> Capabilities, bool MetadataBlocked,
        bool Download, bool Notify, bool StateRequired, string[] QualityRuleIds,
        bool FilesystemConfigured = false, bool FilesystemOptionsSupported = false, IReadOnlyList<ImdbWatchlistConfiguration>? Watchlists = null);

    internal static class ConfigurationAdapter
    {
        /// <summary>Plugin identifiers this runtime understands. Shared with the readiness diagnostics.</summary>
        internal static readonly HashSet<string> SupportedPlugins = new(["template", "rss", "quality", "series", "content_filter", "seen", "seen_movies", "retry_failed", "exists_series", "metainfo_quality", "transmission", "notify", "email", "crossmatch", "imdb_lookup"], StringComparer.Ordinal);
        internal static PreviewPlan Build(ConfigurationValue config, DecisionPreviewRequest request, CancellationToken cancellation)
        {
            var issues = new List<PreviewIssue>(); var capabilities = new List<PluginCapability>();
            var options = config.Mapping; var quality = Array.Empty<QualityRequirements>();
            string? seriesName = null; SeriesParseOptions? seriesOptions = null; ContentRules? content = null;
            EpisodeAcceptanceOptions? episodeAcceptance = null; CompiledSeriesRule[] seriesRules = [];
            var rss = new RssOptions(); bool metadata = true, metadataBlocked = false;
            var watchlists = new List<ImdbWatchlistConfiguration>(); string? watchlistAction = null;
            bool seen = true, local = false, movies = false, strictMovies = false, localMovies = false, retry = true, exponential = true;
            string[] fields = ["title", "url", "original_url"]; int maxRetries = 3, retrySeconds = 3600;
            var known = SupportedPlugins;
            foreach (var key in options.Keys.Where(key => !key.StartsWith('_')))
                if (!known.Contains(key))
                {
                    Issue("unknown_plugin", "unsupported-plugin", "runtime-plugin", true); metadataBlocked = true;
                    capabilities.Add(new("unknown_plugin", "Unknown", 0, false, false, false, "unsupported-plugin"));
                }
            Check("metainfo_quality", "Metainfo", 127, () => { if (options.TryGetValue("metainfo_quality", out var metainfo)) metadata = Boolean(metainfo); });
            if (options.TryGetValue("crossmatch", out var match))
            {
                bool supported = Check("crossmatch", "Filter", 128, () =>
                {
                    Map(match, "from", "fields", "action", "exact", "all_fields", "case_sensitive");
                    if (!Strings(Required(match, "fields")).SequenceEqual(new[] { "imdb_id" }) || !Bool(match, "exact", true)) Unsupported();
                    _ = Bool(match, "all_fields", false); if (!Bool(match, "case_sensitive", true)) Unsupported();
                    var action = Text(Required(match, "action"));
                    if (action is not ("accept" or "reject")) Unsupported();
                    var from = Required(match, "from");
                    if (from.Kind != ConfigurationValueKind.Sequence || from.Items.Count is < 1 or > 4) Unsupported();
                    foreach (var item in from.Items)
                    {
                        Map(item, "imdb_watchlist");
                        var source = Required(item, "imdb_watchlist");
                        Map(source, "user_id", "list", "type", "force_language", "strip_dates");
                        var list = Text(Required(source, "list"));
                        string? user = source.Mapping.TryGetValue("user_id", out var u) ? Text(u) : null;
                        if (user is not null && !Regex.IsMatch(user, "^(?:ur[0-9]{7,9}|p\\.[A-Za-z0-9_-]{8,64})$")) Unsupported();
                        if (list != "watchlist" && !Regex.IsMatch(list, "^ls[0-9]{7,10}$") || list == "watchlist" && user is null) Unsupported();
                        var types = source.Mapping.TryGetValue("type", out var type) ? Strings(type) : ["all"];
                        string[] allowed = ["all", "movies", "short films", "games", "mini series", "shows", "episodes", "tv movies", "tv specials", "videos"];
                        if (types.Length == 0 || types.Any(t => !allowed.Contains(t)) || types.Distinct().Count() != types.Length || types.Contains("all") && types.Length != 1) Unsupported();
                        var language = source.Mapping.TryGetValue("force_language", out var lang) ? Text(lang) : "en-us";
                        if (!Regex.IsMatch(language, "^[a-z]{2}(?:-[a-z]{2})?$")) Unsupported();
                        _ = Bool(source, "strip_dates", false);
                        watchlists.Add(new(user, list, types, language));
                    }
                    watchlistAction = action;
                });
                if (!supported) { watchlists.Clear(); watchlistAction = null; }
                else if (request.ImdbWatchlistIds is null) Issue("crossmatch", "imdb-watchlist-snapshot-required", "imdb_watchlist", true);
                else if (request.ImdbWatchlistIds.Count > 5000 || request.ImdbWatchlistIds.Any(id => !MovieIdentifiers.IsValid("imdb_id", id)))
                    Issue("crossmatch", "imdb-watchlist-snapshot-invalid", "imdb_watchlist", true);
            }
            if (options.TryGetValue("rss", out var input))
                Check("rss", "Input", 128, () =>
                {
                    if (input.Kind == ConfigurationValueKind.String) { Url(input); return; }
                    Map(input, "url", "title", "link", "other_fields", "filename", "group_links", "all_entries", "ascii", "escape", "silent", "username", "password");
                    Url(Required(input, "url"));
                    foreach (var name in new[] { "username", "password" })
                        if (input.Mapping.TryGetValue(name, out var secret) && (secret.Kind != ConfigurationValueKind.String || secret.StringValue!.Length > 4096)) Unsupported();
                    var links = input.Mapping.TryGetValue("link", out var link) ? Strings(link) : ["auto"];
                    var maps = new List<RssFieldMap>();
                    if (input.Mapping.TryGetValue("other_fields", out var others))
                    {
                        if (others.Kind != ConfigurationValueKind.Sequence || others.Items.Count > 32) Unsupported();
                        foreach (var item in others.Items)
                        {
                            if (item.Kind == ConfigurationValueKind.String) maps.Add(new(Text(item), Text(item)));
                            else
                            {
                                if (item.Kind != ConfigurationValueKind.Mapping || item.Mapping.Count != 1) Unsupported();
                                var pair = item.Mapping.Single(); maps.Add(new(pair.Key, Text(pair.Value)));
                            }
                        }
                    }
                    rss = new(input.Mapping.TryGetValue("title", out var title) ? Text(title) : "title",
                        links.SequenceEqual(new[] { "auto" }) ? null : links, maps.ToArray(), Bool(input, "group_links", false),
                        Bool(input, "filename", true), Bool(input, "all_entries", true), Bool(input, "ascii", false), Bool(input, "escape", false));
                    _ = Bool(input, "silent", false);
                    // Let the existing parser validate its closed field/options subset, including empty feeds.
                    if (OfflineRssParser.Parse([], rss, cancellation: cancellation).Status != RssStatus.Success) Unsupported();
                });
            if (options.TryGetValue("imdb_lookup", out var lookup))
                Check("imdb_lookup", "Metainfo", 0, () =>
                {
                    // Evidence must be usable for an actual candidate. No lookup is performed here.
                    if (Boolean(lookup) && !HasMovieEvidence(request, rss, cancellation)) Unsupported();
                });
            if (options.TryGetValue("quality", out var requirements))
                Check("quality", "Filter", 175, () =>
                {
                    var parsed = Strings(requirements).Select(value => OfflineQuality.ParseRequirements(value, cancellationToken: cancellation)).ToArray();
                    if (parsed.Any(value => value.Status != QualityStatus.Success)) Unsupported();
                    quality = parsed.Select(value => value.Value!).ToArray();
                });
            if (options.TryGetValue("series", out var series))
            {
                bool supported = Check("series", "Metainfo", 125, () =>
                {
                    if (request.PreferBestSeriesRelease)
                    {
                        try { seriesRules = SeriesSubscriptions.Compile(series, request.SeriesIdentities, cancellation); }
                        catch (InvalidDataException) { Unsupported(); }
                    }
                    else
                    {
                        if (series.Kind != ConfigurationValueKind.Sequence || series.Items.Count != 1) Unsupported();
                        var item = series.Items[0];
                        if (item.Kind != ConfigurationValueKind.Mapping || item.Mapping.Count != 1) Unsupported();
                        var pair = item.Mapping.Single(); var settings = pair.Value;
                        bool parseOnly = Bool(settings, "parse_only", false);
                        if (parseOnly)
                            Map(settings, "parse_only", "identified_by", "exact", "alternate_name", "from_group", "date_dayfirst", "date_yearfirst");
                        else
                        {
                            Map(settings, "parse_only", "identified_by", "upgrade", "propers");
                            if (Text(Required(settings, "identified_by")) != "ep") Unsupported();
                            episodeAcceptance = new(Bool(settings, "upgrade", false), Bool(settings, "propers", true));
                        }
                        seriesName = Ascii(pair.Key);
                        var mode = settings.Mapping.TryGetValue("identified_by", out var identified) ? Text(identified) : "auto";
                        var by = mode switch
                        {
                            "ep" => SeriesIdentification.Episode,
                            "date" => SeriesIdentification.Date,
                            "sequence" => SeriesIdentification.Sequence,
                            "id" => SeriesIdentification.CustomId,
                            "auto" => SeriesIdentification.Auto,
                            _ => (SeriesIdentification)(-1)
                        };
                        if (!Enum.IsDefined(by)) Unsupported();
                        seriesOptions = new(by, settings.Mapping.TryGetValue("alternate_name", out var alt) ? Strings(alt, true) : [],
                            Bool(settings, "exact", false), settings.Mapping.TryGetValue("from_group", out var group) ? Strings(group, true) : [],
                            DateDayFirst: OptionalBool(settings, "date_dayfirst"), DateYearFirst: OptionalBool(settings, "date_yearfirst"));
                    }

                });
                if (!supported) { metadataBlocked = true; seriesName = null; seriesOptions = null; episodeAcceptance = null; seriesRules = []; }
                else if (episodeAcceptance is not null || seriesRules.Any(r => r.Acceptance is not null))
                    capabilities.Add(new("series", "Filter", 128, true, true, true, seriesRules.Length > 0 ? "configured-episode-subscriptions" : "single-episode-acceptance-only"));
            }
            if (options.TryGetValue("content_filter", out var files))
                Check("content_filter", "Modify", 150, () =>
                {
                    Map(files, "require", "require_all", "reject", "strict", "min_files", "max_files", "regexp_mode", "require_mainfile");
                    if (Bool(files, "regexp_mode", false) || Bool(files, "require_mainfile", false)) Unsupported();
                    string[] Patterns(string key)
                    {
                        var patterns = files.Mapping.TryGetValue(key, out var value) ? Strings(value, true) : [];
                        if (patterns.Any(pattern => pattern.Any(c => c is '[' or ']' or '\\'))) Unsupported();
                        return patterns;
                    }
                    content = new(Patterns("require"), Patterns("require_all"), Patterns("reject"), Bool(files, "strict", false) && !request.DeferContentUntilAcquisition,
                        files.Mapping.TryGetValue("min_files", out var min) ? Integer(min, int.MinValue, int.MaxValue) : null,
                        files.Mapping.TryGetValue("max_files", out var max) ? Integer(max, int.MinValue, int.MaxValue) : null);
                });
            Check("seen", "Filter", 255, () =>
            {
                if (!options.TryGetValue("seen", out var value)) return; // builtin default None -> enabled
                if (value.Kind == ConfigurationValueKind.Boolean) { seen = Boolean(value); return; }
                if (value.Kind == ConfigurationValueKind.String)
                { var scope = Text(value); if (scope is not ("global" or "local")) Unsupported(); local = scope == "local"; return; }
                Map(value, "local", "fields"); local = Bool(value, "local", false);
                if (value.Mapping.TryGetValue("fields", out var selected))
                {
                    if (selected.Kind != ConfigurationValueKind.Sequence) Unsupported();
                    fields = Strings(selected);
                    if (fields.Length > 16 || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length || fields.Any(field => field is not ("title" or "url" or "original_url" or "guid" or "imdb_id" or "tmdb_id" or "trakt_movie_id"))) Unsupported();
                }
            }, true);
            Check("retry_failed", "Filter", 255, () =>
            {
                if (!options.TryGetValue("retry_failed", out var value)) return;
                if (value.Kind == ConfigurationValueKind.Boolean) { retry = Boolean(value); return; }
                var policy = RetryPolicy(value);
                maxRetries = policy.MaxRetries; retrySeconds = policy.Seconds; exponential = policy.Exponential;
            }, true);
            if (options.TryGetValue("seen_movies", out var movie))
                Check("seen_movies", "Filter", -255, () =>
                {
                    movies = true; string matching = "loose", scope = "global";
                    if (movie.Kind == ConfigurationValueKind.String) matching = Text(movie);
                    else
                    {
                        Map(movie, "matching", "scope"); if (movie.Mapping.TryGetValue("matching", out var m)) matching = Text(m);
                        if (movie.Mapping.TryGetValue("scope", out var s)) scope = Text(s);
                    }
                    if (matching is not ("strict" or "loose") || scope is not ("global" or "local")) Unsupported();
                    strictMovies = matching == "strict"; localMovies = scope == "local";
                }, true);
            bool filesystemConfigured = options.TryGetValue("exists_series", out var filesystem);
            bool filesystemSupported = filesystemConfigured && ValidFilesystemOptions(filesystem!);
            if (filesystemConfigured && !(filesystemSupported && request.FilesystemInventorySupplied))
            {
                Issue("exists_series", request.PreferBestSeriesRelease && !filesystemSupported ? "unsupported-plugin-configuration" : "filesystem-adapter-unavailable", "synthetic-filesystem-context", true);
                capabilities.Add(new("exists_series", "Filter", -1, false, false, false, "unsupported-runtime-path-semantics"));
            }
            if (seen && retry && request.EarlyFilterOrder is not ("seen-first" or "retry-first"))
                Issue("runtime", "equal-priority-order-required", "explicit-context", true);
            if (request.EarlyFilterOrder is not (null or "seen-first" or "retry-first")) Issue("runtime", "invalid-order-context", "explicit-context", true);
            if (metadataBlocked) { quality = []; content = null; seriesName = null; seriesOptions = null; episodeAcceptance = null; seriesRules = []; }
            capabilities.Add(new("template", "Prepare", 257, true, true, false, "template-control-and-merge-only"));
            if (options.ContainsKey("transmission"))
            {
                capabilities.Add(new("transmission", "Download", 120, false, false, false, "effects-disabled-schema-unverified"));
                capabilities.Add(new("transmission", "Output", 135, false, false, false, "effects-disabled-schema-unverified"));
            }
            foreach (var effect in new[] { "notify", "email" }.Where(options.ContainsKey))
                capabilities.Add(new(effect, "Output", 0, false, false, false, "effects-disabled-schema-unverified"));
            return new(new(metadata, quality, seriesName, seriesOptions, content, [], "private-preview", episodeAcceptance, seriesRules, request.PreferBestSeriesRelease)
                { ImdbWatchlistIds = watchlists.Count > 0 && request.ImdbWatchlistIds is { Count: <= 5000 } ids && !issues.Any(i => i.Plugin == "crossmatch") ? ids : null, WatchlistAction = watchlistAction },
                new(request.TaskId, seen, local, fields, movies, strictMovies, localMovies, retry, maxRetries, retrySeconds,
                    exponential, request.EarlyFilterOrder ?? "seen-first", null, false, null, false, false, null, false), rss,
                issues.AsReadOnly(), capabilities.AsReadOnly(), metadataBlocked, options.ContainsKey("transmission"),
                options.ContainsKey("notify") || options.ContainsKey("email"), seen || movies || retry || episodeAcceptance is not null || seriesRules.Any(r => r.Acceptance is not null),
                Enumerable.Range(1, quality.Length).Select(i => "Q" + i).ToArray(), filesystemConfigured, filesystemSupported, watchlists.Count > 0 ? watchlists.AsReadOnly() : null);

            bool Check(string plugin, string phase, int priority, Action validate, bool state = false)
            {
                cancellation.ThrowIfCancellationRequested();
                try { validate(); capabilities.Add(new(plugin, phase, priority, true, true, state, "supported-closed-subset")); return true; }
                catch (UnsupportedOption)
                {
                    Issue(plugin, "unsupported-plugin-configuration", "schema-or-capability", true);
                    capabilities.Add(new(plugin, phase, priority, false, false, state, "unsupported-plugin-configuration"));
                    if (plugin == "rss" || plugin == "metainfo_quality") metadataBlocked = true;
                    // Never leave partially assigned state rules enabled.
                    if (plugin == "seen") seen = false; if (plugin == "seen_movies") movies = false; if (plugin == "retry_failed") retry = false;
                    return false;
                }
            }
            void Issue(string plugin, string code, string dependency, bool blocks) => issues.Add(new(plugin, code, dependency, blocks));
        }

        private static bool HasMovieEvidence(DecisionPreviewRequest request, RssOptions rss, CancellationToken cancellation)
        {
            if (request.MovieIds is not { Count: > 0 } evidence) return false;
            if (request.Input.Entries is { } entries)
                return entries.Select((entry, index) => (entry, id: "E" + (index + 1)))
                    .Any(p => p.entry is { Title.Length: > 0, Url.Length: > 0 } && Usable(p.id,
                        field => p.entry.Metadata.TryGetValue(field, out var atom) ? atom.Text ?? atom.Integer.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
            if (request.Input.Feed is not { } bytes) return false;
            var parsed = OfflineRssParser.Parse(bytes, rss, request.IsolateMalformedItems ? RssLimits.Feed
                : new(MaxEntries: 256, MaxItems: 256, MaxTextLength: 1024), cancellation);
            return parsed.Status == RssStatus.Success && parsed.Entries.Where(entry => entry.Defect is null).Select(entry => (entry, id: "E" + entry.Id))
                .Any(p => Usable(p.id, field => p.entry.Fields.TryGetValue(field, out var value)
                    ? value.Text ?? value.Integer?.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));

            bool Usable(string id, Func<string, string?> own)
            {
                cancellation.ThrowIfCancellationRequested();
                return request.MovieIdentityConflicts?.Contains(id) != true && evidence.GetValueOrDefault(id) is { Count: > 0 and <= 3 } ids &&
                    ids.All(p => MovieIdentifiers.IsValid(p.Key, p.Value) &&
                        (!MovieIdentifiers.IsValid(p.Key, own(p.Key)) || own(p.Key) == p.Value));
            }
        }

        /// <summary>The retry policy of a task, shared with the native failure records.</summary>
        internal static (int Seconds, int MaxRetries, bool Exponential) RetryPolicy(ConfigurationValue value)
        {
            Map(value, "retry_time", "max_retries", "retry_time_multiplier");
            int maxRetries = value.Mapping.TryGetValue("max_retries", out var max) ? Integer(max, 0, 100) : 3;
            int retrySeconds = 3600;
            if (value.Mapping.TryGetValue("retry_time", out var interval))
            {
                var match = Regex.Match(Text(interval), "^([0-9]{1,7}) (second|minute|hour|day|week)s?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                if (!match.Success) Unsupported();
                var seconds = long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) *
                    (match.Groups[2].Value switch { "minute" => 60L, "hour" => 3600L, "day" => 86400L, "week" => 604800L, _ => 1L });
                if (seconds > 2592000) Unsupported(); retrySeconds = (int)seconds;
            }
            // Actual object-schema default 1.5 is numeric; prepare_config maps it to 1.
            bool exponential = value.Mapping.TryGetValue("retry_time_multiplier", out var multiplier) && multiplier.Kind == ConfigurationValueKind.Boolean && Boolean(multiplier);
            if (value.Mapping.TryGetValue("retry_time_multiplier", out multiplier) && multiplier.Kind != ConfigurationValueKind.Boolean &&
                (multiplier.Kind is not (ConfigurationValueKind.Integer or ConfigurationValueKind.Float) || ((double?)multiplier.IntegerValue ?? multiplier.FloatValue) < 0)) Unsupported();
            return (retrySeconds, maxRetries, exponential);
        }

        internal static bool ValidFilesystemOptions(ConfigurationValue value)
        {
            bool Paths(ConfigurationValue v) => v.Kind == ConfigurationValueKind.String
                ? v.StringValue is { Length: > 0 and <= 4096 } text && !text.Any(char.IsControl)
                : v.Kind == ConfigurationValueKind.Sequence && v.Items.Count is > 0 and <= 64 && v.Items.All(p => p.Kind == ConfigurationValueKind.String && Paths(p));
            if (value.Kind != ConfigurationValueKind.Mapping) return Paths(value);
            if (value.Mapping.Keys.Any(k => k is not ("path" or "recursive" or "allow_different_qualities")) || !value.Mapping.TryGetValue("path", out var path) || !Paths(path)) return false;
            if (value.Mapping.TryGetValue("recursive", out var recursive) && recursive.Kind != ConfigurationValueKind.Boolean) return false;
            return !value.Mapping.TryGetValue("allow_different_qualities", out var quality) || quality.Kind == ConfigurationValueKind.Boolean || quality.Kind == ConfigurationValueKind.String && quality.StringValue == "better";
        }

        private static void Map(ConfigurationValue value, params string[] keys)
        { if (value.Kind != ConfigurationValueKind.Mapping || value.Mapping.Keys.Any(key => !keys.Contains(key, StringComparer.Ordinal))) Unsupported(); }
        private static ConfigurationValue Required(ConfigurationValue value, string key) => value.Mapping.TryGetValue(key, out var item) ? item : throw new UnsupportedOption();
        private static void Url(ConfigurationValue value)
        { if (!Uri.TryCreate(Text(value), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) Unsupported(); }
        private static string Text(ConfigurationValue value)
        { if (value.Kind != ConfigurationValueKind.String || value.StringValue is not { Length: > 0 and <= 4096 }) Unsupported(); return value.StringValue!; }
        private static string Ascii(string value)
        { if (value.Length is 0 or > 128 || value.Any(c => c > 127 || char.IsControl(c))) Unsupported(); return value; }
        private static bool Boolean(ConfigurationValue value) => value.Kind == ConfigurationValueKind.Boolean ? value.BooleanValue!.Value : throw new UnsupportedOption();
        private static bool Bool(ConfigurationValue map, string key, bool fallback) => map.Mapping.TryGetValue(key, out var value) ? Boolean(value) : fallback;
        private static bool? OptionalBool(ConfigurationValue map, string key) => map.Mapping.TryGetValue(key, out var value) ? Boolean(value) : null;
        private static int Integer(ConfigurationValue value, long min, long max)
        { if (value.Kind != ConfigurationValueKind.Integer || value.IntegerValue < min || value.IntegerValue > max) Unsupported(); return (int)value.IntegerValue!.Value; }
        private static string[] Strings(ConfigurationValue value, bool ascii = false)
        {
            var values = value.Kind == ConfigurationValueKind.Sequence ? value.Items.Select(Text).ToArray() : [Text(value)];
            if (values.Length is < 1 or > 32) Unsupported();
            return ascii ? values.Select(Ascii).ToArray() : values;
        }
        private static void Unsupported() => throw new UnsupportedOption();
        private sealed class UnsupportedOption : Exception;
    }
}
