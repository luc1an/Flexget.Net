using System.Globalization;
using System.Text;

namespace FlexGet.Api.Execution
{
    /// <summary>
    /// A deliberately limited Transmission download directory template. It understands exactly
    /// two placeholders, <c>{{series_name}}</c> and <c>{{series_season}}</c>, and renders them
    /// from the verified identity of the accepted candidate. It is not a general template engine.
    /// </summary>
    public sealed class TransmissionDirectoryTemplate
    {
        /// <summary>The longest supported directory.</summary>
        public const int MaximumLength = 4096;
        /// <summary>The longest supported series name.</summary>
        public const int MaximumSeriesNameLength = 255;

        /// <summary>The placeholder names this renderer understands.</summary>
        public static readonly string[] SupportedVariables = ["series_name", "series_season"];

        private readonly Segment[] _segments;

        private TransmissionDirectoryTemplate(Segment[] segments)
        {
            _segments = segments;
        }

        /// <summary>The fixed directory every rendered path must stay beneath.</summary>
        public string Root { get; private init; } = "";

        /// <summary>
        /// Parses a configured directory template. The path must be absolute, must anchor a fixed
        /// root directory and may only use the supported placeholders. A directory without a
        /// placeholder is a literal path and is not a template at all.
        /// </summary>
        public static TransmissionDirectoryTemplate? Parse(string configured)
        {
            if (configured.Length > MaximumLength || configured.Any(char.IsControl)) throw new ExecutionProblem("transmission-directory-unsupported");
            if (!configured.StartsWith('/')) throw new ExecutionProblem("transmission-directory-unsupported");
            if (configured.Contains("{%", StringComparison.Ordinal)) throw new ExecutionProblem("transmission-directory-unsupported");
            if (!configured.Contains("{{", StringComparison.Ordinal)) return null;

            var segments = new List<Segment>();
            foreach (var segment in configured.Split('/'))
            {
                // The leading empty segment is the root separator and a trailing one is the
                // conventional trailing separator; neither is a directory of its own.
                if (segment.Length == 0) continue;
                segments.Add(Segment.Parse(segment));
            }
            if (segments.Count == 0 || !segments.Any(segment => segment.HasVariable)) throw new ExecutionProblem("transmission-directory-unsupported");
            foreach (var segment in segments)
                foreach (var part in segment.Parts)
                    if (!part.IsVariable && part.Text is "." or "..") throw new ExecutionProblem("transmission-directory-unsupported");

            // The root is the leading run of literal directories. It anchors every rendered path.
            int root = 0;
            while (root < segments.Count && !segments[root].HasVariable) root++;
            if (root == 0) throw new ExecutionProblem("transmission-directory-unsupported");
            return new([.. segments]) { Root = "/" + string.Join('/', segments.Take(root).Select(segment => segment.Literal)) };
        }

        /// <summary>
        /// Renders the directory of one candidate. The series name and the season come from the
        /// verified identity of that candidate; a missing value is never guessed.
        /// </summary>
        public string Render(string? seriesName, int? season)
        {
            var builder = new StringBuilder();
            foreach (var segment in _segments)
                builder.Append('/').Append(segment.Render(seriesName, season));
            string rendered = builder.ToString();
            if (rendered.Length > MaximumLength || rendered.Any(char.IsControl)) throw new ExecutionProblem("transmission-directory-invalid");
            // The directory is interpreted by Transmission on the NAS. It must stay a plain path
            // beneath the configured root and must never contain a traversal segment.
            if (!rendered.StartsWith(Root + "/", StringComparison.Ordinal)) throw new ExecutionProblem("transmission-directory-invalid");
            foreach (var segment in rendered.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (segment is "." or "..") throw new ExecutionProblem("transmission-directory-invalid");
            return rendered;
        }

        /// <summary>One part of a directory: either literal text or a placeholder.</summary>
        private sealed record Part(string Text, string? Name)
        {
            /// <summary>True when the part is a placeholder.</summary>
            internal bool IsVariable => Name is not null;
        }

        /// <summary>One configured directory of the template.</summary>
        private sealed class Segment(Part[] parts)
        {
            /// <summary>The parts of the directory, in order of appearance.</summary>
            internal Part[] Parts { get; } = parts;
            /// <summary>True when the directory contains a placeholder.</summary>
            internal bool HasVariable => Parts.Any(part => part.IsVariable);
            /// <summary>The literal text of a directory without a placeholder.</summary>
            internal string Literal => string.Concat(Parts.Select(part => part.Text));

            internal static Segment Parse(string segment)
            {
                var parts = new List<Part>();
                var text = new StringBuilder();
                int index = 0;
                while (index < segment.Length)
                {
                    if (segment[index] != '{')
                    {
                        if (segment[index] == '}') throw new ExecutionProblem("transmission-directory-unsupported");
                        text.Append(segment[index++]);
                        continue;
                    }
                    if (!segment.AsSpan(index).StartsWith("{{", StringComparison.Ordinal)) throw new ExecutionProblem("transmission-directory-unsupported");
                    int close = segment.IndexOf("}}", index + 2, StringComparison.Ordinal);
                    if (close < 0) throw new ExecutionProblem("transmission-directory-unsupported");
                    if (text.Length > 0) { parts.Add(new(text.ToString(), null)); text.Clear(); }
                    string name = segment[(index + 2)..close].Trim();
                    if (!TransmissionDirectoryTemplate.SupportedVariables.Contains(name)) throw new ExecutionProblem("transmission-directory-unsupported");
                    parts.Add(new("", name));
                    index = close + 2;
                }
                if (text.Length > 0) parts.Add(new(text.ToString(), null));
                return new([.. parts]);
            }

            /// <summary>Renders one directory of the template for one candidate.</summary>
            internal string Render(string? seriesName, int? season)
            {
                var builder = new StringBuilder();
                foreach (var part in Parts)
                    builder.Append(part.IsVariable ? part.Name switch
                    {
                        "series_name" => Series(seriesName),
                        "series_season" => Season(season),
                        _ => throw new ExecutionProblem("transmission-directory-unsupported")
                    } : part.Text);
                return builder.ToString();
            }
        }

        /// <summary>The deterministic series name of a candidate, as one directory name.</summary>
        private static string Series(string? seriesName)
        {
            if (seriesName is null || seriesName.Length is 0 or > MaximumSeriesNameLength)
                throw new ExecutionProblem("transmission-directory-unresolved");
            string sanitized = ManualDestinations.SanitizeSeriesName(seriesName);
            if (sanitized.Length == 0 || sanitized is "." or "..") throw new ExecutionProblem("transmission-directory-unresolved");
            return sanitized;
        }

        /// <summary>The season of a candidate. It is never inferred from the release title.</summary>
        private static string Season(int? season)
        {
            if (season is null or < 0) throw new ExecutionProblem("transmission-directory-unresolved");
            return season.Value.ToString(CultureInfo.InvariantCulture);
        }
    }
}