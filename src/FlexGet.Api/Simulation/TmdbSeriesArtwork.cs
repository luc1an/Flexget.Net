using System.Globalization;
using FlexGet.Api.State;
using System.Text.Json;

namespace FlexGet.Api.Simulation;

/// <summary>Bounded optional presentation metadata. Network work holds only a per-identity gate.</summary>
public sealed partial class TmdbSeriesArtwork(IConfiguration configuration, TimeProvider? timeProvider = null, NativeStateStore? state = null) : ISeriesArtworkLookup
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    internal Func<HttpMessageHandler>? Handler { get; init; }
    private sealed class CacheEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Users;
        internal DateTimeOffset Until, IdentityUntil;
        internal SeriesArtworkResolution? Result;
        internal long? VerifiedId;
    }
    private sealed record MetadataAlias(long TmdbId, string Title, int Year);
    private CacheEntry? Acquire(string key)
    {
        lock (gate)
        {
            if (!cache.TryGetValue(key, out var entry))
            {
                if (cache.Count >= 512)
                {
                    var victim = cache.FirstOrDefault(pair => pair.Value.Users == 0);
                    if (victim.Key is null) return null;
                    cache.Remove(victim.Key);
                }
                cache[key] = entry = new();
            }
            entry.Users++;
            return entry;
        }
    }
    private void Release(CacheEntry entry) { lock (gate) entry.Users--; }
    private static string Prefix(SeriesArtworkIdentity series) => "series:" + SeriesArtworkIdentity.Digest(series.SourceContext + ":" + series.SeriesId) + ":";
    public void Invalidate(SeriesArtworkIdentity series)
    {
        lock (gate)
            foreach (var key in cache.Keys.Where(key => key.StartsWith(Prefix(series), StringComparison.Ordinal)).ToArray()) cache.Remove(key);
    }
    public string? Lookup(string canonicalName, CancellationToken cancellation) =>
        Resolve(new("name-only", 0, canonicalName, []), cancellation).PosterPath;

    private MetadataAlias? Alias(string name)
    {
        var json = configuration["FLEXGET_SERIES_METADATA_ALIASES"];
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (json.Length > 16384) throw new InvalidDataException();
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
        var entries = document.RootElement.EnumerateObject().ToArray();
        if (entries.Length > 64) throw new InvalidDataException();
        var matches = entries.Where(item => SeriesMetadataNames.Normalize(item.Name) == SeriesMetadataNames.Normalize(name)).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1) throw new InvalidDataException();
        var value = matches[0].Value;
        var alias = new MetadataAlias(value.GetProperty("tmdbId").GetInt64(), value.GetProperty("title").GetString() ?? "", value.GetProperty("year").GetInt32());
        if (alias.TmdbId <= 0 || !SeriesMetadataNames.Safe(alias.Title) || alias.Year is < 1870 or > 2100) throw new InvalidDataException();
        return alias;
    }

    public SeriesArtworkResolution Resolve(SeriesArtworkIdentity series, CancellationToken cancellation, bool allowNetwork = true)
    {
        cancellation.ThrowIfCancellationRequested();
        var credential = TmdbJson.Authentication(configuration);
        if (credential is null) return new("missing_credentials");
        if (!credential.IsValid) return new("provider_error");
        if (!SeriesMetadataNames.Safe(series.Name)) return new("no_match");
        MetadataAlias? alias;
        try { alias = Alias(series.Name); }
        catch (Exception e) when (ProviderFailure(e)) { return new("provider_error"); }
        var names = new[] { series.Name }.Concat(series.AlternateNames.Where(SeriesMetadataNames.Safe).Order(StringComparer.Ordinal))
            .DistinctBy(SeriesMetadataNames.Normalize).Take(4).ToArray();
        // Imported provider caches are hints, never library identities. A named lookup
        // must agree with the library title before its ID/year can be verified by TMDb.
        if (alias is null && series.ImportedMetadata is { TmdbId: > 0, Year: >= 1870 and <= 2100 } imported &&
            SeriesMetadataNames.Safe(imported.Title) && names.Any(name => SeriesMetadataNames.Normalize(name) == SeriesMetadataNames.Normalize(imported.Title)))
            alias = new(imported.TmdbId, imported.Title, imported.Year);
        var key = Prefix(series) + SeriesArtworkIdentity.Digest(string.Join('\0', names) + "\0" + JsonSerializer.Serialize(alias));
        var entry = Acquire(key);
        if (entry is null) return new("timeout");
        bool acquired = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            // A cached result can still be used past the page's network acquisition limit.
            if (!allowNetwork && !entry.Gate.Wait(0)) return new("timeout");
            if (allowNetwork) entry.Gate.Wait(timeout.Token);
            acquired = true;
            var now = clock.GetUtcNow();
            if (entry.Result is { } cached && entry.Until > now && (entry.VerifiedId is null || entry.IdentityUntil > now))
                return cached.Status == "identity_resolved" ? cached with { Status = "cached_identity" } : cached;
            if (!allowNetwork) return new("timeout");
            using var handler = Handler?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2), MaxResponseHeadersLength = 16 };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            JsonDocument Get(string path) => TmdbJson.Get(client, credential, path, timeout.Token);
            SeriesArtworkResolution result;
            if (entry.VerifiedId is { } id && entry.IdentityUntil > now)
            {
                result = Details(Get, id, names, alias);
                if (result.TmdbId is not null && result.Status == "identity_resolved") result = result with { Status = "cached_identity" };
            }
            else if (alias is not null) result = Details(Get, alias.TmdbId, names, alias);
            else result = Search(Get, names);
            entry.Result = result;
            entry.Until = now.AddMinutes(result.Status is "identity_resolved" or "cached_identity" ? 60 : 5);
            if (result.TmdbId is { } verified)
            {
                if (entry.VerifiedId != verified || entry.IdentityUntil <= now) entry.IdentityUntil = now.AddHours(24);
                entry.VerifiedId = verified;
            }
            else entry.VerifiedId = null;
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { return Failure(entry, acquired, "timeout"); }
        catch (Exception e) when (ProviderFailure(e))
        { return Failure(entry, acquired, "provider_error"); }
        finally { if (acquired) entry.Gate.Release(); Release(entry); }
    }
    private SeriesArtworkResolution Failure(CacheEntry entry, bool acquired, string status)
    {
        var result = new SeriesArtworkResolution(status);
        if (acquired) { entry.Result = result; entry.Until = clock.GetUtcNow().AddMinutes(5); }
        return result;
    }
    private static bool ProviderFailure(Exception e) => e is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException;
    private static bool Matches(JsonElement item, IReadOnlySet<string> names) =>
        new[] { "name", "original_name" }.Any(field => item.TryGetProperty(field, out var name) && name.ValueKind == JsonValueKind.String && names.Contains(SeriesMetadataNames.Normalize(name.GetString()!)));
    private static SeriesArtworkResolution Poster(JsonElement item, long id) =>
        item.TryGetProperty("poster_path", out var poster) && poster.ValueKind == JsonValueKind.String && MediaArtwork.Path(poster.GetString()) is { } path
            ? new("identity_resolved", path, id) : new("missing_poster", TmdbId: id);
    private static SeriesArtworkResolution Details(Func<string, JsonDocument> get, long id, string[] names, MetadataAlias? alias)
    {
        using var result = get("tv/" + id.ToString(CultureInfo.InvariantCulture));
        var root = result.RootElement;
        if (root.GetProperty("id").GetInt64() != id) return new("provider_error");
        var expected = (alias is null ? names : [alias.Title]).Select(SeriesMetadataNames.Normalize).ToHashSet(StringComparer.Ordinal);
        if (!Matches(root, expected)) return new("no_match");
        if (alias is not null && (!root.TryGetProperty("first_air_date", out var date) || date.GetString() is not { Length: >= 4 } text || text[..4] != alias.Year.ToString(CultureInfo.InvariantCulture))) return new("no_match");
        return Poster(root, id);
    }
    private static SeriesArtworkResolution Search(Func<string, JsonDocument> get, string[] names)
    {
        var expected = names.Select(SeriesMetadataNames.Normalize).ToHashSet(StringComparer.Ordinal);
        var matches = new Dictionary<long, JsonElement>();
        int requests = 0;
        foreach (var name in names)
        {
            int pages = 1;
            for (int page = 1; page <= pages; page++)
            {
                if (++requests > 12) return new("provider_error");
                using var result = get("search/tv?include_adult=false&query=" + Uri.EscapeDataString(name) + "&page=" + page);
                var root = result.RootElement;
                int total = root.GetProperty("total_pages").GetInt32();
                if (total is < 0 or > 3 || page > 1 && total != pages || root.TryGetProperty("page", out var returned) && returned.GetInt32() != page) return new("provider_error");
                pages = Math.Max(1, total);
                foreach (var item in root.GetProperty("results").EnumerateArray())
                    if (Matches(item, expected))
                    {
                        long id = item.GetProperty("id").GetInt64();
                        if (id <= 0) return new("provider_error");
                        if (!matches.TryGetValue(id, out var existing) || Poster(existing, id).PosterPath is null) matches[id] = item.Clone();
                    }
                if (matches.Count > 1) return new("ambiguous_match");
            }
            // Alternate names are fallback search terms. A complete unique canonical
            // search already establishes identity and needs no extra alias requests.
            if (name == names[0] && matches.Count == 1) return Poster(matches.Values.Single(), matches.Keys.Single());
        }
        return matches.Count == 1 ? Poster(matches.Values.Single(), matches.Keys.Single()) : new("no_match");
    }

    public string? Movie(string tmdbId, CancellationToken cancellation)
    {
        if (!MovieMetadata.ValidId("tmdb_id", tmdbId)) return null;
        var credential = TmdbJson.Authentication(configuration);
        if (credential is null || !credential.IsValid) return null;
        var entry = Acquire("movie:" + tmdbId);
        if (entry is null) return null;
        bool acquired = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            entry.Gate.Wait(timeout.Token); acquired = true;
            if (entry.Result is { } hit && entry.Until > clock.GetUtcNow()) return hit.PosterPath;
            using var handler = Handler?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2), MaxResponseHeadersLength = 16 };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var result = TmdbJson.Get(client, credential, "movie/" + tmdbId, timeout.Token);
            var root = result.RootElement;
            string? path = null;
            if (root.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture) == tmdbId && root.TryGetProperty("poster_path", out var poster) && poster.ValueKind == JsonValueKind.String) path = MediaArtwork.Path(poster.GetString());
            entry.Result = new(path is null ? "missing_poster" : "identity_resolved", path);
            entry.Until = clock.GetUtcNow().AddMinutes(path is null ? 5 : 60);
            return path;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return null; }
        catch (Exception e) when (ProviderFailure(e)) { if (acquired) Failure(entry, true, "provider_error"); return null; }
        finally { if (acquired) entry.Gate.Release(); Release(entry); }
    }
}
