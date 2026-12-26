using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace FlexGet.Rss
{
    internal sealed class RssFailure(RssStatus status, RssDiagnosticCode code) : Exception
    { internal RssStatus Status { get; } = status; internal RssDiagnosticCode Code { get; } = code; }

    internal sealed class Budget(RssLimits limits, CancellationToken cancellation)
    {
        private static readonly Encoding StrictLatin = Encoding.GetEncoding("iso-8859-1", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        internal RssLimits Limits { get; } = limits;
        private int operations;
        internal void Step()
        { cancellation.ThrowIfCancellationRequested(); if (++operations > Limits.MaxOperations) Limit(RssDiagnosticCode.WorkLimit); }
        /// <summary>Text of the document as a whole, before any item is looked at.</summary>
        internal void Document(string value)
        {
            if (!Limits.IsolateItems) { Text(value); return; }
            // The document is bounded by its size; each item bounds its own text.
            Step(); _ = StrictUtf8.GetByteCount(value);
        }
        /// <summary>Text nothing identifies a release by.</summary>
        internal void Descriptive(string value)
        {
            if (!Limits.IsolateItems) { Text(value); return; }
            Step(); if (value.Length > Limits.MaxDescriptiveLength) Limit(RssDiagnosticCode.TextLimit); _ = StrictUtf8.GetByteCount(value);
        }
        internal void Text(string value)
        {
            Step();
            if (value.Length > Limits.MaxTextLength)
            {
                // In an isolated feed it is the item that is refused, never the text cut short.
                if (Limits.IsolateItems) Unsupported(RssDiagnosticCode.TextLimit);
                Limit(RssDiagnosticCode.TextLimit);
            }
            _ = StrictUtf8.GetByteCount(value);
            // feedparser repairs mojibake and maps C1/Windows-1252 text. Do not silently approximate those repairs.
            if (value.Any(c => c is >= '\u007f' and <= '\u009f')) Unsupported(RssDiagnosticCode.UnsupportedMetadata);
            try
            {
                if (StrictUtf8.GetString(StrictLatin.GetBytes(value)) != value) Unsupported(RssDiagnosticCode.UnsupportedMetadata);
            }
            catch (EncoderFallbackException) { }
            catch (DecoderFallbackException) { }
        }
        internal static void Limit(RssDiagnosticCode code) => throw new RssFailure(RssStatus.LimitExceeded, code);
        internal static void Unsupported(RssDiagnosticCode code) => throw new RssFailure(RssStatus.Unsupported, code);
    }

    internal sealed class RawItem
    {
        internal Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
        // Movie identity validation must see surrounding whitespace rather than a repaired ID.
        internal Dictionary<string, string> UntrimmedFields { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> NonText { get; } = new(StringComparer.Ordinal);
        internal List<Dictionary<string, string>> Enclosures { get; } = [];
        internal List<string> Contents { get; } = [];
        internal string? Get(string name) => Fields.GetValueOrDefault(Key(name));
        internal string? GetUntrimmed(string name) => UntrimmedFields.GetValueOrDefault(Key(name)) ?? Get(name);
        private static string Key(string name) => name switch
        { "guid" => "id", "description" => "summary", "date" or "modified" => "updated", "issued" => "published", "copyright" => "rights", "tagline" => "subtitle", "url" => "href", _ => name };
    }

    internal static partial class FeedData
    {
        internal const string Atom = "http://www.w3.org/2005/Atom";
        private const string Dc = "http://purl.org/dc/elements/1.1/";
        private const string Content = "http://purl.org/rss/1.0/modules/content/";

        internal static XElement Read(byte[] bytes, Budget budget)
        {
            var prefix = bytes.AsSpan(0, Math.Min(bytes.Length, 512));
            var header = bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe ? Encoding.Unicode.GetString(prefix) :
                bytes.Length >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff ? Encoding.BigEndianUnicode.GetString(prefix) : Encoding.UTF8.GetString(prefix);
            var encoding = EncodingDeclaration().Match(header);
            if (encoding.Success && encoding.Groups[1].Value.ToLowerInvariant() is not
                ("utf-8" or "utf8" or "utf-16" or "utf-16le" or "utf-16be" or "iso-8859-1" or "us-ascii" or "ascii"))
                Budget.Unsupported(RssDiagnosticCode.UnsupportedEncoding);
            using var stream = new MemoryStream(bytes, false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                CheckCharacters = true,
                MaxCharactersInDocument = budget.Limits.MaxBytes,
                MaxCharactersFromEntities = 1024,
                IgnoreComments = false,
                IgnoreProcessingInstructions = false
            });
            XElement? root = null; var stack = new Stack<XElement>(); var nodes = 0;
            while (reader.Read())
            {
                budget.Step();
                if (++nodes > budget.Limits.MaxNodes) Budget.Limit(RssDiagnosticCode.NodeLimit);
                if (reader.Depth > budget.Limits.MaxDepth) Budget.Limit(RssDiagnosticCode.DepthLimit);
                if (reader.NodeType == XmlNodeType.Element)
                {
                    var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                    if (reader.HasAttributes)
                    {
                        while (reader.MoveToNextAttribute())
                        {
                            budget.Step(); budget.Document(reader.Value);
                            if (++nodes > budget.Limits.MaxNodes) Budget.Limit(RssDiagnosticCode.NodeLimit);
                            var name = reader.Prefix == "xmlns" ? XNamespace.Xmlns + reader.LocalName :
                                reader.Name == "xmlns" ? XName.Get("xmlns") : XName.Get(reader.LocalName, reader.NamespaceURI);
                            element.Add(new XAttribute(name, reader.Value));
                        }
                        reader.MoveToElement();
                    }
                    if (stack.TryPeek(out var parent)) parent.Add(element); else root = element;
                    if (!reader.IsEmptyElement) stack.Push(element);
                }
                else if (reader.NodeType == XmlNodeType.EndElement) stack.Pop();
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                {
                    budget.Document(reader.Value);
                    if (stack.TryPeek(out var parent)) parent.Add(new XText(reader.Value));
                }
            }
            return root ?? throw new RssFailure(RssStatus.Invalid, RssDiagnosticCode.MalformedXml);
        }

        internal static IReadOnlyList<XElement> Items(XElement root, Budget budget)
        {
            IEnumerable<XElement> entries;
            XName itemName;
            if (root.Name == XName.Get("rss") && (string?)root.Attribute("version") is "2.0" or "0.91")
            {
                var channels = root.Elements("channel").ToArray();
                if (channels.Length != 1) { Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure); return []; }
                entries = channels[0].Elements("item"); itemName = "item";
            }
            else if (root.Name == XName.Get("feed", Atom))
            { entries = root.Elements(XName.Get("entry", Atom)); itemName = XName.Get("entry", Atom); }
            else { Budget.Unsupported(RssDiagnosticCode.UnsupportedFeed); return []; }
            var result = entries.ToArray();
            if (result.Length > budget.Limits.MaxItems) Budget.Limit(RssDiagnosticCode.EntryLimit);
            var actual = 0;
            foreach (var element in root.Descendants())
            {
                budget.Step();
                if (element.Name.LocalName.Equals(itemName.LocalName, StringComparison.OrdinalIgnoreCase) && element.Name != itemName)
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                if (element.Name == itemName) actual++;
            }
            if (actual != result.Length) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
            return result;
        }

        internal static RawItem Parse(XElement item, Budget budget)
        {
            var result = new RawItem(); var atom = item.Name.NamespaceName == Atom;
            var sawSummary = false;
            foreach (var child in item.Elements())
            {
                budget.Step(); var local = child.Name.LocalName.ToLowerInvariant(); var ns = child.Name.NamespaceName;
                foreach (var attribute in child.Attributes().Where(attribute => attribute.Name.NamespaceName == ""))
                {
                    budget.Step(); var name = attribute.Name.LocalName; var lower = name.ToLowerInvariant();
                    if (lower is "url" or "href" or "length" or "type" or "rel" or "src" && name != lower ||
                        lower == "ispermalink" && (name != "isPermaLink" || atom))
                        Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                }
                if (!atom && ns == Atom) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                if ((!atom && ns == "" && local == "enclosure") || atom && ns == Atom && local == "link")
                {
                    if (child.HasElements) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                    if (atom && child.Attribute("href") is null) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                    var relation = atom ? ((string?)child.Attribute("rel") ?? "alternate") : "enclosure";
                    if (relation == "enclosure")
                    {
                        var enclosure = new Dictionary<string, string>(StringComparer.Ordinal);
                        var href = (string?)child.Attribute(atom ? "href" : "url");
                        if (href is not null && href != href.Trim()) Budget.Unsupported(RssDiagnosticCode.UnsupportedMetadata);
                        if (!string.IsNullOrEmpty(href) || atom && href is not null) enclosure["href"] = Resolve(child, href!, budget);
                        if (child.Attribute("length") is { } length) enclosure["length"] = length.Value;
                        if (child.Attribute("type") is { } type) enclosure["type"] = type.Value;
                        else if (atom) enclosure["type"] = "text/html";
                        result.Enclosures.Add(enclosure);
                    }
                    else if (atom && relation == "alternate" && ContentType((string?)child.Attribute("type") ?? "text/html") is "text/html" or "application/xhtml+xml")
                        Put("link", Resolve(child, ((string?)child.Attribute("href") ?? "").Trim(), budget));
                    continue;
                }
                if (atom && ns == Atom && local == "author")
                {
                    if (child.Elements().Any(e => e.Name != XName.Get("name", Atom) && e.Name != XName.Get("email", Atom)) ||
                        !child.HasElements && child.Value.Trim().Length != 0)
                        Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                    var names = child.Elements(XName.Get("name", Atom)).ToArray();
                    var emails = child.Elements(XName.Get("email", Atom)).ToArray();
                    if (names.Length > 1 || emails.Length > 1 || names.Any(e => e.HasElements) || emails.Any(e => e.HasElements))
                        Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                    var name = names.FirstOrDefault()?.Value.Trim() ?? ""; var email = emails.FirstOrDefault()?.Value.Trim() ?? "";
                    Put("author", email.Length == 0 ? name : name.Length == 0 ? email : name + " (" + email + ")");
                    continue;
                }
                if (child.HasElements) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                if (!atom && ns == "" && local is "title" or "description" && child.Attribute("type") is not null)
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                var value = child.Value.Trim();
                var descriptive = !atom && ns == "" && local == "description" || atom && ns == Atom && local is "summary" or "content" ||
                    ns == Content && local == "encoded" || ns == Dc && local == "creator";
                if (!descriptive) budget.Text(value);
                else if (budget.Limits.IsolateItems && value.Length > budget.Limits.MaxDescriptiveLength)
                    continue; // Left out whole, never cut.
                else budget.Descriptive(value);
                var key = local;
                if (ns == Dc && local is not ("creator" or "date" or "title")) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                if (!atom && ns == "" && local is "content" or "summary" or "updated" or "published" or "date" or "issued" or "modified" or "rights" or "source" or "creator" or "subtitle" or "copyright")
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                if (ns == Dc) key = local switch { "creator" => "author", "date" => "updated", "title" => "title", _ => "dc_" + local };
                else if (ns != "" && ns != Atom && ns != Content)
                {
                    var prefix = child.GetPrefixOfNamespace(child.Name.Namespace);
                    if (string.IsNullOrEmpty(prefix)) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                    key = prefix!.ToLowerInvariant() + "_" + local;
                }
                if (!atom && ns == "" && local == "guid")
                {
                    key = "id";
                    if (((string?)child.Attribute("isPermaLink") ?? "true") == "true") value = Resolve(child, value, budget);
                }
                if (atom && ns == Atom && local == "id") value = Resolve(child, value, budget);
                if (!atom && ns == "" && local == "pubdate") key = "published";
                if (child.Value != value) result.UntrimmedFields[key] = child.Value;
                if ((!atom && ns == "" && local == "description") || atom && ns == Atom && local == "summary")
                {
                    var html = !atom || ContentType((string?)child.Attribute("type") ?? "text") == "text/html";
                    if (atom && ContentType((string?)child.Attribute("type") ?? "text") is not ("text/plain" or "text/html"))
                        Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
                    Put("summary", html ? Description(value, budget) : value); sawSummary = true; continue;
                }
                if (ns == Content && local == "encoded" || atom && ns == Atom && local == "content")
                {
                    if (child.Attribute("src") is not null) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                    var type = ContentType((string?)child.Attribute("type") ?? (atom ? "text" : "html"));
                    if (type is not ("text/plain" or "text/html")) Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
                    result.Contents.Add(type == "text/html" ? Description(value, budget) : value);
                    continue;
                }
                if (key == "title")
                {
                    var type = ContentType((string?)child.Attribute("type") ?? (atom ? "text" : "html"));
                    if (type is not ("text/plain" or "text/html")) Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
                    value = type == "text/html" ? Html(value, budget) : value;
                }
                if (key == "category") { result.NonText.Add("tags"); continue; }
                if (key == "link")
                {
                    value = Resolve(child, value, budget);
                    // feedparser's RSS link-text query repair; Atom href attributes do not use this path.
                    value = LinkReference().Replace(value.Replace("&amp;", "&", StringComparison.Ordinal), "&$1");
                }
                Put(key, value);
            }
            if (!sawSummary && result.Contents.Count != 0) result.Fields["summary"] = result.Contents[0];
            if (!result.Fields.ContainsKey("link") && result.Fields.TryGetValue("id", out var id))
            {
                var guid = item.Elements().FirstOrDefault(e => e.Name.NamespaceName == "" && e.Name.LocalName == "guid");
                if (atom || ((string?)guid?.Attribute("isPermaLink") ?? "true") == "true")
                    result.Fields["link"] = id;
            }
            if (result.Enclosures.Count != 0) result.NonText.Add("enclosures");
            if (result.Fields.ContainsKey("link")) result.NonText.Add("links");
            if (result.Fields.ContainsKey("title")) result.NonText.Add("title_detail");
            if (result.Fields.ContainsKey("author")) result.NonText.Add("author_detail");
            if (result.Fields.ContainsKey("author")) result.NonText.Add("authors");
            if (sawSummary) result.NonText.Add("summary_detail");
            if (result.Fields.ContainsKey("published")) result.NonText.Add("published_parsed");
            if (result.Fields.ContainsKey("updated")) result.NonText.Add("updated_parsed");
            return result;

            void Put(string key, string value)
            {
                if (!result.Fields.TryAdd(key, value)) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
            }
        }

        private static string Resolve(XElement element, string value, Budget budget)
        {
            string? basis = null;
            foreach (var ancestor in element.AncestorsAndSelf().Reverse())
            {
                budget.Step();
                var local = (string?)ancestor.Attribute(XNamespace.Xml + "base");
                if (local is null) continue;
                if (basis is null) basis = local;
                else if (Uri.TryCreate(basis, UriKind.Absolute, out var absolute)) basis = new Uri(absolute, local).OriginalString;
                else Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
            }
            if (basis is null || value.Length == 0) return value;
            if (!Uri.TryCreate(basis, UriKind.Absolute, out var baseUri)) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
            if (AbsoluteScheme().IsMatch(value))
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out var absolute)) Budget.Unsupported(RssDiagnosticCode.UnsupportedStructure);
                var colon = value.IndexOf(':');
                return absolute!.Scheme == baseUri!.Scheme ? value[..colon].ToLowerInvariant() + value[colon..] : value;
            }
            return new Uri(baseUri!, value).OriginalString;
        }

        private static string ContentType(string value) => value.ToLowerInvariant() switch
        { "text" or "plain" => "text/plain", "html" => "text/html", "xhtml" => "application/xhtml+xml", var other => other };

        internal static string DecodeHtml(string value) => HtmlReference().Replace(value, match =>
        {
            var name = match.Groups[1].Value;
            if (name.StartsWith("#x", StringComparison.Ordinal)) return Scalar(int.Parse(name[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            if (name.StartsWith('#')) return Scalar(int.Parse(name[1..], CultureInfo.InvariantCulture));
            return name == "apos" ? match.Value : WebUtility.HtmlDecode("&" + name + ";") is var decoded && decoded != "&" + name + ";" ? decoded : match.Value;
        });

        private static string Scalar(int code)
        {
            if (!Rune.IsValid(code) || code is < 32 or >= 0x7f and <= 0x9f) Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
            return char.ConvertFromUtf32(code);
        }

        /// <summary>
        /// A description outside the formatting subset keeps its exact source text in an
        /// isolated feed: it is only searched for identifiers.
        /// </summary>
        private static string Description(string value, Budget budget)
        {
            try { return Html(value, budget); }
            catch (Exception e) when (budget.Limits.IsolateItems && e is RssFailure or FormatException or OverflowException or ArgumentException) { return value; }
        }

        private static string Html(string value, Budget budget)
        {
            // Verified balanced, attribute-free formatting subset. Never guess full feedparser sanitization.
            foreach (Match reference in HtmlReference().Matches(value))
            {
                budget.Step(); var name = reference.Groups[1].Value;
                if (name.StartsWith('#')) _ = DecodeHtml(reference.Value);
                else if (reference.Value.EndsWith(";", StringComparison.Ordinal) && name != "apos" && WebUtility.HtmlDecode("&" + name + ";") == "&" + name + ";")
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
            }
            var tags = new Stack<string>(); var builder = new StringBuilder(); var offset = 0;
            foreach (Match tag in HtmlTag().Matches(value))
            {
                budget.Step(); builder.Append(value.AsSpan(offset, tag.Index - offset));
                var name = tag.Groups[2].Value.ToLowerInvariant();
                if (name is not ("p" or "b" or "i" or "em" or "strong" or "div" or "span" or "ul" or "ol" or "li" or "br" or "pre" or "code" or "blockquote"))
                    Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
                var closing = tag.Groups[1].Value == "/";
                if (name == "br" && !closing) builder.Append("<br />");
                else if (closing)
                {
                    if (!tags.TryPop(out var previous) || previous != name) Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
                    builder.Append("</" + name + ">");
                }
                else
                {
                    if (tag.Groups[3].Value == "/") Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
                    if (tags.Count >= budget.Limits.MaxDepth) Budget.Limit(RssDiagnosticCode.DepthLimit);
                    tags.Push(name); builder.Append("<" + name + ">");
                }
                offset = tag.Index + tag.Length;
            }
            builder.Append(value.AsSpan(offset));
            if (tags.Count != 0 || HtmlTag().Replace(value, "").Contains('<')) Budget.Unsupported(RssDiagnosticCode.UnsupportedHtml);
            return builder.ToString();
        }

        [GeneratedRegex("^\\uFEFF?<\\?xml\\s+[^?]*encoding\\s*=\\s*['\"]([^'\"]+)['\"]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex EncodingDeclaration();
        [GeneratedRegex("&(#(?:[0-9]+|x[0-9a-fA-F]+)|[\\w.:-]+);?", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex HtmlReference();
        [GeneratedRegex("<(/?)([A-Za-z]+)\\s*(/?)>", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex HtmlTag();
        [GeneratedRegex("&([A-Za-z0-9_]+);", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex LinkReference();
        [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex AbsoluteScheme();
    }
}
