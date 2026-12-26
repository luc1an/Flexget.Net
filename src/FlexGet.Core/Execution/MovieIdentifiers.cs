using System.Text.RegularExpressions;

namespace FlexGet.Core.Execution;

/// <summary>Syntax only: validity does not establish a provider relationship or external verification.</summary>
public static class MovieIdentifiers
{
    public static bool IsValid(string field, string? value) => value is not null && field is ("imdb_id" or "tmdb_id" or "trakt_movie_id") &&
        Regex.IsMatch(value, field == "imdb_id" ? @"\Att[0-9]{7,10}\z" : @"\A[1-9][0-9]{0,17}\z",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}
