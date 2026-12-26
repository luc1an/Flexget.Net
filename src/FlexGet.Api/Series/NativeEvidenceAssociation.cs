using FlexGet.Api.State;

namespace FlexGet.Api.Series;

internal sealed record NativeNameClaim(string SeriesId, string Normalized, bool Canonical, bool Exists);
internal sealed record EvidenceAssociation(string Kind, string? SeriesId, string[] Candidates)
{
    internal bool Is(string id) => SeriesId == id;
    internal bool Concerns(string id) => SeriesId == id || Candidates.Contains(id, StringComparer.Ordinal);
}

/// <summary>Owner-scoped current name graph; no alias creation or historical reassignment.</summary>
internal sealed class NativeEvidenceAssociation(IEnumerable<NativeNameClaim> claims)
{
    private readonly NativeNameClaim[] names = claims.ToArray();

    /// <summary>The owner's current name claims, for scoping a search for competing identities.</summary>
    internal IReadOnlyList<NativeNameClaim> Claims => names;

    internal EvidenceAssociation Resolve(string? explicitId, string? configured, string? canonical, bool historical = true)
    {
        var keys = new[] { configured, canonical }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => SeriesReader.NormalizeName(n!)).ToHashSet(StringComparer.Ordinal);
        var matching = names.Where(n => keys.Contains(n.Normalized)).ToArray();
        var ids = matching.Select(n => n.SeriesId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (explicitId is not null)
        {
            var exists = names.Any(n => n.Exists && n.SeriesId == explicitId);
            if (!exists || ids.Any(id => id != explicitId) || matching.Any(n => !n.Exists))
                return new("contradictory", null, ids.Append(explicitId).Distinct().ToArray());
            return new("explicit-native-id", explicitId, [explicitId]);
        }
        if (matching.Any(n => !n.Exists)) return new("contradictory", null, ids);
        if (ids.Length > 1) return new("ambiguous", null, ids);
        if (ids.Length == 0) return new("unbound", null, []);
        if (matching.Any(n => n.Canonical)) return new("unique-canonical", ids[0], ids);
        return historical ? new("insufficient-historical-context", null, ids) : new("unique-established-alias", ids[0], ids);
    }
}
