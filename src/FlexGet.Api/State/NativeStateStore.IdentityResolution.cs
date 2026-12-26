using FlexGet.Api.Series;
using FlexGet.StatefulCompatibility;

namespace FlexGet.Api.State;

public sealed partial class NativeStateStore
{
    /// <summary>
    /// The normal writer prevents cross-space name collisions. Refuse even a damaged private
    /// store instead of relying on ResolveSeries' canonical-name precedence in a comparison.
    /// </summary>
    internal bool HasUnambiguousSeriesIdentity(string owner, string seriesId, string canonicalName,
        string configuredName, CancellationToken cancellation)
    {
        RequireOwner(owner);
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        foreach (var name in new[] { canonicalName, configuredName })
        {
            cancellation.ThrowIfCancellationRequested();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id FROM native_series WHERE owner=@owner AND normalized_name=@name
                UNION
                SELECT series_id FROM native_series_alias WHERE owner=@owner AND normalized=@name
                LIMIT 2
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@name", SeriesReader.NormalizeName(name));
            using var row = command.ExecuteReader();
            if (!row.Read() || row.GetString(0) != seriesId || row.Read()) return false;
        }
        return true;
    }
}
