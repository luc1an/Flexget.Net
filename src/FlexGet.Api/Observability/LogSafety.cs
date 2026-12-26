using System.Text;
using System.Text.RegularExpressions;

namespace FlexGet.Api.Observability;

/// <summary>
/// What may reach a log, a trace, a report or a diagnostic export (docs/operational-logging.md).
/// Credentials are removed from text wherever they can appear, also percent-encoded and inside
/// nested exceptions. Control characters are escaped so one value cannot forge another line.
/// The original value, its identity and its digest are never changed: only its rendering.
/// </summary>
internal static partial class LogSafety
{
    internal const string Mask = "***";
    private const int MaximumValue = 1024;

    // Parameter names that carry a credential in tracker, indexer and service addresses.
    private const string SecretNames = "passkey|pass_key|torrent_pass|torrentpass|authkey|auth_key|apikey|api_key|api-key|key|token|" +
        "access_token|refresh_token|secret|password|passwd|pwd|pass|rsskey|rss_key|sig|signature|session|sid|cookie|uid|user_id|hash_key|pk";

    [GeneratedRegex(@"(?<scheme>[a-z][a-z0-9+.\-]*://)(?<user>[^/@\s:]+)(:(?<password>[^/@\s]*))?@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"(?<name>(?<![a-z0-9_])(" + SecretNames + @"))(?<separator>=|%3d|%3D|:\s*|""\s*:\s*"")(?<value>[^&\s""',;<>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex NamedSecret();

    [GeneratedRegex(@"(?<name>authorization|proxy-authorization|x-api-key|x-otlp-api-key|x-transmission-session-id|cookie|set-cookie)(?<separator>\s*[:=]\s*)(?<value>[^\r\n,;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Header();

    [GeneratedRegex(@"\b(?<scheme>bearer|basic|digest)\s+(?<value>[a-z0-9._~+/=\-]{8,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Scheme();

    // A network share written without a scheme, //user:password@nas/share or \\user:password@nas\share,
    // as NAS and SMB mount sources are (OV1.1): the credentials before the host are removed.
    [GeneratedRegex(@"(?<prefix>(?<![a-z0-9+.\-:])(//|\\\\))(?<user>[^/\\@\s:]+)(:(?<password>[^/\\@\s]*))?@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex ShareUserInfo();

    // A long opaque path segment of an address, as private trackers put passkeys in paths.
    [GeneratedRegex(@"(?<prefix>://[^/\s]+(/[^/\s?#]*)*?/)(?<value>(?=[a-z0-9_\-]*[0-9])(?=[a-z0-9_\-]*[a-z])[a-z0-9_\-]{16,})(?=[/?#\s]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex PathToken();

    /// <summary>The text with every recognizable credential replaced, as one rendering only.</summary>
    internal static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            text = UserInfo().Replace(text, m => m.Groups["scheme"].Value + Mask + "@");
            text = ShareUserInfo().Replace(text, m => m.Groups["prefix"].Value + Mask + "@");
            text = Header().Replace(text, m => m.Groups["name"].Value + m.Groups["separator"].Value + Mask);
            text = Scheme().Replace(text, m => m.Groups["scheme"].Value + " " + Mask);
            text = NamedSecret().Replace(text, m => m.Groups["name"].Value + m.Groups["separator"].Value + Mask);
            text = PathToken().Replace(text, m => m.Groups["prefix"].Value + Mask);
            // Encoded once more, as a value nested in another address is.
            if (text.Contains('%', StringComparison.Ordinal))
            {
                string decoded;
                try { decoded = Uri.UnescapeDataString(text); }
                catch (UriFormatException) { decoded = text; }
                if (decoded != text && Redact(decoded) != decoded) return Redact(decoded);
            }
            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            // Nothing is shown that could not be checked.
            return "[value withheld]";
        }
    }

    /// <summary>
    /// One line, bounded, no credentials. Newlines, tabs and every other control or line
    /// separating character are written as escapes.
    /// </summary>
    internal static string Value(string text, int maximum = MaximumValue)
    {
        var safe = Escape(Redact(text));
        return safe.Length <= maximum ? safe : safe[..maximum] + "…";
    }

    /// <summary>A release title for a log line: escaped, never altered for identity or parsing.</summary>
    internal static string Title(string title) => Value(title, 300);

    // Line and paragraph separators, the next line character and bidirectional overrides.
    private static bool Separating(char c) => (int)c is 0x2028 or 0x2029 or 0x85 or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);

    internal static string Escape(string text)
    {
        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var escape = c switch
            {
                '\r' => "\\r", '\n' => "\\n", '\t' => "\\t",
                _ when char.IsControl(c) || Separating(c) => "\\u" + ((int)c).ToString("x4"),
                _ => null
            };
            if (escape is null) { builder?.Append(c); continue; }
            builder ??= new StringBuilder(text.Length + 16).Append(text, 0, i);
            builder.Append(escape);
        }
        return builder?.ToString() ?? text;
    }

    /// <summary>
    /// The exception as it may be written: its type, its redacted message and those of its
    /// inner exceptions, and its stack. Nothing it carries in data or properties is kept.
    /// </summary>
    internal static Exception Exception(Exception original) => new SanitizedException(original, 0);

    internal sealed class SanitizedException : System.Exception
    {
        private readonly string? stack;
        internal string OriginalType { get; }

        internal SanitizedException(System.Exception original, int depth)
            : base(original.GetType().Name + ": " + Value(original.Message, 512),
                depth < 4 && original.InnerException is { } inner ? new SanitizedException(inner, depth + 1) : null)
        {
            OriginalType = original.GetType().FullName ?? original.GetType().Name;
            stack = original.StackTrace is { } trace ? Redact(trace) : null;
        }

        public override string? StackTrace => stack;
        public override string ToString() => Message + (InnerException is { } inner ? " ---> " + inner : "") + (stack is null ? "" : Environment.NewLine + stack);
    }
}
