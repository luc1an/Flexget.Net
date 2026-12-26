using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace FlexGet.Rss
{
    /// <summary>Closed in-memory RSS/Atom subset; no transports, caches, phases or plugin callbacks.</summary>
    public static partial class OfflineRssParser
    {
        public const string ProfileVersion = "rss-atom-subset-v1";
        public static RssResult Parse(ReadOnlySpan<byte> content, RssOptions? options = null,
            RssLimits? limits = null, CancellationToken cancellation = default)
        {
            var entries = new List<RssEntry>(); var diagnostics = new List<RssDiagnostic>();
            var count = 0; var skipped = 0; long output = 0;
            limits ??= new(); options ??= new();
            try
            {
                ValidateLimits(limits);
                var budget = new Budget(limits, cancellation); budget.Step();
                if (content.Length > limits.MaxBytes) Budget.Limit(RssDiagnosticCode.InputLimit);
                // Copy mutable option arrays and bytes before interpreting supplied data.
                if (options.LinkFields?.Length > 16 || options.OtherFields?.Length > 64)
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedConfiguration);
                var links = options.LinkFields?.ToArray(); var mappings = options.OtherFields?.ToArray() ?? [];
                if (!options.AllEntries || options.Ascii || options.Escape || links?.Length > 16 || mappings.Length > 64)
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedConfiguration);
                var titleField = Field(options.TitleField);
                if (links is not null) for (var i = 0; i < links.Length; i++) links[i] = Field(links[i]);
                string[] nonTextSources = ["content", "links", "enclosures", "tags", "authors", "title_detail", "summary_detail", "author_detail",
                    "published_parsed", "updated_parsed", "date_parsed", "modified_parsed", "issued_parsed"];
                if (nonTextSources.Contains(titleField) || links?.Any(nonTextSources.Contains) == true)
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedConfiguration);
                var fields = new Dictionary<string, string>(StringComparer.Ordinal)
                { ["guid"] = "guid", ["author"] = "author", ["description"] = "description", ["infohash"] = "torrent_info_hash",
                    ["imdb_id"] = "imdb_id", ["tmdb_id"] = "tmdb_id", ["trakt_movie_id"] = "trakt_movie_id" };
                foreach (var mapping in mappings)
                {
                    budget.Step(); if (mapping is null) Budget.Unsupported(RssDiagnosticCode.UnsupportedConfiguration);
                    var source = Field(mapping!.Source); var destination = Field(mapping.Destination, colon: false);
                    if (source == "content" && destination != "content" || destination == "location")
                        Budget.Unsupported(RssDiagnosticCode.UnsupportedConfiguration);
                    fields[source] = destination;
                }
                if (content.Length == 0) return Result(RssStatus.Success);
                var root = FeedData.Read(content.ToArray(), budget);
                var items = FeedData.Items(root, budget); count = items.Count;
                for (var index = 0; index < items.Count; index++)
                {
                    budget.Step(); var itemId = index + 1;
                    var before = entries.Count; string? readTitle = null;
                    try
                    {
                    var item = FeedData.Parse(items[index], budget);
                    var title = item.Get(titleField);
                    if (string.IsNullOrEmpty(title))
                    {
                        AddDiagnostic(RssDiagnosticCode.MissingTitle, itemId);
                        if (limits.IsolateItems) Defective("entry-title-missing", null); else skipped++;
                        continue;
                    }
                    if (title.Length <= limits.MaxTextLength) readTitle = title.Replace("\u200b", "", StringComparison.Ordinal);
                    title = title.Replace("\u200b", "", StringComparison.Ordinal);
                    if (item.Enclosures.Count > 1 && !options.GroupLinks)
                    {
                        foreach (var enclosure in item.Enclosures)
                        {
                            budget.Step();
                            if (!enclosure.ContainsKey("href")) continue;
                            var values = new Dictionary<string, RssValue>(StringComparer.Ordinal);
                            Enclose(values, enclosure, true); AddEntry(values);
                        }
                        continue;
                    }
                    var target = new Dictionary<string, RssValue>(StringComparer.Ordinal);
                    if (links is null)
                    {
                        if (item.Enclosures.Count == 1 && item.Enclosures[0].TryGetValue("href", out var enclosureUrl) && enclosureUrl.Length != 0)
                            Enclose(target, item.Enclosures[0], false);
                        else
                        {
                            foreach (var key in new[] { "link", "guid" })
                            {
                                budget.Step(); var value = item.Get(key);
                                if (!string.IsNullOrEmpty(value)) { Set(target, "url", new RssValue(value)); break; }
                            }
                        }
                    }
                    else
                    {
                        var urls = new List<string>();
                        foreach (var field in links)
                        {
                            budget.Step(); var value = item.Get(field);
                            if (string.IsNullOrEmpty(value)) continue;
                            if (!target.ContainsKey("url")) Set(target, "url", new RssValue(value));
                            Unique(urls, value, budget);
                        }
                        if (urls.Count != 0) target["urls"] = new(urls);
                    }
                    if (options.GroupLinks && item.Enclosures.Count != 0)
                    {
                        var urls = target.TryGetValue("urls", out var existing) ? existing.Strings.ToList() :
                            target.TryGetValue("url", out var first) ? [first.Text!] : new List<string>();
                        foreach (var enclosure in item.Enclosures)
                        {
                            budget.Step();
                            if (!enclosure.TryGetValue("href", out var href)) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                            if (!target.ContainsKey("url")) Set(target, "url", new RssValue(href!));
                            Unique(urls, href!, budget);
                        }
                        target["urls"] = new(urls);
                    }
                    if (!target.TryGetValue("url", out var url) || string.IsNullOrEmpty(url.Text))
                    {
                        AddDiagnostic(RssDiagnosticCode.MissingUrl, itemId);
                        if (limits.IsolateItems) Defective("entry-url-missing", readTitle); else skipped++;
                        continue;
                    }
                    AddEntry(target);

                    void AddEntry(Dictionary<string, RssValue> values)
                    {
                        budget.Step();
                        if (entries.Count >= limits.MaxEntries) Budget.Limit(RssDiagnosticCode.EntryLimit);
                        Set(values, "title", new RssValue(title));
                        foreach (var field in fields.ToArray())
                        {
                            budget.Step();
                            if (field.Key == "content" && item.Contents.Count != 0)
                            {
                                var contentText = new StringBuilder();
                                foreach (var part in item.Contents) { budget.Step(); contentText.Append(FeedData.DecodeHtml(part)); }
                                var combined = contentText.ToString(); budget.Descriptive(combined);
                                Set(values, field.Value, new RssValue(combined)); continue;
                            }
                            if (item.NonText.Contains(field.Key))
                            { fields.Remove(field.Key); AddDiagnostic(RssDiagnosticCode.NonTextField, itemId); continue; }
                            var value = field.Value is "imdb_id" or "tmdb_id" or "trakt_movie_id"
                                ? item.GetUntrimmed(field.Key) : item.Get(field.Key);
                            if (!string.IsNullOrEmpty(value))
                                Set(values, field.Value, new RssValue(Descriptive(field.Value) ? Decoded(value) : FeedData.DecodeHtml(value)));
                        }
                        var published = item.Get("published");
                        if (!string.IsNullOrEmpty(published))
                            try { values["rss_pubdate"] = new(Date(published)); }
                            // Nothing is decided from the date; an unreadable one is left out.
                            catch (Exception e) when (limits.IsolateItems && e is RssFailure or FormatException or ArgumentException) { }
                        foreach (var field in values)
                        {
                            budget.Step(); output += Encoding.UTF8.GetByteCount(field.Key) + 32;
                            if (field.Value.Text is { } text)
                            {
                                if (Descriptive(field.Key)) budget.Descriptive(text); else budget.Text(text);
                                output += Encoding.UTF8.GetByteCount(text);
                            }
                            foreach (var textItem in field.Value.Strings) { budget.Step(); budget.Text(textItem); output += Encoding.UTF8.GetByteCount(textItem); }
                            if (output > limits.MaxOutputBytes) Budget.Limit(RssDiagnosticCode.OutputLimit);
                        }
                        entries.Add(new(entries.Count + 1, values));
                    }

                    void Enclose(Dictionary<string, RssValue> values, Dictionary<string, string> enclosure, bool multiple)
                    {
                        Set(values, "url", new RssValue(enclosure["href"]));
                        long? size = null;
                        if (enclosure.TryGetValue("length", out var length))
                        {
                            var trimmed = length.Trim();
                            if (trimmed.Any(c => c > 127 && char.IsDigit(c))) Budget.Unsupported(RssDiagnosticCode.UnsupportedMetadata);
                            if (IntegerPattern().IsMatch(trimmed))
                            {
                                if (!long.TryParse(trimmed.Replace("_", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                                    Budget.Unsupported(RssDiagnosticCode.UnsupportedMetadata);
                                size = number;
                            }
                            else size = 0;
                            values["size"] = new(size.Value);
                        }
                        if (enclosure.TryGetValue("type", out var type)) values["type"] = new(type);
                        var path = enclosure["href"].Split('?', '#')[0];
                        var colonIndex = path.IndexOf(':');
                        if (colonIndex >= 0 && !path[..colonIndex].Contains('/')) path = path[(colonIndex + 1)..];
                        if (path.StartsWith("//", StringComparison.Ordinal))
                        { var slash = path.IndexOf('/', 2); path = slash >= 0 ? path[slash..] : ""; }
                        var basename = path[(path.LastIndexOf('/') + 1)..];
                        if (options.Filename && (size is not null and not 0 || multiple && basename.Length != 0)) values["filename"] = new(basename);
                    }
                    }
                    catch (Exception e) when (limits.IsolateItems && (e is RssFailure { Status: RssStatus.Unsupported } ||
                        e is FormatException or OverflowException or ArgumentException))
                    {
                        // This item only. What it had already produced is withdrawn.
                        entries.RemoveRange(before, entries.Count - before);
                        var code = e is RssFailure failed ? failed.Code : RssDiagnosticCode.UnsupportedMetadata;
                        AddDiagnostic(code, itemId);
                        Defective(code == RssDiagnosticCode.TextLimit ? "entry-field-too-long" : "entry-metadata-unsupported", readTitle);
                    }
                }
                return Result(RssStatus.Success);
            }
            catch (RssFailure failure) { AddFailure(failure.Code); return Result(failure.Status, success: false); }
            catch (OperationCanceledException) { AddFailure(RssDiagnosticCode.Cancellation); return Result(RssStatus.Cancelled, false); }
            catch (XmlException) { AddFailure(RssDiagnosticCode.MalformedXml); return Result(RssStatus.Invalid, false); }
            catch (Exception failure) when (failure is FormatException or OverflowException or ArgumentException)
            { AddFailure(RssDiagnosticCode.UnsupportedMetadata); return Result(RssStatus.Unsupported, false); }

            // A placeholder for an item that cannot be used, so no later entry changes position.
            void Defective(string defect, string? title)
            {
                if (entries.Count >= limits.MaxEntries) throw new RssFailure(RssStatus.LimitExceeded, RssDiagnosticCode.EntryLimit);
                var fields = new Dictionary<string, RssValue>(StringComparer.Ordinal);
                if (title is { Length: > 0 }) fields["title"] = new(title);
                entries.Add(new(entries.Count + 1, fields) { Defect = defect });
            }

            void AddDiagnostic(RssDiagnosticCode code, int item)
            {
                if (diagnostics.Count >= limits.MaxDiagnostics - 1) Budget.Limit(RssDiagnosticCode.WorkLimit);
                diagnostics.Add(new(code, item));
            }
            void AddFailure(RssDiagnosticCode code)
            {
                if (code == RssDiagnosticCode.InvalidLimits || limits.MaxDiagnostics is >= 1 and <= 4096 && diagnostics.Count < limits.MaxDiagnostics)
                    diagnostics.Add(new(code));
            }
            RssResult Result(RssStatus status, bool success = true) => new(status,
                Array.AsReadOnly(success ? entries.ToArray() : []), Array.AsReadOnly(diagnostics.ToArray()), count, skipped);
        }

        /// <summary>The fields nothing identifies a release by.</summary>
        public static bool Descriptive(string field) => field is "description" or "author" or "content";

        private static string Decoded(string value)
        {
            try { return FeedData.DecodeHtml(value); }
            catch (Exception e) when (e is RssFailure or FormatException or OverflowException or ArgumentException) { return value; }
        }

        private static void Set(Dictionary<string, RssValue> fields, string name, RssValue value)
        {
            if (name is "title" or "url")
            {
                if (value.Kind != RssValueKind.String) Budget.Unsupported(RssDiagnosticCode.UnsupportedMetadata);
                fields.TryAdd("original_" + name, value);
            }
            fields[name] = value;
        }

        private static void Unique(List<string> values, string value, Budget budget)
        {
            foreach (var existing in values) { budget.Step(); if (existing == value) return; }
            values.Add(value);
        }

        private static string Field(string? value, bool colon = true)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 128 || !FieldPattern().IsMatch(value))
                Budget.Unsupported(RssDiagnosticCode.UnsupportedConfiguration);
            return colon ? value!.Replace(':', '_').ToLowerInvariant() : value!.ToLowerInvariant();
        }

        private static DateTimeOffset Date(string value)
        {
            var normalized = value.Trim();
            if (Regex.IsMatch(normalized, "[A-Za-z]{2,5}$", RegexOptions.CultureInvariant) &&
                !normalized.EndsWith(" GMT", StringComparison.Ordinal) && !normalized.EndsWith(" UTC", StringComparison.Ordinal) &&
                !normalized.EndsWith(" UT", StringComparison.Ordinal)) Budget.Unsupported(RssDiagnosticCode.UnsupportedDate);
            normalized = Regex.Replace(normalized, " (?:GMT|UTC|UT)$", " +00:00", RegexOptions.CultureInvariant);
            normalized = Regex.Replace(normalized, "([+-][0-9]{2})([0-9]{2})$", "$1:$2", RegexOptions.CultureInvariant);
            if (Regex.IsMatch(normalized, "\\.[0-9]{7}", RegexOptions.CultureInvariant)) Budget.Unsupported(RssDiagnosticCode.UnsupportedDate);
            string[] formats = ["ddd, dd MMM yyyy HH:mm:ss zzz", "ddd, d MMM yyyy HH:mm:ss zzz", "dd MMM yyyy HH:mm:ss zzz", "d MMM yyyy HH:mm:ss zzz",
                "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFK", "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFF"];
            if (!DateTimeOffset.TryParseExact(normalized, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result))
                Budget.Unsupported(RssDiagnosticCode.UnsupportedDate);
            return result;
        }

        private static void ValidateLimits(RssLimits limits)
        {
            if (limits.MaxBytes < 1 || limits.MaxBytes > (limits.IsolateItems ? 4_194_304 : 1_048_576) ||
                limits.MaxDescriptiveLength is < 1 or > 1_048_576 || limits.MaxNodes is < 1 or > 50_000 || limits.MaxDepth is < 1 or > 64 ||
                limits.MaxItems is < 0 or > 10_000 || limits.MaxEntries is < 0 or > 10_000 || limits.MaxTextLength is < 1 or > 65_536 ||
                limits.MaxOperations is < 1 or > 1_000_000 || limits.MaxOutputBytes is < 1 or > 4_194_304 || limits.MaxDiagnostics is < 1 or > 4096)
                throw new RssFailure(RssStatus.Invalid, RssDiagnosticCode.InvalidLimits);
        }

        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_:.-]*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex FieldPattern();
        [GeneratedRegex("^[+-]?[0-9](?:_?[0-9])*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex IntegerPattern();
    }
}
