using System.Globalization;
using System.Text;
using FlexGet.TemplateCompiler;

namespace FlexGet.Notifications
{
    /// <summary>The scope a notification template is rendered in.</summary>
    public enum NotificationScopeKind
    {
        /// <summary>The template of one entry notification, rendered with the values of one entry.</summary>
        Entry,
        /// <summary>The template of one task notification, rendered with the values of the whole task.</summary>
        Task
    }

    /// <summary>
    /// The values a notification template can render. The values are the ones upstream FlexGet
    /// exposes to an entry template: the title of the entry, the task name and the verified series
    /// identity of the candidate.
    /// </summary>
    public sealed record NotificationScope(string Task, string? Title = null, string? SeriesName = null,
        int? SeriesSeason = null, string? SeriesEpisode = null)
    {
        public override string ToString() => "NotificationScope";
    }

    /// <summary>
    /// A deliberately limited notification template. It understands exactly one construct, the
    /// <c>{{name}}</c> placeholder, and it is not a general template engine. A template that uses
    /// a Jinja statement block is rejected instead of being rendered into something that looks
    /// like a delivered notification.
    /// </summary>
    public sealed class NotificationTemplate
    {
        /// <summary>The longest supported template.</summary>
        public const int MaximumLength = 4096;

        /// <summary>
        /// True when the text contains a template expression. A notifier option that contains one
        /// is never delivered literally: the upstream notification framework renders the options
        /// of a notifier against the scope of the entry, and this runtime does not.
        /// </summary>
        public static bool HasTemplateExpression(string text) =>
            text.Contains("{{", StringComparison.Ordinal) ||
            text.Contains("{%", StringComparison.Ordinal) ||
            text.Contains("{#", StringComparison.Ordinal);

        /// <summary>
        /// True when the value or any value nested in it contains a template expression. The
        /// whole tree is inspected: a notifier option can hide a templated value in a sequence,
        /// for example a list of recipients, and a check of the top level options alone would
        /// never see it. A value that is nested in a sequence or in a mapping is delivered
        /// literally, so it is refused like a templated top level option.
        /// </summary>
        public static bool HasTemplateExpression(ConfigurationValue value)
        {
            switch (value.Kind)
            {
                case ConfigurationValueKind.String:
                    return value.StringValue is { Length: > 0 } text && HasTemplateExpression(text);
                case ConfigurationValueKind.Sequence:
                    foreach (ConfigurationValue item in value.Items)
                        if (HasTemplateExpression(item)) return true;
                    return false;
                case ConfigurationValueKind.Mapping:
                    foreach (ConfigurationValue nested in value.Mapping.Values)
                        if (HasTemplateExpression(nested)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private readonly Segment[] _segments;

        private NotificationTemplate(Segment[] segments) => _segments = segments;

        /// <summary>
        /// The upstream default title of an entry notification. It is a plain placeholder and is
        /// rendered by this runtime exactly like a configured title.
        /// </summary>
        public const string DefaultEntryTitle = "{{ title }}";

        /// <summary>
        /// Parses a template. The result reports whether the template can be rendered and, when it
        /// cannot, the stable code of the reason.
        /// </summary>
        public static bool TryParse(string? text, out NotificationTemplate template, out string code)
        {
            template = null!;
            code = "";
            if (text is null) { code = "notification-template-missing"; return false; }
            if (text.Length > MaximumLength) { code = "notification-template-too-long"; return false; }
            // A statement or a comment block is not part of the supported subset. The template is
            // rejected instead of being delivered with its markup visible.
            if (text.Contains("{%", StringComparison.Ordinal) || text.Contains("{#", StringComparison.Ordinal))
            { code = "notification-template-unsupported"; return false; }

            var segments = new List<Segment>();
            int index = 0;
            while (index < text.Length)
            {
                int open = text.IndexOf("{{", index, StringComparison.Ordinal);
                if (open < 0) { segments.Add(Segment.Literal(text[index..])); break; }
                if (open > index) segments.Add(Segment.Literal(text[index..open]));
                int close = text.IndexOf("}}", open + 2, StringComparison.Ordinal);
                if (close < 0) { code = "notification-template-malformed"; return false; }
                string name = text[(open + 2)..close].Trim();
                if (!IsIdentifier(name)) { code = "notification-template-malformed"; return false; }
                segments.Add(Segment.Variable(name));
                index = close + 2;
            }
            template = new NotificationTemplate([.. segments]);
            return true;
        }

        /// <summary>
        /// Renders the template. An unknown placeholder renders as an empty text, which is the
        /// behavior of the upstream template engine for an undefined value.
        /// </summary>
        public string Render(NotificationScope scope, NotificationScopeKind kind)
        {
            var builder = new StringBuilder();
            foreach (Segment segment in _segments)
                builder.Append(segment.IsVariable ? Value(segment.Name!, scope, kind) : segment.Text);
            return builder.ToString();
        }

        private static string Value(string name, NotificationScope scope, NotificationScopeKind kind) => name switch
        {
            "title" => kind == NotificationScopeKind.Entry ? scope.Title ?? "" : "",
            "task" => scope.Task,
            "task_name" => scope.Task,
            "task.name" => scope.Task,
            "series_name" => scope.SeriesName ?? "",
            "series_season" => scope.SeriesSeason?.ToString(CultureInfo.InvariantCulture) ?? "",
            "series_episode" => scope.SeriesEpisode ?? "",
            _ => ""
        };

        /// <summary>
        /// True when the name is a plain identifier. A dotted name is accepted because the upstream
        /// task scope addresses the task as "task.name".
        /// </summary>
        private static bool IsIdentifier(string name)
        {
            if (name.Length is 0 or > 64) return false;
            if (!char.IsLetter(name[0]) && name[0] != '_') return false;
            foreach (char c in name)
                if (!char.IsLetterOrDigit(c) && c is not ('_' or '.')) return false;
            return true;
        }

        /// <summary>One part of a template: either literal text or a placeholder.</summary>
        private sealed record Segment(string Text, string? Name)
        {
            internal bool IsVariable => Name is not null;
            internal static Segment Literal(string text) => new(text, null);
            internal static Segment Variable(string name) => new("", name);
        }
    }
}
