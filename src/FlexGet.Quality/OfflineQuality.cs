using System.Text;
using System.Text.RegularExpressions;

namespace FlexGet.Quality
{
    internal sealed record Definition(int Kind, int Rank, string Name, int? Modifier, string Pattern)
    {
        internal QualityComponent Component { get; } = new(Kind, Rank, Name, Modifier);
        internal Regex Matcher { get; } = Create(Pattern);
        private static Regex Create(string pattern)
        {
            string alnum = RegistryData.Alnum;
            string translated = pattern.Replace(@"[\W_]", "[^" + alnum + "]", StringComparison.Ordinal)
                .Replace(@"[^\w+]", "[^" + alnum + "_+]", StringComparison.Ordinal)
                .Replace(@"[^\w]", "[^" + alnum + "_]", StringComparison.Ordinal)
                .Replace(@"\W", "[^" + alnum + "_]", StringComparison.Ordinal)
                .Replace(@"\w", "[" + alnum + "_]", StringComparison.Ordinal);
            // Consume the right boundary to preserve upstream alternation backtracking decisions;
            // remove only token. Left boundary checked separately. Linear engine, fixed patterns only.
            return new Regex("(?<token>(?:" + translated + "))(?:[^" + alnum + "]|$)",
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
    }

    public static class OfflineQuality
    {
        private static readonly Regex Alnum = new("^[" + RegistryData.Alnum + "]$", RegexOptions.NonBacktracking);
        private static readonly Regex Whitespace = new("[" + RegistryData.Whitespace + "]+", RegexOptions.NonBacktracking);
        private static readonly Dictionary<string, QualityComponent> Registry = RegistryData.Rows
            .GroupBy(d => d.Name).ToDictionary(g => g.Key, g => g.Last().Component, StringComparer.Ordinal);
        private static QualityComponent[] Unknowns() => Enumerable.Range(0, 5).Select(i => new QualityComponent(i, 0, "unknown", null)).ToArray();

        public static QualityResult<QualityValue> ParseTitle(string? input, QualityLimits? limits = null, CancellationToken cancellationToken = default)
            => Run(input, limits, cancellationToken, (text, budget) =>
            {
                var components = Unknowns();
                string clean = text;
                for (int kind = 0; kind < 5; kind++)
                {
                    string search = clean;
                    foreach (var row in RegistryData.Rows.Where(d => d.Kind == kind))
                    {
                        budget.Spend(search.Length + 1);
                        string view = FoldDetection(search);
                        var removed = new StringBuilder();
                        int position = 0, copied = 0;
                        bool found = false;
                        while (position <= view.Length)
                        {
                            budget.Spend(view.Length - position + 1);
                            var match = row.Matcher.Match(view, position);
                            if (!match.Success) break;
                            var token = match.Groups["token"];
                            if (token.Index > 0 && Alnum.IsMatch(view[token.Index - 1].ToString()))
                            {
                                position = token.Index + 1;
                                continue;
                            }
                            found = true;
                            removed.Append(search, copied, token.Index - copied);
                            copied = token.Index + token.Length;
                            position = copied;
                        }
                        if (!found) continue;
                        removed.Append(search, copied, search.Length - copied);
                        clean = removed.ToString();
                        components[kind] = row.Component;
                        if (kind != 0 && kind != 3) search = clean;
                        if (row.Modifier.HasValue) break;
                    }
                }
                return new QualityValue(components, clean);
            });

        /// <summary>Strict canonical registry names, equivalent to upstream get; not detector aliases.</summary>
        public static QualityResult<QualityValue> ParseDescription(string? input, QualityLimits? limits = null, CancellationToken cancellationToken = default)
            => Run(input, limits, cancellationToken, (text, budget) =>
            {
                var components = Unknowns();
                string[] parts = Parts(LowerExpression(text), budget);
                if (parts.Length == 0) throw new Failure(QualityStatus.InvalidInput);
                foreach (string part in parts)
                {
                    var c = Lookup(part);
                    if (components[(int)c.Kind].Rank != 0) throw new Failure(QualityStatus.InvalidInput);
                    components[(int)c.Kind] = c;
                }
                return new QualityValue(components, "");
            });

        public static QualityResult<QualityRequirements> ParseRequirements(string? input, QualityLimits? limits = null, CancellationToken cancellationToken = default)
            => Run(input, limits, cancellationToken, (text, budget) =>
            {
                string lower = LowerExpression(text);
                var minimum = new QualityComponent?[5]; var maximum = new QualityComponent?[5];
                var acceptable = Enumerable.Range(0, 5).Select(_ => new List<QualityComponent>()).ToArray();
                var excluded = Enumerable.Range(0, 5).Select(_ => new List<QualityComponent>()).ToArray();
                foreach (string part in lower == "any" ? [] : Parts(lower.Replace(',', ' '), budget))
                {
                    budget.Spend(part.Length + 1);
                    if (part.Contains('-') || part.Contains('|'))
                    {
                        bool range = part.Contains('-');
                        string[] names = part.Split(range ? '-' : '|');
                        budget.Tokens(names.Length);
                        if (range && names.Length != 2) throw new Failure(QualityStatus.InvalidInput);
                        var values = names.Select(Lookup).ToArray();
                        if (values.Any(c => c.Kind != values[0].Kind)) throw new Failure(QualityStatus.InvalidInput);
                        int index = (int)values[0].Kind;
                        if (range) { minimum[index] = values[0]; maximum[index] = values[1]; }
                        else acceptable[index].AddRange(values);
                        continue;
                    }
                    string name = part.Trim('!', '<', '>', '=', '+');
                    var component = Lookup(name);
                    int kind = (int)component.Kind;
                    if (part == name) acceptable[kind].Add(component);
                    else if (part == "!" + name) excluded[kind].Add(component);
                    else if (part == ">=" + name || part == name + "+") minimum[kind] = component;
                    else if (part == "<=" + name) maximum[kind] = component;
                    else if (part == ">" + name) minimum[kind] = Neighbour(component, 1);
                    else if (part == "<" + name) maximum[kind] = Neighbour(component, -1);
                    else throw new Failure(QualityStatus.UnsupportedSyntax);
                }
                return new QualityRequirements(Enumerable.Range(0, 5).Select(i => new RequirementComponent(i,
                    minimum[i], maximum[i], acceptable[i], excluded[i])).ToArray(), lower.Length == 0 ? "any" : lower);
            });

        private static QualityComponent Neighbour(QualityComponent component, int delta)
        {
            var rows = RegistryData.Rows.Where(d => d.Kind == (int)component.Kind).ToArray();
            int index = Array.FindIndex(rows, row => row.Component.Equals(component));
            return rows[Math.Clamp(index + delta, 0, rows.Length - 1)].Component;
        }
        private static QualityComponent Lookup(string name) => Registry.TryGetValue(name, out var c) ? c : throw new Failure(QualityStatus.InvalidInput);
        private static string[] Parts(string text, Budget budget)
        {
            var parts = Whitespace.Split(text).Where(s => s.Length > 0).ToArray();
            budget.Tokens(parts.Length);
            return parts;
        }
        private static string LowerExpression(string text)
        {
            // Canonical names are ASCII. Preserve Python whitespace and Kelvin's ASCII lower;
            // other non-ASCII expression casing (expansions/contextual sigma) is outside this profile.
            foreach (char c in text)
                if (c > 127 && c != 'K' && !Whitespace.IsMatch(c.ToString()))
                    throw new Failure(QualityStatus.UnsupportedUnicode);
            return text.ToLowerInvariant().Replace('K', 'k');
        }
        private static string FoldDetection(string text)
        {
            var chars = text.ToCharArray();
            for (int i = 0; i < chars.Length; i++) chars[i] = chars[i] switch
            {
                >= 'A' and <= 'Z' => (char)(chars[i] + 32),
                'İ' or 'ı' => 'i',
                'ſ' => 's',
                'K' => 'k',
                _ => chars[i]
            };
            return new string(chars);
        }
        private static QualityResult<T> Run<T>(string? input, QualityLimits? limits, CancellationToken token, Func<string, Budget, T> parse) where T : class
        {
            limits ??= new QualityLimits();
            try
            {
                if (limits.MaxInputLength is < 1 or > 65536 || limits.MaxTokens is < 1 or > 4096 || limits.MaxOperations is < 1 or > 10000000)
                    throw new Failure(QualityStatus.InvalidLimits);
                token.ThrowIfCancellationRequested();
                if (input is null) throw new Failure(QualityStatus.InvalidInput);
                if (input.Length > limits.MaxInputLength) throw new Failure(QualityStatus.InputLimit);
                // Explicit BMP compatibility profile avoids UTF-16/codepoint regex ambiguities.
                if (input.Any(char.IsSurrogate)) throw new Failure(QualityStatus.UnsupportedUnicode);
                var budget = new Budget(limits, token);
                budget.Spend(input.Length + 1);
                var value = parse(input, budget);
                token.ThrowIfCancellationRequested();
                return new(QualityStatus.Success, value);
            }
            catch (Failure error) { return new(error.Status, null); }
            catch (OperationCanceledException) { return new(QualityStatus.Cancelled, null); }
            catch (RegexMatchTimeoutException) { return new(QualityStatus.OperationLimit, null); }
        }
        private sealed class Failure(QualityStatus status) : Exception
        {
            internal QualityStatus Status { get; } = status;
        }
        private sealed class Budget(QualityLimits limits, CancellationToken token)
        {
            private int operations;
            private int tokens;
            internal void Spend(int amount)
            {
                token.ThrowIfCancellationRequested();
                operations += amount;
                if (operations > limits.MaxOperations) throw new Failure(QualityStatus.OperationLimit);
            }
            internal void Tokens(int amount)
            {
                Spend(amount);
                tokens += amount;
                if (tokens > limits.MaxTokens) throw new Failure(QualityStatus.ComplexityLimit);
            }
        }
    }
}
