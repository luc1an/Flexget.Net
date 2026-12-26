using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlexGet.Api.Simulation;

public interface ISeriesArtworkLookup
{
    string? Lookup(string canonicalName, CancellationToken cancellation);
    string? Movie(string tmdbId, CancellationToken cancellation) => null;
    SeriesArtworkResolution Resolve(SeriesArtworkIdentity series, CancellationToken cancellation, bool allowNetwork = true)
    {
        if (!allowNetwork) return new("timeout");
        var path = Lookup(series.Name, cancellation);
        return new(path is null ? "no_match" : "identity_resolved", path);
    }
    SeriesArtworkResolution ResolveManaged(string owner, SeriesArtworkIdentity series, CancellationToken cancellation, bool allowNetwork = true) => Resolve(series, cancellation, allowNetwork);
    void Invalidate(SeriesArtworkIdentity series) { }
}

internal static class MediaArtwork
{
    private static readonly Regex Poster = new(@"^/[A-Za-z0-9]{1,128}\.(?:jpg|png)\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    internal static string? Path(string? value) => value is not null && Poster.IsMatch(value) ? value : null;
    internal static string? Url(string? path, int width = 92) => Path(path) is { } safe ? "https://image.tmdb.org/t/p/" + (width == 185 ? "w185" : "w92") + safe : null;
    internal static string? BackdropUrl(string? path) => Path(path) is { } safe ? "https://image.tmdb.org/t/p/w1280" + safe : null;
}
