using System.Collections.ObjectModel;

namespace FlexGet.Rss
{
    public enum RssStatus { Success, Invalid, Unsupported, Cancelled, LimitExceeded }
    public enum RssDiagnosticCode
    {
        MissingTitle, MissingUrl, NonTextField, MalformedXml, UnsupportedFeed, UnsupportedStructure,
        UnsupportedHtml, UnsupportedDate, UnsupportedEncoding, UnsupportedConfiguration, UnsupportedMetadata,
        InvalidLimits, InputLimit, NodeLimit, DepthLimit, TextLimit, EntryLimit, WorkLimit, OutputLimit, Cancellation
    }
    public enum RssValueKind { String, Integer, Timestamp, Strings }
    public sealed record RssDiagnostic(RssDiagnosticCode Code, int? Item = null);
    public sealed record RssFieldMap(string Source, string Destination);
    public sealed record RssOptions(string TitleField = "title", string[]? LinkFields = null,
        RssFieldMap[]? OtherFields = null, bool GroupLinks = false, bool Filename = true,
        bool AllEntries = true, bool Ascii = false, bool Escape = false);
    public sealed record RssLimits(int MaxBytes = 1_048_576, int MaxNodes = 50_000, int MaxDepth = 64,
        int MaxItems = 1000, int MaxEntries = 1000, int MaxTextLength = 16_384,
        int MaxOperations = 200_000, int MaxOutputBytes = 1_048_576, int MaxDiagnostics = 1024,
        int MaxDescriptiveLength = 65_536, bool IsolateItems = false)
    {
        /// <summary>The entries of one task feed. Every later stage is bounded to hold this many.</summary>
        public const int FeedEntries = 500;
        public const int FeedBytes = 2 * 1_048_576;

        /// <summary>
        /// The budget of a task feed. One item that cannot be used keeps its position and says
        /// why; anything that concerns the document or exceeds a bound refuses the whole feed.
        /// Description, author and content have their own bound: nothing identifies a release
        /// by them.
        /// </summary>
        public static RssLimits Feed { get; } = new(MaxBytes: FeedBytes, MaxItems: FeedEntries, MaxEntries: FeedEntries,
            MaxTextLength: 1024, MaxOperations: 1_000_000, MaxOutputBytes: 4_194_304, MaxDiagnostics: 4096, IsolateItems: true);
    }

    /// <summary>Immutable supplied-feed data, not a redacted log or execution entry.</summary>
    public sealed class RssValue
    {
        public RssValueKind Kind { get; }
        public string? Text { get; }
        public long? Integer { get; }
        public DateTimeOffset? Timestamp { get; }
        public IReadOnlyList<string> Strings { get; }
        internal RssValue(string text) { Kind = RssValueKind.String; Text = text; Strings = Array.AsReadOnly(Array.Empty<string>()); }
        internal RssValue(long number) { Kind = RssValueKind.Integer; Integer = number; Strings = Array.AsReadOnly(Array.Empty<string>()); }
        internal RssValue(DateTimeOffset time) { Kind = RssValueKind.Timestamp; Timestamp = time; Strings = Array.AsReadOnly(Array.Empty<string>()); }
        internal RssValue(IEnumerable<string> strings) { Kind = RssValueKind.Strings; Strings = Array.AsReadOnly(strings.ToArray()); }
    }

    public sealed class RssEntry
    {
        public int Id { get; }
        public IReadOnlyDictionary<string, RssValue> Fields { get; }
        /// <summary>
        /// Why this item cannot be used, or null. Such an entry only holds its position, and
        /// its title when that much is readable.
        /// </summary>
        public string? Defect { get; init; }
        public string Title => Defect is null ? Fields["title"].Text! : Fields.TryGetValue("title", out var title) ? title.Text! : "";
        public string Url => Defect is null ? Fields["url"].Text! : "";
        internal RssEntry(int id, Dictionary<string, RssValue> fields)
        { Id = id; Fields = new ReadOnlyDictionary<string, RssValue>(fields); }
    }
    public sealed record RssResult(RssStatus Status, IReadOnlyList<RssEntry> Entries,
        IReadOnlyList<RssDiagnostic> Diagnostics, int SourceItems, int SkippedItems);
}
