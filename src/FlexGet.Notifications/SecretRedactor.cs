using System.Text;

namespace FlexGet.Notifications
{
    /// <summary>
    /// Removes configured secrets from any text that leaves the notification service. The
    /// redactor is built from the secrets of one configuration and never exposes them itself.
    /// </summary>
    public sealed class SecretRedactor
    {
        /// <summary>The text that replaces a secret.</summary>
        public const string Mask = "[redacted]";

        private readonly string[] _secrets;

        /// <summary>
        /// A redactor for the given secrets. Empty and very short values are ignored: masking a
        /// one or two character value would destroy the diagnostic without protecting anything.
        /// </summary>
        public SecretRedactor(IEnumerable<string?> secrets)
        {
            _secrets = secrets.Where(secret => secret is { Length: >= 3 })
                .Select(secret => secret!)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(secret => secret.Length)
                .ToArray();
        }

        /// <summary>A redactor that masks nothing.</summary>
        public static SecretRedactor None { get; } = new([]);

        /// <summary>True when this redactor masks at least one value.</summary>
        public bool HasSecrets => _secrets.Length > 0;

        /// <summary>
        /// The text with every configured secret replaced by <see cref="Mask"/>. The comparison is
        /// ordinal; the result is never longer than the input.
        /// </summary>
        public string Scrub(string? text)
        {
            if (string.IsNullOrEmpty(text) || _secrets.Length == 0) return text ?? "";
            string result = text;
            foreach (string secret in _secrets)
                result = result.Replace(secret, Mask, StringComparison.Ordinal);
            return result;
        }

        /// <summary>
        /// The text with every configured secret replaced, and with any remaining run of
        /// characters that looks like a credential removed. The second step protects against a
        /// secret that reached the text in an encoded or partially decoded form.
        /// </summary>
        public string Scrub(string? text, bool removeCredentialLikeRuns)
        {
            string scrubbed = Scrub(text);
            if (!removeCredentialLikeRuns) return scrubbed;
            return CredentialPattern.Replace(scrubbed, Mask);
        }

        /// <summary>
        /// A run of characters that commonly carries a credential. The pattern is applied to
        /// text that is already free of the configured secrets.
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex CredentialPattern = new(
            @"(?i)\b(?:password|passwd|pwd|secret|token|api[_-]?key|authorization)\b\s*[:=]\s*\S+",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking,
            TimeSpan.FromSeconds(2));

        /// <summary>The UTF-8 bytes of the scrubbed text, used by the transports.</summary>
        public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    }
}
