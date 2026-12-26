using System.Security.Cryptography;
using System.Text;

namespace FlexGet.Api.Simulation;

/// <summary>Presentation identity only; never used by the release parser or decision engine.</summary>
public sealed record SeriesArtworkIdentity(string SourceContext, long SeriesId, string Name, string[] AlternateNames, ImportedSeriesMetadata? ImportedMetadata = null)
{
    public string? Scope { get; init; }
    private static readonly Dictionary<string, string> scopes = new();
    internal static string PersistentScope(string databasePath, IConfiguration configuration)
    {
        if (configuration["FLEXGET_METADATA_SOURCE_SCOPE"] is { Length: > 0 and <= 128 } scope && !string.IsNullOrWhiteSpace(scope)) return Digest("library:" + scope);
        var signature = Source(databasePath);
        lock (scopes)
        {
            if (scopes.TryGetValue(signature, out var existing)) return existing;
            using var file = File.OpenRead(databasePath);
            if (file.Length > 128 * 1024 * 1024) throw new InvalidDataException();
            var path = Path.GetFullPath(databasePath);
            if (configuration["FLEXGET_SOURCE_UPLOAD_DIR"] is { Length: > 0 } root)
            {
                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var relative = Path.GetRelativePath(fullRoot, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (relative.Length == 2 && Guid.TryParseExact(relative[0], "N", out _)) path = Path.Combine(fullRoot, "library-database");
            }
            if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
            var value = Digest("snapshot:" + path + "\0" + Convert.ToHexStringLower(SHA256.HashData(file)));
            if (scopes.Count >= 16) scopes.Clear();
            scopes[signature] = value; return value;
        }
    }
    internal static string Source(string databasePath)
    {
        var file = new FileInfo(databasePath);
        var path = Path.GetFullPath(databasePath);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return Digest(path + "\0" + file.CreationTimeUtc.Ticks + ":" + file.LastWriteTimeUtc.Ticks + ":" + file.Length);
    }
    internal static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public override string ToString() => "Series artwork identity";
}

public sealed record ImportedSeriesMetadata(long TmdbId, string Title, int Year)
{
    public override string ToString() => "Imported TV metadata";
}

public sealed record SeriesArtworkResolution(string Status, string? PosterPath = null, long? TmdbId = null)
{
    public MetadataAssociation? Association { get; init; }
    public override string ToString() => Status;
}

internal static class SeriesMetadataNames
{
    // Compatibility normalization is deliberately separate: no changes to FlexGet's
    // normalize_series_name, subscriptions, release parsing, or acceptance rules.
    internal static string Normalize(string value)
    {
        var result = new StringBuilder();
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) result.Append(Rune.ToUpperInvariant(rune));
        return result.ToString();
    }

    internal static bool Safe(string value) => value.Length is > 0 and <= 512 &&
        !value.Any(char.IsControl) && !value.Contains("://", StringComparison.Ordinal) && !value.Contains('=') &&
        Normalize(value).Length > 0;
}
