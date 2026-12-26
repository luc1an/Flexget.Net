namespace FlexGet.Api.State
{
    /// <summary>What is stored about one series, read in one transaction.</summary>
    /// <param name="Ordering">Whether <see cref="NativeStateStore.OrderedHistory"/> would return the history.</param>
    /// <param name="Contradiction">The contradiction of the source generation of the owner, if any.</param>
    /// <param name="StoredOccurrences">Every stored release occurrence, whatever its state.</param>
    /// <param name="VerifiedBy">The completed run that holds a complete history, or null.</param>
    internal sealed record NativeSeriesReport(NativeSeriesRecord Series, NativeOrderingStatus Ordering,
        NativeSourceEvidence Evidence, string? Contradiction, int StoredOccurrences, NativeImportRunRecord? VerifiedBy);

    public sealed partial class NativeStateStore
    {
        /// <summary>Reads one series of one owner for reporting. Never writes.</summary>
        /// <returns>Null when the owner has no such series.</returns>
        internal NativeSeriesReport? SeriesReport(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            if (FindSeriesById(db, transaction, owner, seriesId) is not { } series) return null;
            var ordering = ReadOrdered(db, transaction, owner, seriesId, cancellation).Status;
            var evidence = ReadSourceEvidence(db, transaction, owner, seriesId, ordering);
            var contradiction = ReadGeneration(db, transaction, owner)?.Contradiction;
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM native_release_occurrence WHERE owner=@owner AND series_id=@series";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            var occurrences = Convert.ToInt32(command.ExecuteScalar() ?? 0L);

            NativeImportRunRecord? verified = null;
            if (series.HistoryState == NativeHistoryState.Complete)
            {
                command.CommandText = "SELECT run_id FROM native_series_authority WHERE owner=@owner AND series_id=@series";
                if (command.ExecuteScalar() is string runId
                    && RequireImportRun(db, transaction, owner, runId) is { Status: ImportStatusCompleted } run)
                    verified = run;
            }
            return new(series, ordering, evidence, contradiction, occurrences, verified);
        }
    }
}
