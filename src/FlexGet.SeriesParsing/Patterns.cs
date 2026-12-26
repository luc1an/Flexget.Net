// Generated from hash-verified 3.22.6 source by series-parsing-reference.py.
namespace FlexGet.SeriesParsing
{
    internal static class Patterns
    {
        internal static readonly string[] ep_regexps = [
            @"(?<![^\W_])(?:series|season|s)\s?(\d{1,4})(?:\s(?:.*\s)?)?(?:episode|ep|e|part|pt)\s?(\d{1,3}|X{0,3}(?:IX|XI{0,4}|VI{0,4}|IV|V|I{1,4}))(?:\s?e?(\d{1,2}))?(?![^\W_])",
            @"(?<![^\W_])(?:series|season)\s?(\d{1,4})\s(\d{1,3})\s?of\s?(?:\d{1,3})(?![^\W_])",
            @"(?<![^\W_])(\d{1,2})\s?x\s?(\d+)(?:\s(\d{1,2}))?(?![^\W_])",
            @"(?<![^\W_])(\d{1,3})\s?of\s?(?:\d{1,3})(?![^\W_])",
            @"(?<![^\W_])(?:episode|e|ep|part|pt)\s?(\d{1,3}|X{0,3}(?:IX|XI{0,4}|VI{0,4}|IV|V|I{1,4}))(?![^\W_])",
            @"(?<![^\W_])part\s(one|two|three|four|five|six|seven|eight|nine|ten)(?![^\W_])",
        ];
        internal static readonly string[] season_pack_regexps = [
            @"(?:season\s?|s)(\d{1,}\b)(?!(?:(?:.*?\s)?(?:episode|e|ep|part|pt)\s?(?:\d{1,3}|X{0,3}(?:IX|XI{0,4}|VI{0,4}|IV|V|I{1,4}))|(?:\d{1,3})\s?of\s?(?:\d{1,3})))",
            @"(\d{1,3})\s?x\s?all",
        ];
        internal static readonly string[] unwanted_regexps = [
            @"(\d{1,3})\s?x\s?(0+)[^1-9]",
            @"S(\d{1,3})D(\d{1,3})",
            @"(?:s|series|\b)\s?\d\s?(?:&\s?\d)?[\s-]*(?:complete|full)",
            @"disc\s\d",
        ];
        internal static readonly string[] date_regexps = [
            @"(?<![^\W_])(\d{2,4})[/ -](\d{1,2})[/ -](\d{1,2})(?![^\W_])",
            @"(?<![^\W_])(\d{1,2})[/ -](\d{1,2})[/ -](\d{2,4})(?![^\W_])",
            @"(?<![^\W_])(\d{4})x(\d{1,2})[/ -](\d{1,2})(?![^\W_])",
            @"(?<![^\W_])(\d{1,2})(?:st|nd|rd|th)?[/ -]([a-z]{3,10})[/ -](\d{4})(?![^\W_])",
        ];
        internal static readonly string[] sequence_regexps = [
            @"(?<![^\W_])(\d{1,3})(?:v(?<version>\d))?(?![^\W_])",
            @"(?<![^\W_])(?:pt|part)\s?(\d+|X{0,3}(?:IX|XI{0,4}|VI{0,4}|IV|V|I{1,4}))(?![^\W_])",
        ];
        internal static readonly string[] unwanted_sequence_regexps = [
            @"seasons?\s?\d{1,2}",
        ];
    }
}
