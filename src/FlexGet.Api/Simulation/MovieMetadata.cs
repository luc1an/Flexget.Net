using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Execution;
using FlexGet.Core.Execution;
using FlexGet.Rss;

namespace FlexGet.Api.Simulation;

public sealed record MovieLookupResult(string Status, string? ImdbId = null, string? TmdbId = null, string? PosterPath = null)
{
    public override string ToString() => Status;
}
public interface IMovieMetadataLookup
{
    MovieLookupResult Lookup(string title, int year, CancellationToken cancellation);
}

/// <summary>Read-only, fixed-origin TMDb search. No feed URLs, tracker keys or RPC credentials are sent.</summary>
public sealed class TmdbMovieLookup(IConfiguration configuration) : IMovieMetadataLookup
{
    internal Func<HttpMessageHandler>? Handler { get; init; }
    public MovieLookupResult Lookup(string title, int year, CancellationToken cancellation)
    {
        var credential = TmdbJson.Authentication(configuration);
        if (credential is null) return new("lookup-not-configured");
        if (!credential.IsValid || title.Length is 0 or > 512 || year is < 1870 or > 2100)
            return new("lookup-configuration-invalid");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var handler = Handler?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2), MaxResponseHeadersLength = 16 };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            JsonDocument Get(string path) => TmdbJson.Get(client, credential, path, timeout.Token);
            using var search = Get("search/movie?query=" + Uri.EscapeDataString(title) + "&year=" + year.ToString(CultureInfo.InvariantCulture) + "&include_adult=false");
            var root = search.RootElement;
            if (root.GetProperty("total_pages").GetInt32() > 1) return new("lookup-ambiguous");
            var matches = root.GetProperty("results").EnumerateArray().Where(item =>
                item.GetProperty("release_date").GetString() is { Length: >= 4 } date && date[..4] == year.ToString(CultureInfo.InvariantCulture) &&
                (Normalize(item.GetProperty("title").GetString() ?? "") == Normalize(title) || Normalize(item.GetProperty("original_title").GetString() ?? "") == Normalize(title))).ToArray();
            if (matches.Length != 1) return new(matches.Length == 0 ? "lookup-no-match" : "lookup-ambiguous");
            long id = matches[0].GetProperty("id").GetInt64();
            if (id <= 0) return new("lookup-invalid-response");
            using var external = Get("movie/" + id.ToString(CultureInfo.InvariantCulture) + "/external_ids");
            if (external.RootElement.GetProperty("id").GetInt64() != id) return new("lookup-invalid-response");
            var imdb = external.RootElement.GetProperty("imdb_id");
            string? imdbId = imdb.ValueKind == JsonValueKind.Null ? null : imdb.GetString();
            if (imdbId is not null && !MovieMetadata.ValidId("imdb_id", imdbId)) return new("lookup-invalid-response");
            return new("tmdb-match", imdbId, id.ToString(CultureInfo.InvariantCulture), matches[0].TryGetProperty("poster_path", out var poster) && poster.ValueKind == JsonValueKind.String ? MediaArtwork.Path(poster.GetString()) : null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return new("lookup-timeout"); }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { return new("lookup-unavailable"); }
    }
    private static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToLowerInvariant();
}

internal sealed record EnrichedMovies(IReadOnlyList<RssEntry> Entries,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Ids, IReadOnlyDictionary<string, string> Status, IReadOnlyDictionary<string, string?> Posters);
internal static class MovieMetadata
{
    internal static readonly string[] Fields = ["imdb_id", "tmdb_id", "trakt_movie_id"];
    internal static bool ValidId(string key, string value) => MovieIdentifiers.IsValid(key, value);
    private static readonly Regex ImdbLink = new(@"https?://(?:www\.)?imdb\.com/title/(tt[0-9]{7,10})(?=[/\s?&#""'<]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    internal static EnrichedMovies Enrich(IReadOnlyList<RssEntry> entries, IMovieMetadataLookup lookup, DateOnly date, CancellationToken cancellation, bool lookupEnabled = true)
    {
        var output = new List<RssEntry>();
        var ids = new Dictionary<string, IReadOnlyDictionary<string, string>>(); var statuses = new Dictionary<string, string>();
        var cache = new Dictionary<(string, int), MovieLookupResult>();
        var posters = new Dictionary<string, string?>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation); budget.CancelAfter(TimeSpan.FromSeconds(6));
        foreach (var (entry, index) in entries.Select((e, i) => (e, i)))
        {
            cancellation.ThrowIfCancellationRequested();
            var found = new Dictionary<string, string>(); string status = "id-missing";
            // An item that cannot be used keeps its position and nothing is looked up for it.
            if (entry.Defect is not null)
            { output.Add(entry); ids["E" + (index + 1)] = found; statuses["E" + (index + 1)] = status; continue; }
            foreach (var field in Fields)
                if (entry.Fields.TryGetValue(field, out var value))
                {
                    string raw = value.Text ?? value.Integer?.ToString(CultureInfo.InvariantCulture) ?? "";
                    if (ValidId(field, raw)) found[field] = raw;
                }
            var linked = entry.Fields.Where(p => p.Key is "description" or "title" or "url" or "guid").SelectMany(p => ImdbLink.Matches(p.Value.Text ?? "").Select(m => m.Groups[1].Value.ToLowerInvariant())).Distinct().ToArray();
            bool conflicting = linked.Length > 1 || linked.Length == 1 && found.TryGetValue("imdb_id", out var supplied) && supplied != linked[0];
            if (conflicting) { found.Clear(); status = "id-conflict"; }
            else if (linked.Length == 1) found["imdb_id"] = linked[0];
            if (!conflicting && found.Count == 0)
            {
                var movie = TorrentClassifier.Name(entry.Title, date, cancellation);
                if (lookupEnabled && movie.Kind == "Movie" && movie.Year is { } year)
                {
                    var key = (movie.Title, year);
                    if (!cache.TryGetValue(key, out var result))
                    {
                        try { result = cache.Count >= 20 ? new("lookup-limit") : lookup.Lookup(movie.Title, year, budget.Token); }
                        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { result = new("lookup-timeout"); }
                        cache[key] = result;
                    }
                    status = result.Status;
                    if (result.Status == "tmdb-match") posters["E" + (index + 1)] = MediaArtwork.Path(result.PosterPath);
                    if (result.ImdbId is { } imdb && ValidId("imdb_id", imdb)) found["imdb_id"] = imdb;
                    if (result.TmdbId is { } tmdb && ValidId("tmdb_id", tmdb)) found["tmdb_id"] = tmdb;
                }
                else status = lookupEnabled ? "title-year-unrecognized" : "lookup-disabled";
            }
            else if (!conflicting) status = "feed-id";
            var fields = entry.Fields.Where(p => !Fields.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            foreach (var pair in found) fields[pair.Key] = new RssValue(pair.Value);
            output.Add(new(entry.Id, fields)); ids["E" + (index + 1)] = found; statuses["E" + (index + 1)] = status;
        }
        return new(output, ids, statuses, posters);
    }
}
