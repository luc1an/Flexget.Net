using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

internal sealed record HistoricalBaseline(string Id, string Owner, string SeriesId, string RequestId, string Digest,
    string Body, DateTimeOffset Confirmed);

public sealed partial class NativeStateStore
{
    internal Recovery.IHistoricalTechnicalCoverage? HistoricalCoverage { get; set; }
    internal DateTimeOffset HistoricalNow => timeProvider.GetUtcNow();

    internal (string Owner, string Series)[] BaselineSubjects()
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT owner,series_id FROM native_historical_baseline ORDER BY owner,series_id LIMIT 4097";
        using var r = cmd.ExecuteReader(); var result = new List<(string, string)>();
        while (r.Read())
        {
            if (result.Count == 4096) throw new InvalidDataException("baseline-overflow");
            result.Add((r.GetString(0), r.GetString(1)));
        }
        return [.. result];
    }

    internal void FenceBaselines(string? owner, string reason)
    {
        // Must succeed before a supported material mutation. A failed fence prevents the
        // mutation; restoring old configuration cannot erase a recorded review requirement.
        foreach (var subject in BaselineSubjects().Where(s => owner is null || s.Owner == owner))
            InvalidateBaseline(subject.Owner, subject.Series, reason);
        // A reviewed reconciliation interprets the source a supported mutation may change: it
        // needs review too, recorded as a material revision before the mutation (review R3).
        FenceReconciliations(owner, reason);
    }

    internal HistoricalBaseline? Baseline(string owner, string seriesId)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,owner,series_id,request_id,digest,body,confirmed FROM native_historical_baseline WHERE owner=@owner AND series_id=@series";
        cmd.Parameters.AddWithValue("@owner", owner); cmd.Parameters.AddWithValue("@series", seriesId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), Stamp(r.GetString(6))) : null;
    }

    internal static string HistoricalDigest(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    /// <summary>The challenges of the current member of the baseline chain (S9.1 Stage 5).</summary>
    internal string[] BaselineInvalidations(string owner, string seriesId)
    {
        using var db = Open();
        return FindHead(db, null, owner, seriesId) is { } head ? HeadInvalidations(db, null, head) : [];
    }

    /// <summary>Challenges the current member of the baseline chain, with its reference revision, atomically.</summary>
    internal void InvalidateBaseline(string owner, string seriesId, string reason)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        if (ChallengeHead(db, tx, owner, seriesId, reason, timeProvider.GetUtcNow())) AdvanceRevision(db, tx, owner, timeProvider.GetUtcNow());
        tx.Commit();
    }

    internal void EstablishBaseline(HistoricalBaseline baseline, long expectedRevision, CancellationToken cancellation)
    {
        if (HistoricalDigest(baseline.Body) != baseline.Digest) throw new NativeSeriesConflictException("baseline-audit-invalid");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var series = FindSeriesById(db, tx, baseline.Owner, baseline.SeriesId) ?? throw new NativeSeriesConflictException("series-unknown");
        if (IsFrozen(db, tx, baseline.Owner, baseline.SeriesId)) throw new NativeSeriesFrozenException();
        using (var revision = db.CreateCommand())
        {
            revision.Transaction = tx; revision.CommandText = "SELECT revision FROM native_evidence_revision WHERE owner=@owner";
            revision.Parameters.AddWithValue("@owner", baseline.Owner);
            if (Convert.ToInt64(revision.ExecuteScalar()) != expectedRevision) throw new NativeSeriesConflictException("baseline-stale");
        }
        if (series.HistoryState != NativeHistoryState.None) throw new NativeSeriesConflictException("baseline-history-ineligible");
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO native_historical_baseline VALUES(@id,@owner,@series,@request,@digest,@body,@now)";
            audit.Parameters.AddWithValue("@id", baseline.Id); audit.Parameters.AddWithValue("@owner", baseline.Owner);
            audit.Parameters.AddWithValue("@series", baseline.SeriesId); audit.Parameters.AddWithValue("@request", baseline.RequestId);
            audit.Parameters.AddWithValue("@digest", baseline.Digest); audit.Parameters.AddWithValue("@body", baseline.Body);
            audit.Parameters.AddWithValue("@now", Stamp(baseline.Confirmed)); audit.ExecuteNonQuery();
        }
        WriteHistoryState(db, tx, baseline.Owner, baseline.SeriesId, NativeHistoryState.InitializedEmpty, timeProvider.GetUtcNow());
        RecordReference(db, tx, baseline.Owner, baseline.SeriesId, "baseline-established", baseline.Id);
        cancellation.ThrowIfCancellationRequested(); tx.Commit();
    }

    internal void HistoricalIntegrity()
    {
        Recovery.HistoricalWork.Add(Recovery.HistoricalWorkKind.StateIntegrityCheck);
        using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "PRAGMA integrity_check";
        if (c.ExecuteScalar() as string != "ok") throw new InvalidDataException("historical-state-integrity");
    }
}
