using FlexGet.Core.Execution;

namespace FlexGet.Api.Simulation;

public sealed record TmdbMedia(long Id, string Kind, string Title, string? OriginalTitle, int? Year,
    string? PosterUrl, string Overview, string? Date = null, string? Language = null, string? BackdropUrl = null);
public sealed record TmdbCandidates(string Status, int Page, int TotalPages, bool HasMore, TmdbMedia[] Items);
public sealed record MetadataAssociation(string Key, string Kind, string Name, int? Year, long? TmdbId,
    string Selection, TmdbMedia? Information, long Version, DateTimeOffset? UpdatedAt, string Status, DateTimeOffset? CheckedAt = null);
public sealed record MetadataReference(string Key, long? TmdbId, string Selection, string? Title, int? Year, string? PosterUrl)
{
    internal static MetadataReference? From(MetadataAssociation? association) => association is null ? null :
        new(association.Key, association.TmdbId, association.Selection, association.Information?.Title, association.Information?.Year, association.Information?.PosterUrl);
}
public sealed record MetadataTarget(string Kind, string Scope, string Identity, string Name, int? Year = null)
{
    public string Key => SeriesArtworkIdentity.Digest(Kind + "\0" + Scope + "\0" + Identity);
    internal static MetadataTarget Series(SeriesArtworkIdentity series) =>
        new("tv", series.Scope ?? series.SourceContext, series.SeriesId + ":" + SeriesMetadataNames.Normalize(series.Name), series.Name);
    internal static MetadataTarget? Movie(string title, int? year, IReadOnlyDictionary<string, string> identifiers)
    {
        foreach (var field in new[] { "imdb_id", "tmdb_id", "trakt_movie_id" })
            if (identifiers.TryGetValue(field, out var value) && MovieIdentifiers.IsValid(field, value))
                return new("movie", "movie-identities", field + "=" + value, title, year);
        return year is not null && SeriesMetadataNames.Safe(title)
            ? new("movie", "movie-title-year", SeriesMetadataNames.Normalize(title) + ":" + year, title, year) : null;
    }
    public override string ToString() => "Metadata target";
}
public sealed class MetadataProblem(string code, int status) : Exception(code)
{
    public int Status { get; } = status;
}
