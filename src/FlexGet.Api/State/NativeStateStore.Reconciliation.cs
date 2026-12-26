using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

/// <summary>An audited reconciliation of unsupported imported history (S9.1 Stage 5). Final once written.</summary>
internal sealed record HistoricalReconciliation(string Id, string Owner, string SeriesId, string RequestId, string Digest,
    string Outcome, string Body, DateTimeOffset Confirmed);

/// <summary>
/// The baseline that currently represents a series' audited historical interpretation: the
/// original audit, or the newest replacement in its supersession chain. Earlier members stay
/// stored with every challenge they received; none can become current again.
/// </summary>
internal sealed record BaselineHead(string Id, string Owner, string SeriesId, string RequestId, string Digest, string Body,
    DateTimeOffset Confirmed, bool Original, string? Supersedes);

/// <summary>One material change of a series' historical interpretation (S9.1 Stage 6).</summary>
internal sealed record ReferenceRevision(long Sequence, string Owner, string SeriesId, string Kind, string? Reference, DateTimeOffset Recorded);

public sealed partial class NativeStateStore
{
    /// <summary>
    /// Appends a material historical reference change. It must run inside the transaction of
    /// the change itself, so the change and its revision commit or roll back together: no
    /// supported material change can exist without its durable revision.
    /// </summary>
    private void RecordReference(SqliteConnection db, SqliteTransaction tx, string owner, string seriesId, string kind, string? reference)
    {
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "INSERT INTO native_reference_revision(owner,series_id,kind,reference,recorded) VALUES(@owner,@series,@kind,@reference,@now)";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId); c.Parameters.AddWithValue("@kind", kind);
        c.Parameters.AddWithValue("@reference", (object?)reference ?? DBNull.Value); c.Parameters.AddWithValue("@now", Stamp(timeProvider.GetUtcNow()));
        c.ExecuteNonQuery();
    }

    /// <summary>The newest material reference revision of a series; zero when none was ever recorded.</summary>
    internal long ReferenceSequence(string owner, string seriesId)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT COALESCE(MAX(sequence),0) FROM native_reference_revision WHERE owner=@owner AND series_id=@series";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
        return Convert.ToInt64(c.ExecuteScalar());
    }

    /// <summary>The material reference revisions of a series, oldest first, at most 4096.</summary>
    internal ReferenceRevision[] ReferenceRevisions(string owner, string seriesId)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT sequence,owner,series_id,kind,reference,recorded FROM native_reference_revision WHERE owner=@owner AND series_id=@series ORDER BY sequence LIMIT 4097";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
        using var r = c.ExecuteReader(); var list = new List<ReferenceRevision>();
        while (r.Read())
        {
            if (list.Count == 4096) throw new NativeHistoryOverflowException("reference-revision-overflow");
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), Stamp(r.GetString(5))));
        }
        return [.. list];
    }

    /// <summary>The newest reference revision of every series of an owner, in one read.</summary>
    internal IReadOnlyDictionary<string, long> ReferenceSequences(string owner)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT series_id,MAX(sequence) FROM native_reference_revision WHERE owner=@owner GROUP BY series_id";
        c.Parameters.AddWithValue("@owner", owner);
        using var r = c.ExecuteReader(); var result = new Dictionary<string, long>(StringComparer.Ordinal);
        while (r.Read()) result[r.GetString(0)] = r.GetInt64(1);
        return result;
    }

    private static BaselineHead? FindHead(SqliteConnection db, SqliteTransaction? tx, string owner, string seriesId)
    {
        BaselineHead? head;
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "SELECT id,owner,series_id,request_id,digest,body,confirmed FROM native_historical_baseline WHERE owner=@owner AND series_id=@series";
            c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
            using var r = c.ExecuteReader();
            if (!r.Read()) return null;
            head = new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), Stamp(r.GetString(6)), true, null);
        }
        // Follow the chain; UNIQUE(owner,supersedes) keeps it linear, so at most one member is current.
        for (var depth = 0; depth < 1024; depth++)
        {
            using var c = db.CreateCommand(); c.Transaction = tx;
            c.CommandText = "SELECT id,owner,series_id,request_id,digest,body,confirmed,supersedes FROM native_baseline_supersession WHERE owner=@owner AND series_id=@series AND supersedes=@current";
            c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId); c.Parameters.AddWithValue("@current", head.Id);
            using var r = c.ExecuteReader();
            if (!r.Read()) return head;
            head = new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), Stamp(r.GetString(6)), false, r.GetString(7));
        }
        throw new NativeHistoryOverflowException("baseline-supersession-chain-overflow");
    }

    /// <summary>The current member of the baseline chain of a series, or null without any baseline.</summary>
    internal BaselineHead? BaselineHead(string owner, string seriesId)
    {
        using var db = Open();
        return FindHead(db, null, owner, seriesId);
    }

    /// <summary>Every member of the chain, original first, with the challenges each received.</summary>
    internal (BaselineHead Baseline, string[] Invalidations)[] BaselineChain(string owner, string seriesId)
    {
        using var db = Open();
        var result = new List<(BaselineHead, string[])>();
        if (FindHead(db, null, owner, seriesId) is null) return [];
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT id,owner,series_id,request_id,digest,body,confirmed FROM native_historical_baseline WHERE owner=@owner AND series_id=@series";
            c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
            using var r = c.ExecuteReader(); r.Read();
            var original = new BaselineHead(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), Stamp(r.GetString(6)), true, null);
            result.Add((original, HeadInvalidations(db, null, original)));
        }
        var current = result[0].Item1.Id;
        for (var depth = 0; depth < 1024; depth++)
        {
            BaselineHead next;
            using (var c = db.CreateCommand())
            {
                c.CommandText = "SELECT id,owner,series_id,request_id,digest,body,confirmed,supersedes FROM native_baseline_supersession WHERE owner=@owner AND series_id=@series AND supersedes=@current";
                c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId); c.Parameters.AddWithValue("@current", current);
                using var r = c.ExecuteReader();
                if (!r.Read()) return [.. result];
                next = new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), Stamp(r.GetString(6)), false, r.GetString(7));
            }
            result.Add((next, HeadInvalidations(db, null, next)));
            current = next.Id;
        }
        throw new NativeHistoryOverflowException("baseline-supersession-chain-overflow");
    }

    private static string[] HeadInvalidations(SqliteConnection db, SqliteTransaction? tx, BaselineHead head)
    {
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = head.Original
            ? "SELECT reason FROM native_baseline_invalidation WHERE owner=@owner AND series_id=@series ORDER BY reason LIMIT 100"
            : "SELECT reason FROM native_supersession_invalidation WHERE owner=@owner AND baseline_id=@id ORDER BY reason LIMIT 100";
        c.Parameters.AddWithValue("@owner", head.Owner); c.Parameters.AddWithValue("@series", head.SeriesId); c.Parameters.AddWithValue("@id", head.Id);
        using var r = c.ExecuteReader(); var list = new List<string>(); while (r.Read()) list.Add(r.GetString(0)); return [.. list];
    }

    /// <summary>
    /// Records a challenge of the current baseline of a series, inside the caller's transaction.
    /// Returns whether a new challenge was recorded; a material change then also appends its
    /// reference revision.
    /// </summary>
    private bool ChallengeHead(SqliteConnection db, SqliteTransaction tx, string owner, string seriesId, string reason, DateTimeOffset at)
    {
        if (FindHead(db, tx, owner, seriesId) is not { } head) return false;
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = head.Original
            ? "INSERT OR IGNORE INTO native_baseline_invalidation VALUES(@owner,@series,@reason,@now)"
            : "INSERT OR IGNORE INTO native_supersession_invalidation VALUES(@owner,@series,@id,@reason,@now)";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId); c.Parameters.AddWithValue("@id", head.Id);
        c.Parameters.AddWithValue("@reason", reason); c.Parameters.AddWithValue("@now", Stamp(at));
        if (c.ExecuteNonQuery() == 0) return false;
        RecordReference(db, tx, owner, seriesId, "baseline-invalidated", head.Id);
        return true;
    }

    internal HistoricalReconciliation[] Reconciliations(string owner, string seriesId)
    {
        RequireOwner(owner); using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT id,owner,series_id,request_id,digest,outcome,body,confirmed FROM native_historical_reconciliation WHERE owner=@owner AND series_id=@series ORDER BY rowid LIMIT 4097";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
        using var r = c.ExecuteReader(); var list = new List<HistoricalReconciliation>();
        while (r.Read())
        {
            if (list.Count == 4096) throw new NativeHistoryOverflowException("reconciliation-overflow");
            list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), Stamp(r.GetString(7))));
        }
        return [.. list];
    }

    /// <summary>
    /// Records a reviewed reconciliation, its reference revision and the evidence revision
    /// together. The series' imported facts, diagnostics and history state are not touched.
    /// </summary>
    internal void RecordReconciliation(HistoricalReconciliation record, long expectedRevision, CancellationToken cancellation)
    {
        if (HistoricalDigest(record.Body) != record.Digest) throw new NativeSeriesConflictException("reconciliation-audit-invalid");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var series = FindSeriesById(db, tx, record.Owner, record.SeriesId) ?? throw new NativeSeriesConflictException("series-unknown");
        if (IsFrozen(db, tx, record.Owner, record.SeriesId)) throw new NativeSeriesFrozenException();
        RequireRevision(db, tx, record.Owner, expectedRevision, "reconciliation-stale");
        if (series.HistoryState is not (NativeHistoryState.Incomplete or NativeHistoryState.Conflicted))
            throw new NativeSeriesConflictException("reconciliation-history-ineligible");
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "INSERT INTO native_historical_reconciliation VALUES(@id,@owner,@series,@request,@digest,@outcome,@body,@now)";
            c.Parameters.AddWithValue("@id", record.Id); c.Parameters.AddWithValue("@owner", record.Owner); c.Parameters.AddWithValue("@series", record.SeriesId);
            c.Parameters.AddWithValue("@request", record.RequestId); c.Parameters.AddWithValue("@digest", record.Digest);
            c.Parameters.AddWithValue("@outcome", record.Outcome); c.Parameters.AddWithValue("@body", record.Body);
            c.Parameters.AddWithValue("@now", Stamp(record.Confirmed)); c.ExecuteNonQuery();
        }
        RecordReference(db, tx, record.Owner, record.SeriesId, "historical-reconciliation", record.Id);
        AdvanceRevision(db, tx, record.Owner, timeProvider.GetUtcNow());
        cancellation.ThrowIfCancellationRequested(); tx.Commit();
    }

    /// <summary>
    /// Supersedes the current, already challenged member of a baseline chain with an audited
    /// replacement. The superseded audit and every challenge it received stay as they are.
    /// </summary>
    internal void SupersedeBaseline(BaselineHead replacement, long expectedRevision, CancellationToken cancellation)
    {
        if (HistoricalDigest(replacement.Body) != replacement.Digest || replacement.Original || replacement.Supersedes is null)
            throw new NativeSeriesConflictException("supersession-audit-invalid");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var series = FindSeriesById(db, tx, replacement.Owner, replacement.SeriesId) ?? throw new NativeSeriesConflictException("series-unknown");
        if (IsFrozen(db, tx, replacement.Owner, replacement.SeriesId)) throw new NativeSeriesFrozenException();
        RequireRevision(db, tx, replacement.Owner, expectedRevision, "supersession-stale");
        if (series.HistoryState != NativeHistoryState.InitializedEmpty) throw new NativeSeriesConflictException("supersession-history-ineligible");
        var head = FindHead(db, tx, replacement.Owner, replacement.SeriesId) ?? throw new NativeSeriesConflictException("supersession-no-baseline");
        if (head.Id != replacement.Supersedes) throw new NativeSeriesConflictException("supersession-stale");
        // Only an interpretation that has been challenged can be superseded.
        if (HeadInvalidations(db, tx, head).Length == 0) throw new NativeSeriesConflictException("supersession-not-required");
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "INSERT INTO native_baseline_supersession VALUES(@id,@owner,@series,@supersedes,@request,@digest,@body,@now)";
            c.Parameters.AddWithValue("@id", replacement.Id); c.Parameters.AddWithValue("@owner", replacement.Owner);
            c.Parameters.AddWithValue("@series", replacement.SeriesId); c.Parameters.AddWithValue("@supersedes", replacement.Supersedes);
            c.Parameters.AddWithValue("@request", replacement.RequestId); c.Parameters.AddWithValue("@digest", replacement.Digest);
            c.Parameters.AddWithValue("@body", replacement.Body); c.Parameters.AddWithValue("@now", Stamp(replacement.Confirmed)); c.ExecuteNonQuery();
        }
        RecordReference(db, tx, replacement.Owner, replacement.SeriesId, "baseline-superseded", replacement.Id);
        AdvanceRevision(db, tx, replacement.Owner, timeProvider.GetUtcNow());
        cancellation.ThrowIfCancellationRequested(); tx.Commit();
    }

    private static void RequireRevision(SqliteConnection db, SqliteTransaction tx, string owner, long expected, string code)
    {
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "SELECT revision FROM native_evidence_revision WHERE owner=@owner";
        c.Parameters.AddWithValue("@owner", owner);
        if (Convert.ToInt64(c.ExecuteScalar()) != expected) throw new NativeSeriesConflictException(code);
    }

    /// <summary>Records that every reconciled series in scope needs review, as a material revision, in one transaction.</summary>
    internal void FenceReconciliations(string? owner, string reason)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        var subjects = new List<(string Owner, string Series)>();
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "SELECT DISTINCT owner,series_id FROM native_historical_reconciliation" + (owner is null ? "" : " WHERE owner=@owner") + " LIMIT 4097";
            if (owner is not null) c.Parameters.AddWithValue("@owner", owner);
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                if (subjects.Count == 4096) throw new NativeHistoryOverflowException("reconciliation-overflow");
                subjects.Add((r.GetString(0), r.GetString(1)));
            }
        }
        foreach (var (o, series) in subjects) RecordReference(db, tx, o, series, "reconciliation-review-required", reason);
        tx.Commit();
    }

    /// <summary>The import runs that covered a series, newest first.</summary>
    internal NativeImportRunRecord[] ImportRunsOf(string owner, string seriesId, CancellationToken cancellation = default)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        using (var db = Open())
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT run_id FROM native_import_series WHERE owner=@owner AND series_id=@series LIMIT 4097";
            c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@series", seriesId);
            using var r = c.ExecuteReader(); while (r.Read()) covered.Add(r.GetString(0));
        }
        return [.. ImportRuns(owner, cancellation).Where(run => covered.Contains(run.Id))];
    }
}
