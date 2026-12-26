using System.Text.Json;

namespace FlexGet.Api.State;

internal sealed record ExternalEpisodeEvidence(string Id, string Owner, string SeriesId, string Episode, string Kind,
    string Source, string? Fingerprint, DateTimeOffset Recorded, DateTimeOffset? Acquired,
    string? Quality, int? ProperCount, string Operator, string Reason, string Statement, string RequestId, string RequestDigest, string Body);
internal sealed record ExternalEvidenceStatus(string Id, string Owner, string EvidenceId, string Status, string? SupersededBy,
    string Operator, string Reason, string RequestId, string Digest, DateTimeOffset Recorded);

public sealed partial class NativeStateStore
{
    internal ExternalEpisodeEvidence[] ExternalEvidence(string owner, string seriesId)
    {
        RequireOwner(owner); using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT body FROM native_external_episode_evidence WHERE owner=@owner AND series_id=@series ORDER BY rowid LIMIT 4097";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
        using var r = c.ExecuteReader(); var list = new List<ExternalEpisodeEvidence>();
        while (r.Read())
        {
            if (list.Count == 4096) throw new NativeHistoryOverflowException("external-evidence-overflow");
            list.Add(JsonSerializer.Deserialize<ExternalEpisodeEvidence>(r.GetString(0)) ?? throw new InvalidDataException());
        }
        return [.. list];
    }

    internal ExternalEvidenceStatus[] ExternalStatuses(string owner, string seriesId)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT body FROM native_external_episode_status WHERE owner=@owner AND evidence_id IN (SELECT id FROM native_external_episode_evidence WHERE owner=@owner AND series_id=@series) ORDER BY rowid LIMIT 4097";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
        using var r = c.ExecuteReader(); var list = new List<ExternalEvidenceStatus>();
        while (r.Read())
        {
            if (list.Count == 4096) throw new NativeHistoryOverflowException("external-evidence-overflow");
            list.Add(JsonSerializer.Deserialize<ExternalEvidenceStatus>(r.GetString(0)) ?? throw new InvalidDataException());
        }
        return [.. list];
    }

    internal void RecordExternalEvidence(string owner, string seriesId, ExternalEpisodeEvidence[] records, long revision, CancellationToken cancellation)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var series = FindSeriesById(db, tx, owner, seriesId) ?? throw new NativeSeriesConflictException("series-unknown");
        if (IsFrozen(db, tx, owner, seriesId)) throw new NativeSeriesFrozenException();
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx; read.CommandText = "SELECT revision FROM native_evidence_revision WHERE owner=@owner";
            read.Parameters.AddWithValue("@owner", owner);
            if (Convert.ToInt64(read.ExecuteScalar()) != revision) throw new NativeSeriesConflictException("external-evidence-stale");
        }
        foreach (var record in records)
        {
            cancellation.ThrowIfCancellationRequested();
            if (record.Owner != owner || record.SeriesId != seriesId || !IsCanonicalEpisode(record.Episode) && !Execution.AcquisitionIdentity.IsSequence(record.Episode) ||
                Execution.AcquisitionIdentity.Contradicts(series.Identification, record.Episode)) throw new NativeSeriesConflictException("external-scope-invalid");
            using var c = db.CreateCommand(); c.Transaction = tx;
            c.CommandText = "INSERT INTO native_external_episode_evidence VALUES(@id,@owner,@series,@episode,@request,@digest,@body)";
            c.Parameters.AddWithValue("@id", record.Id); c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
            c.Parameters.AddWithValue("@episode", record.Episode); c.Parameters.AddWithValue("@request", record.RequestId);
            c.Parameters.AddWithValue("@digest", record.RequestDigest); c.Parameters.AddWithValue("@body", JsonSerializer.Serialize(record)); c.ExecuteNonQuery();
            // The current member of the baseline chain is challenged in the same transaction.
            ChallengeHead(db, tx, owner, seriesId, "external-evidence:" + record.Id, record.Recorded);
            RecordReference(db, tx, owner, seriesId, "external-evidence", record.Id);
        }
        if (records.Length != 0) AdvanceRevision(db, tx, owner, timeProvider.GetUtcNow());
        cancellation.ThrowIfCancellationRequested(); tx.Commit();
    }

    internal void RecordExternalStatus(string seriesId, ExternalEvidenceStatus status, CancellationToken cancellation)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (IsFrozen(db, tx, status.Owner, seriesId)) throw new NativeSeriesFrozenException();
        using (var scope = db.CreateCommand())
        {
            scope.Transaction = tx;
            scope.CommandText = "SELECT COUNT(*) FROM native_external_episode_evidence e WHERE e.id=@id AND e.owner=@owner AND e.series_id=@series AND (@replacement IS NULL OR EXISTS (SELECT 1 FROM native_external_episode_evidence r WHERE r.id=@replacement AND r.id<>e.id AND r.owner=e.owner AND r.series_id=e.series_id AND r.episode=e.episode))";
            scope.Parameters.AddWithValue("@id", status.EvidenceId); scope.Parameters.AddWithValue("@owner", status.Owner);
            scope.Parameters.AddWithValue("@series", seriesId); scope.Parameters.AddWithValue("@replacement", (object?)status.SupersededBy ?? DBNull.Value);
            if (Convert.ToInt64(scope.ExecuteScalar()) != 1) throw new NativeSeriesConflictException("external-scope-invalid");
        }
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "INSERT INTO native_external_episode_status VALUES(@id,@owner,@evidence,@request,@body)";
        c.Parameters.AddWithValue("@id", status.Id); c.Parameters.AddWithValue("@owner", status.Owner); c.Parameters.AddWithValue("@evidence", status.EvidenceId);
        c.Parameters.AddWithValue("@request", status.RequestId); c.Parameters.AddWithValue("@body", JsonSerializer.Serialize(status)); c.ExecuteNonQuery();
        // Status changes do not erase a prior challenge or authorize baseline supersession.
        RecordReference(db, tx, status.Owner, seriesId, "external-evidence-status", status.Id);
        AdvanceRevision(db, tx, status.Owner, timeProvider.GetUtcNow()); cancellation.ThrowIfCancellationRequested(); tx.Commit();
    }
}
