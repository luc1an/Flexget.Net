using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

public sealed partial class NativeStateStore
{
    internal NativeEvidenceAssociation Associations(string owner)
    {
        RequireOwner(owner); using var db = Open();
        return new(ReadNameClaims(db, null, owner));
    }

    private static NativeNameClaim[] ReadNameClaims(SqliteConnection db, SqliteTransaction? tx, string owner, string[]? selected = null)
    {
        using var c = db.CreateCommand(); c.Transaction = tx;
        var where = selected is null ? "" : " WHERE normalized IN (" + string.Join(',', selected.Select((_, i) => "@n" + i)) + ")";
        c.CommandText = "SELECT * FROM (SELECT id,normalized_name AS normalized,1 AS canonical,1 AS present FROM native_series WHERE owner=@owner " +
            "UNION ALL SELECT a.series_id,a.normalized,0,CASE WHEN s.id IS NULL THEN 0 ELSE 1 END FROM native_series_alias a " +
            "LEFT JOIN native_series s ON s.owner=a.owner AND s.id=a.series_id WHERE a.owner=@owner)" + where + " ORDER BY normalized,id LIMIT 8193";
        c.Parameters.AddWithValue("@owner", owner);
        if (selected is not null) for (int i = 0; i < selected.Length; i++) c.Parameters.AddWithValue("@n" + i, selected[i]);
        using var r = c.ExecuteReader(); var result = new List<NativeNameClaim>();
        while (r.Read())
        {
            if (result.Count == 8192) throw new NativeHistoryOverflowException("native-name-scope-overflow");
            result.Add(new(r.GetString(0), r.GetString(1), r.GetInt32(2) != 0, r.GetInt32(3) != 0));
        }
        return [.. result];
    }
}
