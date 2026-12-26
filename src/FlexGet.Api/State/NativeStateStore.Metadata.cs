using System.Text.Json;
using FlexGet.Api.Simulation;
using FlexGet.Api.Execution;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

public sealed partial class NativeStateStore
{
    // Adopt already-selected episode artwork locally on startup. Reuse its key rather than
    // copying metadata, so old open dialogs and version/conflict checks remain valid.
    private static void InitializeSubmissionSeriesArtwork(SqliteConnection db)
    {
        var candidates = new List<(string Owner, string Identity, string Key, string Selection, long? Id, string Updated)>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                SELECT DISTINCT m.owner,m.name,m.key,m.selection,m.tmdb_id,COALESCE(m.updated,'')
                FROM native_media_metadata m JOIN native_submission_artwork a ON a.owner=m.owner AND a.metadata_key=m.key
                WHERE m.kind='tv' AND m.scope LIKE 'submission:exec-%' AND m.selection IN ('manual','automatic','cleared')
                """;
            using var row = command.ExecuteReader();
            while (row.Read())
                if (SubmissionSeriesArtwork.LegacyTarget(row.GetString(1)) is { } target)
                    candidates.Add((row.GetString(0), target.Identity, row.GetString(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetInt64(4), row.GetString(5)));
        }
        foreach (var group in candidates.GroupBy(item => (item.Owner, item.Identity)))
        {
            // Conflicting older per-entry choices need an explicit new choice, not a guess.
            if (group.Select(item => (Cleared: item.Selection == "cleared", item.Id)).Distinct().Count() != 1) continue;
            var chosen = group.OrderByDescending(item => item.Updated, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal).First();
            using var insert = db.CreateCommand();
            insert.CommandText = "INSERT OR IGNORE INTO native_submission_series_artwork(owner,identity,metadata_key) VALUES(@owner,@identity,@key)";
            insert.Parameters.AddWithValue("@owner", chosen.Owner); insert.Parameters.AddWithValue("@identity", chosen.Identity); insert.Parameters.AddWithValue("@key", chosen.Key); insert.ExecuteNonQuery();
        }
    }
    public MetadataAssociation RegisterSubmissionSeriesArtwork(string owner, MetadataTarget target)
    {
        if (target.Kind != "tv" || target.Scope != "submission-series") throw new MetadataProblem("metadata-target-invalid", 400);
        if (SubmissionSeriesArtworkForOwner(owner).TryGetValue(target.Identity, out var existing)) return existing;
        var registered = RegisterMetadata(owner, target);
        using var db = Open(); using var insert = db.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO native_submission_series_artwork(owner,identity,metadata_key) VALUES(@owner,@identity,@key)";
        insert.Parameters.AddWithValue("@owner", owner); insert.Parameters.AddWithValue("@identity", target.Identity); insert.Parameters.AddWithValue("@key", registered.Key); insert.ExecuteNonQuery();
        return SubmissionSeriesArtworkForOwner(owner)[target.Identity];
    }
    public IReadOnlyDictionary<string, MetadataAssociation> SubmissionSeriesArtworkForOwner(string owner)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = """
            SELECT a.identity,m.key,m.kind,m.name,m.year,m.tmdb_id,m.selection,m.body,m.version,m.updated,m.status,m.checked
            FROM native_submission_series_artwork a JOIN native_media_metadata m ON m.owner=a.owner AND m.key=a.metadata_key
            WHERE a.owner=@owner LIMIT 8192
            """;
        command.Parameters.AddWithValue("@owner", owner);
        using var row = command.ExecuteReader(); var result = new Dictionary<string, MetadataAssociation>(StringComparer.Ordinal);
        while (row.Read()) result[row.GetString(0)] = ReadSubmissionMetadata(row);
        return result;
    }
    private static MetadataAssociation ReadSubmissionMetadata(SqliteDataReader row) => new(row.GetString(1), row.GetString(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetInt32(4),
        row.IsDBNull(5) ? null : row.GetInt64(5), row.GetString(6), row.IsDBNull(7) ? null : JsonSerializer.Deserialize<TmdbMedia>(row.GetString(7)),
        row.GetInt64(8), row.IsDBNull(9) ? null : Stamp(row.GetString(9)), row.GetString(10), row.IsDBNull(11) ? null : Stamp(row.GetString(11)));
    // Presentation associations live separately from execution receipts and duplicate protection.
    public void SetSubmissionArtwork(string owner, string executionId, string entryId, string key)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO native_submission_artwork(owner,execution_id,entry_id,metadata_key)
            SELECT @owner,@execution,@entry,@key WHERE EXISTS(SELECT 1 FROM native_media_metadata WHERE owner=@owner AND key=@key)
            ON CONFLICT(owner,execution_id,entry_id) DO UPDATE SET metadata_key=excluded.metadata_key
            """;
        command.Parameters.AddWithValue("@owner", owner); command.Parameters.AddWithValue("@execution", executionId);
        command.Parameters.AddWithValue("@entry", entryId); command.Parameters.AddWithValue("@key", key);
        if (command.ExecuteNonQuery() != 1) throw new MetadataProblem("metadata-not-found", 404);
    }
    public IReadOnlyDictionary<string, MetadataAssociation> SubmissionArtwork(string owner, string executionId)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = """
            SELECT a.entry_id,m.key,m.kind,m.name,m.year,m.tmdb_id,m.selection,m.body,m.version,m.updated,m.status,m.checked
            FROM native_submission_artwork a JOIN native_media_metadata m ON m.owner=a.owner AND m.key=a.metadata_key
            WHERE a.owner=@owner AND a.execution_id=@execution LIMIT 100
            """;
        command.Parameters.AddWithValue("@owner", owner); command.Parameters.AddWithValue("@execution", executionId);
        using var row = command.ExecuteReader(); var result = new Dictionary<string, MetadataAssociation>(StringComparer.Ordinal);
        while (row.Read()) result[row.GetString(0)] = ReadSubmissionMetadata(row);
        return result;
    }
    internal IReadOnlyList<MetadataAssociation> SeriesLibraryMetadata(string owner)
    {
        RequireOwner(owner);
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = "SELECT name,key,kind,name,year,tmdb_id,selection,body,version,updated,status,checked FROM native_media_metadata WHERE owner=@owner AND kind='tv' ORDER BY key LIMIT 8192";
        command.Parameters.AddWithValue("@owner", owner);
        using var rows = command.ExecuteReader(); var result = new List<MetadataAssociation>();
        while (rows.Read()) result.Add(ReadSubmissionMetadata(rows));
        return result;
    }

    public MetadataAssociation RegisterMetadata(string owner, MetadataTarget target)
    {
        if (target.Kind is not ("tv" or "movie") || !SeriesMetadataNames.Safe(target.Name)) throw new MetadataProblem("metadata-target-invalid", 400);
        using var db = Open();
        using var insert = db.CreateCommand();
        insert.CommandText = """
            INSERT OR IGNORE INTO native_media_metadata(owner,key,kind,scope,identity,name,year)
            SELECT @owner,@key,@kind,@scope,@identity,@name,@year
            WHERE (SELECT count(*) FROM native_media_metadata WHERE owner=@owner)<8192
            """;
        insert.Parameters.AddWithValue("@owner", owner); insert.Parameters.AddWithValue("@key", target.Key);
        insert.Parameters.AddWithValue("@kind", target.Kind); insert.Parameters.AddWithValue("@scope", target.Scope);
        insert.Parameters.AddWithValue("@identity", target.Identity); insert.Parameters.AddWithValue("@name", target.Name);
        insert.Parameters.AddWithValue("@year", (object?)target.Year ?? DBNull.Value); insert.ExecuteNonQuery();
        return Metadata(owner, target.Key) ?? throw new MetadataProblem("metadata-capacity", 409);
    }
    public MetadataTarget? MetadataTarget(string owner, string key)
    {
        using var db = Open(); using var read = db.CreateCommand();
        read.CommandText = "SELECT kind,scope,identity,name,year FROM native_media_metadata WHERE owner=@owner AND key=@key";
        read.Parameters.AddWithValue("@owner", owner); read.Parameters.AddWithValue("@key", key);
        using var row = read.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetInt32(4)) : null;
    }
    public MetadataAssociation? Metadata(string owner, string key)
    {
        using var db = Open(); using var read = db.CreateCommand();
        read.CommandText = "SELECT kind,name,year,tmdb_id,selection,body,version,updated,status,checked FROM native_media_metadata WHERE owner=@owner AND key=@key";
        read.Parameters.AddWithValue("@owner", owner); read.Parameters.AddWithValue("@key", key);
        using var row = read.ExecuteReader();
        return row.Read() ? new(key, row.GetString(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetInt32(2),
            row.IsDBNull(3) ? null : row.GetInt64(3), row.GetString(4), row.IsDBNull(5) ? null : JsonSerializer.Deserialize<TmdbMedia>(row.GetString(5)),
            row.GetInt64(6), row.IsDBNull(7) ? null : Stamp(row.GetString(7)), row.GetString(8), row.IsDBNull(9) ? null : Stamp(row.GetString(9))) : null;
    }
    public MetadataAssociation SaveMetadata(string owner, string key, long version, TmdbMedia media, bool manual, bool refresh = false)
    {
        if (media.Id <= 0 || media.Kind is not ("tv" or "movie")) throw new MetadataProblem("metadata-selection-invalid", 400);
        using var db = Open(); using var update = db.CreateCommand();
        update.CommandText = """
            UPDATE native_media_metadata SET tmdb_id=@id,body=@body,selection=CASE WHEN @refresh=1 THEN selection ELSE @selection END,
                version=version+1,updated=@updated,checked=@updated,status=@status
            WHERE owner=@owner AND key=@key AND version=@version AND kind=@kind
            """ + (refresh ? " AND tmdb_id=@id AND selection IN ('automatic','manual')" : manual ? "" : " AND selection IN ('none','automatic') AND (tmdb_id IS NULL OR tmdb_id=@id)");
        update.Parameters.AddWithValue("@owner", owner); update.Parameters.AddWithValue("@key", key); update.Parameters.AddWithValue("@version", version);
        update.Parameters.AddWithValue("@id", media.Id); update.Parameters.AddWithValue("@body", JsonSerializer.Serialize(media));
        update.Parameters.AddWithValue("@kind", media.Kind); update.Parameters.AddWithValue("@refresh", refresh ? 1 : 0);
        update.Parameters.AddWithValue("@selection", manual ? "manual" : "automatic"); update.Parameters.AddWithValue("@updated", Stamp(timeProvider.GetUtcNow()));
        update.Parameters.AddWithValue("@status", media.PosterUrl is null ? "missing_poster" : "cached_identity");
        if (update.ExecuteNonQuery() != 1) throw new MetadataProblem("metadata-conflict", 409);
        return Metadata(owner, key)!;
    }
    public MetadataAssociation ClearMetadata(string owner, string key, long version)
    {
        using var db = Open(); using var update = db.CreateCommand();
        update.CommandText = "UPDATE native_media_metadata SET tmdb_id=NULL,body=NULL,selection='cleared',version=version+1,updated=NULL,checked=NULL,status='no_match' WHERE owner=@owner AND key=@key AND version=@version";
        update.Parameters.AddWithValue("@owner", owner); update.Parameters.AddWithValue("@key", key); update.Parameters.AddWithValue("@version", version);
        if (update.ExecuteNonQuery() != 1) throw new MetadataProblem("metadata-conflict", 409);
        return Metadata(owner, key)!;
    }
    public MetadataAssociation MetadataFailure(string owner, string key, long version, string status)
    {
        if (status is not ("provider_error" or "timeout" or "missing_credentials" or "ambiguous_match" or "no_match")) status = "provider_error";
        using var db = Open(); using var update = db.CreateCommand();
        update.CommandText = "UPDATE native_media_metadata SET status=@status,checked=@checked WHERE owner=@owner AND key=@key AND version=@version";
        update.Parameters.AddWithValue("@status", status); update.Parameters.AddWithValue("@checked", Stamp(timeProvider.GetUtcNow())); update.Parameters.AddWithValue("@owner", owner);
        update.Parameters.AddWithValue("@key", key); update.Parameters.AddWithValue("@version", version); update.ExecuteNonQuery();
        return Metadata(owner, key) ?? throw new MetadataProblem("metadata-not-found", 404);
    }
}
