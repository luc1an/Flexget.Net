using System.Globalization;
using System.Text;

namespace FlexGet.Scheduling
{
    /// <summary>The verdict of the syntax gate of a cron expression.</summary>
    internal enum CronSyntax
    {
        /// <summary>The expression uses the supported subset only.</summary>
        Valid,
        /// <summary>The expression is not a five field cron expression at all.</summary>
        Invalid,
        /// <summary>The expression is a cron expression that uses a feature outside the supported subset.</summary>
        Unsupported,
    }

    /// <summary>
    /// The syntax gate of a cron expression.
    /// <para>
    /// The gate does not evaluate a cron expression and it does not decide when an expression
    /// fires: the matching is the work of the cron library. The gate only refuses the syntax
    /// that lies outside the supported subset, so that an expression the library happens to
    /// understand is never silently given a meaning that this runtime does not implement.
    /// </para>
    /// <para>
    /// The supported subset is the classic five field cron expression: minute, hour, day of
    /// month, month and day of week, with wildcards, lists, ranges and steps. There is no
    /// seconds field, no extension character, no named month or day, no <c>@</c> alias and no
    /// "last" or "nearest" qualifier. At least one of the two day fields has to be a wildcard,
    /// which is the rule that keeps the day of month and the day of week unambiguous.
    /// </para>
    /// </summary>
    internal static class CronSyntaxValidator
    {
        /// <summary>The number of fields of a cron expression.</summary>
        private const int FieldCount = 5;

        /// <summary>The characters a supported expression may use besides its digits.</summary>
        private const string Punctuation = "*,-/";

        /// <summary>The named months of the extended syntax.</summary>
        private static readonly string[] NamedMonths =
            ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];

        /// <summary>The named days of the extended syntax.</summary>
        private static readonly string[] NamedDays = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

        /// <summary>Validates the syntax of a cron expression.</summary>
        internal static CronSyntax Validate(string expression)
        {
            if (string.IsNullOrWhiteSpace(expression)) return CronSyntax.Invalid;
            if (expression.Length > ScheduleLimits.MaximumCronExpressionLength) return CronSyntax.Invalid;

            // An alias such as @daily is a known extension of the subset and is refused as
            // unsupported: it is a real cron expression that this runtime does not implement.
            if (expression.Contains('@')) return CronSyntax.Unsupported;
            // The qualifiers of the extended syntax are refused as unsupported too.
            if (expression.Contains('#') || expression.Contains('?')) return CronSyntax.Unsupported;

            // Every other character has to belong to the alphabet of the subset. A letter is
            // examined separately, because a letter may start a known extension.
            foreach (char character in expression)
            {
                if (char.IsAsciiDigit(character)) continue;
                if (character is ' ' or '\t') continue;
                if (Punctuation.Contains(character, StringComparison.Ordinal)) continue;
                if (char.IsAsciiLetter(character)) continue;
                return CronSyntax.Invalid;
            }

            // A letter is only allowed as a known extension: the last day, the nearest weekday,
            // a named month or a named day. Any other letter is not a cron expression at all.
            foreach (string word in Words(expression))
            {
                if (word.Length == 1 && word[0] is 'L' or 'W') return CronSyntax.Unsupported;
                if (NamedMonths.Contains(word, StringComparer.Ordinal)) return CronSyntax.Unsupported;
                if (NamedDays.Contains(word, StringComparer.Ordinal)) return CronSyntax.Unsupported;
                return CronSyntax.Invalid;
            }

            string[] fields = expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != FieldCount) return CronSyntax.Invalid;

            // A range that counts backwards is not a well formed range. The classic cron
            // refuses it, and the cron library would read it as a range that wraps around.
            foreach (string field in fields)
            {
                if (HasDescendingRange(field)) return CronSyntax.Invalid;
            }

            // At least one of the two day fields has to be a wildcard. When both are restricted
            // the meaning of the expression depends on the implementation, so it is refused.
            bool dayOfMonthIsWildcard = fields[2] == "*";
            bool dayOfWeekIsWildcard = fields[4] == "*";
            if (!dayOfMonthIsWildcard && !dayOfWeekIsWildcard) return CronSyntax.Unsupported;

            return CronSyntax.Valid;
        }

        /// <summary>True when a field carries a range that counts backwards.</summary>
        private static bool HasDescendingRange(string field)
        {
            foreach (string item in field.Split(','))
            {
                string[] bounds = item.Split('/')[0].Split('-');
                if (bounds.Length != 2) continue;
                if (!int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int low)) continue;
                if (!int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int high)) continue;
                if (low > high) return true;
            }
            return false;
        }

        /// <summary>The runs of letters of an expression, in upper case.</summary>
        private static IEnumerable<string> Words(string expression)
        {
            var word = new StringBuilder();
            foreach (char character in expression)
            {
                if (char.IsAsciiLetter(character))
                {
                    word.Append(character);
                    continue;
                }
                if (word.Length > 0)
                {
                    yield return word.ToString().ToUpperInvariant();
                    word.Clear();
                }
            }
            if (word.Length > 0) yield return word.ToString().ToUpperInvariant();
        }
    }
}
