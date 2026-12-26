using System.Globalization;
using System.Text.Json;

namespace FlexGet.Api.Simulation;

public sealed partial class TmdbSeriesArtwork
{
    private (string Status, JsonDocument? Document) ReadMetadata(string path, CancellationToken cancellation)
    {
        var credential = TmdbJson.Authentication(configuration);
        if (credential is null) return ("missing_credentials", null);
        if (!credential.IsValid) return ("provider_error", null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var handler = Handler?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2), MaxResponseHeadersLength = 16 };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            return ("ok", TmdbJson.Get(client, credential, path, timeout.Token));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return ("timeout", null); }
        catch (Exception e) when (ProviderFailure(e)) { return ("provider_error", null); }
    }
    private string Text(JsonElement item, string field, int maximum)
    {
        if (!item.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String) return "";
        var text = value.GetString()!;
        text = text[..Math.Min(text.Length, maximum)];
        var credential = TmdbJson.Authentication(configuration);
        if (credential is not null) text = text.Replace(credential.Value, "[withheld]", StringComparison.Ordinal);
        return RssSimulations.ReleaseTitle(text);
    }
    private TmdbMedia ParseMedia(JsonElement item, string kind)
    {
        long id = item.GetProperty("id").GetInt64();
        var title = Text(item, kind == "tv" ? "name" : "title", 512);
        if (id <= 0 || string.IsNullOrWhiteSpace(title)) throw new InvalidDataException();
        var date = Text(item, kind == "tv" ? "first_air_date" : "release_date", 32);
        int? year = date.Length >= 4 && int.TryParse(date[..4], CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1870 and <= 2100 ? parsed : null;
        var poster = Text(item, "poster_path", 160);
        return new(id, kind, title, Text(item, kind == "tv" ? "original_name" : "original_title", 512), year,
            MediaArtwork.Url(poster, 185), Text(item, "overview", 1600), date, Text(item, "original_language", 16),
            MediaArtwork.BackdropUrl(Text(item, "backdrop_path", 160)));
    }
    public TmdbCandidates Candidates(string kind, string query, int page, CancellationToken cancellation)
    {
        if (kind is not ("tv" or "movie") || !SeriesMetadataNames.Safe(query) || query.Length > 128 || page is < 1 or > 3)
            throw new MetadataProblem("metadata-search-invalid", 400);
        var (status, document) = ReadMetadata("search/" + kind + "?include_adult=false&query=" + Uri.EscapeDataString(query) + "&page=" + page, cancellation);
        using (document)
        {
            if (document is null) return new(status, page, 0, false, []);
            try
            {
                var root = document.RootElement;
                int pages = root.GetProperty("total_pages").GetInt32();
                if (pages < 0 || root.TryGetProperty("page", out var returned) && returned.GetInt32() != page) throw new InvalidDataException();
                var items = root.GetProperty("results").EnumerateArray().ToArray();
                if (items.Length > 20) throw new InvalidDataException();
                return new("ok", page, pages, page < Math.Min(pages, 3), items.Select(item => ParseMedia(item, kind)).DistinctBy(item => item.Id).ToArray());
            }
            catch (Exception e) when (ProviderFailure(e)) { return new("provider_error", page, 0, false, []); }
        }
    }
    public (string Status, TmdbMedia? Information) Information(string kind, long id, CancellationToken cancellation)
    {
        if (kind is not ("tv" or "movie") || id <= 0) throw new MetadataProblem("metadata-selection-invalid", 400);
        var (status, document) = ReadMetadata(kind + "/" + id.ToString(CultureInfo.InvariantCulture), cancellation);
        using (document)
        {
            if (document is null) return (status, null);
            try
            {
                var information = ParseMedia(document.RootElement, kind);
                return information.Id == id ? ("ok", information) : ("provider_error", null);
            }
            catch (Exception e) when (ProviderFailure(e)) { return ("provider_error", null); }
        }
    }
    public MetadataAssociation SelectMetadata(string owner, string key, long id, long version, CancellationToken cancellation)
    {
        var target = state?.MetadataTarget(owner, key) ?? throw new MetadataProblem("metadata-not-found", 404);
        if (state!.Metadata(owner, key)!.Version != version) throw new MetadataProblem("metadata-conflict", 409);
        var (status, info) = Information(target.Kind, id, cancellation);
        if (info is null) throw new MetadataProblem("metadata-" + status.Replace('_', '-'), 503);
        return state.SaveMetadata(owner, key, version, info, true);
    }
    public MetadataAssociation RefreshMetadata(string owner, string key, long version, CancellationToken cancellation)
    {
        var existing = state?.Metadata(owner, key) ?? throw new MetadataProblem("metadata-not-found", 404);
        if (existing.Version != version) throw new MetadataProblem("metadata-conflict", 409);
        if (existing.TmdbId is not { } id) return AutomaticMetadata(owner, key, cancellation);
        var (status, info) = Information(existing.Kind, id, cancellation);
        if (info is null) return state!.MetadataFailure(owner, key, version, status);
        if (info.PosterUrl is null && existing.Information?.PosterUrl is { } poster) info = info with { PosterUrl = poster };
        return state!.SaveMetadata(owner, key, version, info, false, refresh: true);
    }
    public MetadataAssociation AutomaticMetadata(string owner, string key, CancellationToken cancellation)
    {
        var existing = state?.Metadata(owner, key) ?? throw new MetadataProblem("metadata-not-found", 404);
        if (existing.Selection is "manual" or "cleared" || existing.TmdbId is not null) return existing;
        var target = state!.MetadataTarget(owner, key)!;
        if (existing.Kind == "movie" && target.Identity.StartsWith("tmdb_id=", StringComparison.Ordinal) &&
            long.TryParse(target.Identity[8..], CultureInfo.InvariantCulture, out var knownId))
        {
            var (knownStatus, knownInfo) = Information("movie", knownId, cancellation);
            return knownInfo is null ? state.MetadataFailure(owner, key, existing.Version, knownStatus) : SaveAutomatic(owner, existing, knownInfo);
        }
        if (existing.Kind == "movie" && target.Identity.StartsWith("imdb_id=", StringComparison.Ordinal) &&
            FlexGet.Core.Execution.MovieIdentifiers.IsValid("imdb_id", target.Identity[8..]))
        {
            var (findStatus, document) = ReadMetadata("find/" + target.Identity[8..] + "?external_source=imdb_id", cancellation);
            using (document)
            {
                if (document is null) return state.MetadataFailure(owner, key, existing.Version, findStatus);
                try
                {
                    var found = document.RootElement.GetProperty("movie_results").EnumerateArray().ToArray();
                    if (found.Length != 1) return state.MetadataFailure(owner, key, existing.Version, found.Length == 0 ? "no_match" : "ambiguous_match");
                    var candidate = ParseMedia(found[0], "movie");
                    var (detailStatus, detail) = Information("movie", candidate.Id, cancellation);
                    return detail is null ? state.MetadataFailure(owner, key, existing.Version, detailStatus) : SaveAutomatic(owner, existing, detail);
                }
                catch (Exception e) when (ProviderFailure(e)) { return state.MetadataFailure(owner, key, existing.Version, "provider_error"); }
            }
        }
        if (existing.Name.Length > 128 || existing.Kind == "movie" && existing.Year is null) return existing;
        var expected = SeriesMetadataNames.Normalize(existing.Name);
        var matches = new Dictionary<long, TmdbMedia>(); int total = 1;
        for (int page = 1; page <= Math.Max(1, total); page++)
        {
            var results = Candidates(existing.Kind, existing.Name, page, cancellation);
            if (results.Status != "ok") return state!.MetadataFailure(owner, key, existing.Version, results.Status);
            if (results.TotalPages > 3 || page > 1 && results.TotalPages != total)
                return state!.MetadataFailure(owner, key, existing.Version, "ambiguous_match");
            total = results.TotalPages;
            foreach (var item in results.Items)
                if ((SeriesMetadataNames.Normalize(item.Title) == expected || SeriesMetadataNames.Normalize(item.OriginalTitle ?? "") == expected) &&
                    (existing.Kind == "tv" || existing.Year is not null && item.Year == existing.Year)) matches[item.Id] = item;
            if (matches.Count > 1) return state!.MetadataFailure(owner, key, existing.Version, "ambiguous_match");
        }
        if (matches.Count != 1) return state!.MetadataFailure(owner, key, existing.Version, "no_match");
        var (status, info) = Information(existing.Kind, matches.Keys.Single(), cancellation);
        if (info is null) return state!.MetadataFailure(owner, key, existing.Version, status);
        if (!(SeriesMetadataNames.Normalize(info.Title) == expected || SeriesMetadataNames.Normalize(info.OriginalTitle ?? "") == expected) ||
            existing.Kind == "movie" && info.Year != existing.Year) return state!.MetadataFailure(owner, key, existing.Version, "no_match");
        if (info.PosterUrl is null && matches[info.Id].PosterUrl is { } poster) info = info with { PosterUrl = poster };
        return SaveAutomatic(owner, existing, info);
    }
    private MetadataAssociation SaveAutomatic(string owner, MetadataAssociation existing, TmdbMedia information)
    {
        try { return state!.SaveMetadata(owner, existing.Key, existing.Version, information, false); }
        catch (MetadataProblem e) when (e.Status == 409) { return state!.Metadata(owner, existing.Key)!; }
    }
    public SeriesArtworkResolution ResolveManaged(string owner, SeriesArtworkIdentity series, CancellationToken cancellation, bool allowNetwork = true)
    {
        if (state is null || string.IsNullOrEmpty(owner)) return Resolve(series, cancellation, allowNetwork);
        var association = PresentMetadata(owner, MetadataTarget.Series(series), cancellation, allowNetwork);
        if (association is null) return new("provider_error");
        string? path = null;
        const string prefix = "https://image.tmdb.org/t/p/w185";
        if (association.Information?.PosterUrl is { } url && url.StartsWith(prefix, StringComparison.Ordinal)) path = MediaArtwork.Path(url[prefix.Length..]);
        return new(association.Status, path, association.TmdbId) { Association = association };
    }
    public MetadataAssociation? PresentMetadata(string owner, MetadataTarget target, CancellationToken cancellation, bool allowNetwork)
    {
        if (state is null || string.IsNullOrEmpty(owner)) return null;
        try
        {
            var existing = state.RegisterMetadata(owner, target);
            if (existing.Selection is "manual" or "cleared" || existing.Information is not null || !allowNetwork) return existing;
            if (existing.CheckedAt is { } checkedAt && checkedAt.AddMinutes(5) > clock.GetUtcNow()) return existing;
            return AutomaticMetadata(owner, existing.Key, cancellation);
        }
        catch (OperationCanceledException)
        {
            var current = state.Metadata(owner, target.Key);
            return current is null ? null : state.MetadataFailure(owner, target.Key, current.Version, "timeout");
        }
        catch (Exception e) when (e is MetadataProblem or Microsoft.Data.Sqlite.SqliteException or IOException or InvalidDataException or JsonException) { return null; }
    }
}
