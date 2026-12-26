using System.Globalization;
using System.Text.RegularExpressions;
using FlexGet.Quality;

namespace FlexGet.SeriesParsing
{
    public static class OfflineSeriesParser
    {

        public const string Profile = "internal-ascii-v1";
        private static readonly string[] SpecialWords = ["special", "bonus", "extra", "omake", "ova"];
        private static readonly string[] ProperWords = ["proper", "repack", "rerip", "real", "final"];
        private const string Prefix = @"(?:\[[^\[\]]*\]|HD.720p?:|HD.1080p?:|HD.2160p?:)";
        private const string Blank = @"(?:[^\w&]|_)";

        public static SeriesParseResult Parse(string? releaseTitle, string? configuredSeriesName = null,
            SeriesParseOptions? options = null, SeriesParseLimits? limits = null, CancellationToken cancellation = default)
        {
            options ??= new(); limits ??= new();
            try
            {
                if (limits.MaxTitleLength is < 1 or > 2048 || limits.MaxNameLength is < 1 or > 256 ||
                    limits.MaxOptions is < 1 or > 64 || limits.MaxRegexCalls is < 1 or > 4096 || limits.MaxOperations is < 1 or > 10000000)
                    throw new Failure(SeriesParseStatus.InvalidLimits);
                cancellation.ThrowIfCancellationRequested();
                if (releaseTitle is null || !Enum.IsDefined(options.IdentifiedBy)) throw new Failure(SeriesParseStatus.InvalidInput);
                var budget = new Budget(limits, cancellation);
                budget.Check(releaseTitle, limits.MaxTitleLength);
                if (configuredSeriesName is not null)
                {
                    budget.Check(configuredSeriesName, limits.MaxNameLength);
                    if (configuredSeriesName.Length > 0 && string.IsNullOrWhiteSpace(configuredSeriesName)) throw new Failure(SeriesParseStatus.UnsupportedInput);
                }
                string[] aliases = Snapshot(options.AlternateNames), groups = Snapshot(options.AllowGroups), specials = Snapshot(options.SpecialIds);
                string[] Snapshot(IReadOnlyList<string>? values)
                {
                    if (values is null) return [];
                    if (values.Count > limits.MaxOptions) throw new Failure(SeriesParseStatus.ComplexityLimit);
                    var copy = values.ToArray();
                    foreach (string value in copy)
                    {
                        budget.Check(value, limits.MaxNameLength);
                        if (string.IsNullOrWhiteSpace(value)) throw new Failure(SeriesParseStatus.UnsupportedInput);
                    }
                    return copy;
                }
                var parsed = new Parser(releaseTitle, configuredSeriesName, options, aliases, groups, specials, budget).Parse();
                cancellation.ThrowIfCancellationRequested();
                return new(parsed is null ? SeriesParseStatus.NoMatch : SeriesParseStatus.Success, parsed);
            }
            catch (Failure error) { return new(error.Status, null); }
            catch (OperationCanceledException) { return new(SeriesParseStatus.Cancelled, null); }
            catch (RegexMatchTimeoutException) { return new(SeriesParseStatus.OperationLimit, null); }
            catch (OverflowException) { return new(SeriesParseStatus.UnsupportedInput, null); }
        }

        private sealed class Parser(string title, string? name, SeriesParseOptions options, string[] aliases, string[] groups, string[] specials, Budget budget)
        {
            private SeriesIdentification mode = options.IdentifiedBy;
            private bool strict = options.StrictName;
            private QualityValue quality = null!;
            private bool special;
            private int properCount;
            private string? group;
            private int? season, episode, sequence;
            private int episodes = 1;
            private bool seasonPack;
            private DateOnly? date;
            private string? specialId, idType;
            private Match Match(string pattern, string text) => budget.Match(pattern, text);
            private string Replace(string pattern, string text, string replacement) => budget.Replace(pattern, text, replacement);
            private string Dirt(string text) => Replace(@"[_.,\[\]\(\): ]+", text, " ").Trim().ToLowerInvariant();
            private bool Unwanted(string text) => Patterns.unwanted_regexps.Any(p => Match(p, text).Success);
            internal SeriesIdentity? Parse()
            {
                if (string.IsNullOrEmpty(title)) return null;
                if (string.IsNullOrEmpty(name))
                {
                    string clean = Replace(@"[_.,\[\]\(\):]", title, " ");
                    if (Unwanted(clean)) return null;
                    var foundDate = Date(clean);
                    Match? hit = foundDate?.Match;
                    if (hit is not null) mode = SeriesIdentification.Date;
                    else
                    {
                        hit = SeasonPack(clean)?.Match ?? Episode(clean)?.Match;
                        mode = SeriesIdentification.Episode;
                    }
                    if (hit is null || hit.Index <= 1) return null;
                    var prefix = Match("^" + Prefix, title);
                    int start = prefix.Success ? prefix.Length : 0;
                    name = title[start..hit.Index].Split(" - ", StringSplitOptions.None)[0];
                    name = Replace(@"[\._\(\) ]+", name, " ").Trim(' ', '-');
                    name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant()));
                }
                if (Unwanted(Dirt(title))) return null;
                int nameStart = 0, nameEnd = 0;
                foreach (string candidate in new[] { name! }.Concat(aliases))
                {
                    var match = Match(NamePattern(candidate), title);
                    if (match.Success && match.Groups[1].Index + match.Groups[1].Length > nameEnd)
                    {
                        nameStart = match.Groups[1].Index;
                        nameEnd = nameStart + match.Groups[1].Length;
                    }
                }
                if (nameEnd == 0) return null;
                string tail = (title[nameEnd..] + " " + title[..nameStart]).ToLowerInvariant();
                if (groups.Length > 0)
                {
                    foreach (string candidate in groups.Select(s => s.ToLowerInvariant()))
                    {
                        foreach (string token in new[] { "[" + candidate + "]", "-" + candidate, "(" + candidate + ")" })
                            if (tail.Contains(token, StringComparison.Ordinal))
                            { group = candidate; tail = tail.Replace(token, "", StringComparison.Ordinal); break; }
                        if (group is not null) break;
                    }
                    if (group is null) return null;
                }
                var qualityResult = OfflineQuality.ParseTitle(tail, cancellationToken: budget.Cancellation);
                if (qualityResult.Status == QualityStatus.Cancelled) throw new OperationCanceledException();
                if (qualityResult.Value is not { } value) throw new Failure(SeriesParseStatus.OperationLimit);
                quality = value;
                if (quality.IsKnown) tail = quality.RemainingText;
                tail = Replace(@"(?<![^\W_])imax(?![^\W_])", tail, "");
                tail = string.Join(' ', tail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                var parts = budget.Split(@"[\W_]+", tail).ToList();
                foreach (string part in parts.ToArray())
                {
                    if (ProperWords.Contains(part)) { properCount++; parts.Remove(part); }
                    else if (part == "fastsub") { properCount -= 5; parts.Remove(part); }
                    else if (SpecialWords.Contains(part) || specials.Any(s => s.ToLowerInvariant() == part)) { special = true; parts.Remove(part); }
                }
                tail = string.Join(' ', parts).Trim();
                bool valid = false;
                if (mode is SeriesIdentification.Date or SeriesIdentification.Auto)
                {
                    var found = Date(tail);
                    if (found is not null)
                    {
                        if (strict && found.Value.Match.Index > 1) return null;
                        date = found.Value.Date; season = date.Value.Year; idType = "date"; valid = true;
                        if (!(special && options.PreferSpecials)) return Result();
                    }
                }
                if (mode is SeriesIdentification.Episode or SeriesIdentification.Auto && !valid)
                {
                    var found = Episode(tail);
                    if (found is not null)
                    {
                        if (strict && found.Value.Match.Index > 1) return null;
                        if (found.Value.End is { } end && end > found.Value.Episode + 2) return null;
                        season = found.Value.Season; episode = found.Value.Episode;
                        if (found.Value.End is { } last) episodes = last - episode.Value + 1;
                        idType = "ep"; valid = true;
                        if (!(special && options.PreferSpecials)) return Result();
                    }
                    else
                    {
                        var pack = SeasonPack(tail);
                        if (pack is not null && !special)
                        {
                            if (strict && pack.Value.Match.Index > 1) return null;
                            season = pack.Value.Season; episode = 0; seasonPack = true; idType = "ep"; valid = true;
                        }
                    }
                    if (mode == SeriesIdentification.Episode && !seasonPack)
                    {
                        string desperate = Replace(@"\d{4}\s\d{1,2}\s\d{1,2}|\b(?:19|20)\d{2}\b", tail, "");
                        var match = Match(@"(?<![^\W_])(\d?\d)(\d\d)(?![^\W_])", desperate);
                        if (match.Success)
                        {
                            if (strict && match.Index > 1) return null;
                            season = Number(match.Groups[1].Value); episode = Number(match.Groups[2].Value); idType = "ep";
                            return Result();
                        }
                    }
                }
                if (Patterns.unwanted_sequence_regexps.Any(p => Match(p, tail).Success)) return valid ? Result() : null;
                if (mode is SeriesIdentification.Sequence or SeriesIdentification.Auto && !valid)
                {
                    foreach (string pattern in Patterns.sequence_regexps)
                    {
                        var match = Match(pattern, tail);
                        if (!match.Success) continue;
                        if (strict && match.Index > 1) return null;
                        sequence = ParseNumber(match.Groups[1].Value); season = 0; episode = sequence; idType = "sequence"; valid = true;
                        if (match.Groups["version"].Success) properCount = Number(match.Groups["version"].Value) - 1;
                        if (!(special && options.PreferSpecials)) return Result();
                        break;
                    }
                }
                if (special || options.AssumeSpecial)
                {
                    specialId = tail.Length > 0 ? tail : "special"; idType = "special";
                    // Wrapper's season/episode properties depend on id_type, not parser's stale fields.
                    season = episode = sequence = null; date = null;
                    return Result();
                }
                return valid ? Result() : null;
            }
            private SeriesIdentity Result() => new(name!, mode, idType!, season, episode, date, sequence, specialId,
                episodes, seasonPack, special, properCount, group, strict, quality);
            private string NamePattern(string candidate)
            {
                string? parenthetical = null;
                if (candidate.EndsWith(')'))
                {
                    int start = candidate.LastIndexOf('(');
                    if (start >= 0)
                    {
                        parenthetical = Regex.Escape(candidate[(start + 1)..^1]);
                        candidate = start == 0 ? candidate[..^1] : candidate[..(start - 1)];
                    }
                }
                string result = Replace(Blank + "+", candidate, " ").Trim();
                result = Replace(" (&|and) ", result, " (?:and|&) ");
                result = result.Replace(" ", Blank + "*", StringComparison.Ordinal);
                if (parenthetical is not null) { result += "(?:" + Blank + "+" + parenthetical + ")?"; strict = true; }
                return "^(?:" + Prefix + ")?" + Blank + "*(" + result + @")(?:\b|_)" + Blank + "*";
            }
            private (int Season, int Episode, int? End, Match Match)? Episode(string text)
            {
                foreach (string pattern in Patterns.ep_regexps)
                {
                    var match = Match(pattern, text);
                    if (!match.Success) continue;
                    int seasonValue, ep;
                    if (match.Groups.Count >= 3) { seasonValue = Number(match.Groups[1].Value); ep = ParseNumber(match.Groups[2].Value); }
                    else if (options.AllowSeasonless) { seasonValue = 1; ep = ParseNumber(match.Groups[1].Value); }
                    else return null;
                    int? end = match.Groups.Count == 4 && match.Groups[3].Success ? Number(match.Groups[3].Value) : null;
                    if (end <= ep || end > ep + 12) end = null;
                    return (seasonValue, ep, end, match);
                }
                return null;
            }
            private (int Season, Match Match)? SeasonPack(string text)
            {
                foreach (string pattern in Patterns.season_pack_regexps)
                {
                    var match = Match(pattern, text);
                    if (match.Success && match.Groups.Count == 2) return (Number(match.Groups[1].Value), match);
                }
                return null;
            }
            private (DateOnly Date, Match Match)? Date(string text)
            {
                foreach (string pattern in Patterns.date_regexps)
                {
                    var match = Match(pattern, text);
                    if (!match.Success) continue;
                    if (options.ReferenceDate is not { } reference) throw new Failure(SeriesParseStatus.UnsupportedDate);
                    string a = match.Groups[1].Value, b = match.Groups[2].Value, c = match.Groups[3].Value;
                    if ((!a.All(char.IsAsciiDigit) || !b.All(char.IsAsciiDigit) || !c.All(char.IsAsciiDigit)) || (a.Length != 4 && c.Length != 4))
                        throw new Failure(SeriesParseStatus.UnsupportedDate);
                    int year = Number(a.Length == 4 ? a : c), first = Number(a.Length == 4 ? b : a), second = Number(a.Length == 4 ? c : b);
                    DateOnly? best = null;
                    foreach (bool dayFirst in options.DateDayFirst is { } d ? new[] { d } : [true, false])
                    {
                        int month = dayFirst ? second : first, day = dayFirst ? first : second;
                        if (month > 12 && (dayFirst || a.Length != 4)) (month, day) = (day, month);
                        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) { best = null; break; }
                        var candidate = new DateOnly(year, month, day);
                        if (candidate < new DateOnly(1970, 1, 1) || candidate.DayNumber > reference.DayNumber + 1) continue;
                        if (best is null || candidate > best) best = candidate;
                    }
                    if (best is not null) return (best.Value, match);
                }
                return null;
            }
        }
        private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);
        private static int ParseNumber(string text)
        {
            if (text.All(char.IsAsciiDigit)) return Number(text);
            string[] words = ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];
            int index = Array.IndexOf(words, text.ToLowerInvariant());
            if (index >= 0) return index + 1;
            int result = 0, position = 0;
            string roman = text.ToUpperInvariant();
            foreach (var (symbol, value) in new[] { ("X", 10), ("IX", 9), ("V", 5), ("IV", 4), ("I", 1) })
                while (position + symbol.Length <= roman.Length && roman.AsSpan(position, symbol.Length).SequenceEqual(symbol))
                { result += value; position += symbol.Length; }
            return result;
        }
        sealed class Failure(SeriesParseStatus status) : Exception { internal SeriesParseStatus Status { get; } = status; }
        sealed class Budget(SeriesParseLimits limits, CancellationToken token)
        {
            private int calls, operations;
            internal CancellationToken Cancellation => token;
            internal void Check(string? text, int max)
            {
                if (text is null) throw new Failure(SeriesParseStatus.InvalidInput);
                if (text.Length > max) throw new Failure(SeriesParseStatus.InputLimit);
                if (text.Any(c => c > 127 || (char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f' or '\v'))))
                    throw new Failure(SeriesParseStatus.UnsupportedInput);
                Spend(text.Length + 1);
            }
            private void Spend(int amount)
            {
                token.ThrowIfCancellationRequested(); operations += amount;
                if (operations > limits.MaxOperations) throw new Failure(SeriesParseStatus.OperationLimit);
            }
            private Regex Regex(string pattern, string text)
            {
                Spend(pattern.Length + text.Length + 1);
                if (++calls > limits.MaxRegexCalls) throw new Failure(SeriesParseStatus.ComplexityLimit);
                return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
            internal Match Match(string pattern, string text) => Regex(pattern, text).Match(text);
            internal string Replace(string pattern, string text, string replacement) => Regex(pattern, text).Replace(text, replacement);
            internal string[] Split(string pattern, string text) => Regex(pattern, text).Split(text);
        }
    }
}
