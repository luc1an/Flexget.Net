using FlexGet.Api.Simulation;
using FlexGet.StatefulCompatibility;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>One release row of a legacy source, as an import states it.</summary>
    /// <param name="SourceReleaseId">The legacy release id. Ascending ids are the history order.</param>
    /// <param name="Quality">In the spelling of the release record the row belongs to.</param>
    /// <param name="TitleDigest">The digest of the source title, or null when it is unknown.</param>
    internal record NativeSourceOccurrence(long SourceReleaseId, string Identifier, string Quality, int ProperCount,
        bool Downloaded, string? TitleDigest = null);

    /// <summary>One stored release occurrence.</summary>
    /// <param name="ImportRun">The run that stored it, or that last saw it become downloaded.</param>
    internal sealed record NativeReleaseOccurrence(long SourceReleaseId, string Identifier, string Quality, int ProperCount,
        bool Downloaded, string ImportRun)
    {
        /// <summary>Whether a source row is still the same release. The downloaded flag may advance.</summary>
        internal bool SameRelease(NativeSourceOccurrence source) => source.SourceReleaseId == SourceReleaseId &&
            source.Identifier == Identifier && source.Quality == Quality && source.ProperCount == ProperCount;
    }

    /// <summary>Whether a series has a history in a known order, and if not, why.</summary>
    internal enum NativeOrderingStatus
    {
        Ordered,
        SeriesUnknown,
        /// <summary>The history of the series is not complete.</summary>
        HistoryNotComplete,
        /// <summary>
        /// The run that verified the series did not establish an order, or a release record
        /// has no occurrence behind it.
        /// </summary>
        OrderingUnknown,
        /// <summary>The records and the occurrences contradict each other, or cannot be read.</summary>
        OrderingInconsistent
    }

    /// <summary>
    /// The history of one series in the order the releases are to be evaluated.
    /// </summary>
    /// <param name="Releases">Empty unless <paramref name="Status"/> is ordered.</param>
    internal sealed record NativeOrderedHistory(NativeOrderingStatus Status, NativeSeriesRecord? Series,
        IReadOnlyList<NativeReleaseOccurrence> Releases, bool DownloadedSeasonPack)
    {
        /// <summary>
        /// The history in the form the acceptance evaluator takes, or null when there is no
        /// ordered history. A downloaded season pack is passed on, and the evaluator does not
        /// decide such a series. Nothing in the application calls this to make a decision.
        /// </summary>
        /// <param name="configuredName">The name candidates are parsed with.</param>
        internal EpisodeAcceptanceSnapshot? Snapshot(string configuredName)
        {
            if (Status != NativeOrderingStatus.Ordered || Series is null ||
                !NativeIdentification.SupportsHistory(Series.Identification) ||
                Series.Identification == NativeIdentification.Sequence && Releases.Count == 0) return null;
            return new(configuredName, true, Series.BeginIdentifier is null, !DownloadedSeasonPack,
                Releases.Select((release, index) => new EpisodeHistoryRecord("R" + (index + 1), release.Identifier,
                    LegacyHistory.StoredQuality(release.Quality)!, release.ProperCount, release.Downloaded)),
                Series.BeginIdentifier, Series.Identification == NativeIdentification.Sequence ? "sequence" : "ep");
        }
    }

    public sealed partial class NativeStateStore
    {
        /// <summary>
        /// Stores the release rows of a source for a series a running import holds, and records
        /// that this run established their order. All of it is one transaction.
        /// <para>
        /// A new row is added. A stored row may become downloaded. Nothing else about it may
        /// change, and nothing is removed: a differing row is refused as a whole, and the
        /// caller reports the conflict.
        /// </para>
        /// </summary>
        /// <param name="observe">Called after each row, inside the transaction.</param>
        /// <param name="source">
        /// The source evidence of the series. With it, the title digests that are known are
        /// stored in the generation it names, and its record is written in the same
        /// transaction. A stored title digest never changes.
        /// </param>
        /// <returns>The number of rows added or advanced.</returns>
        internal int RecordImportOccurrences(string owner, string runId, string seriesId,
            IReadOnlyList<NativeSourceOccurrence> occurrences, Action? observe = null, CancellationToken cancellation = default,
            NativeSeriesSourceInput? source = null)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            ArgumentNullException.ThrowIfNull(occurrences);
            if (occurrences.Count > MaximumEpisodeHistory ||
                occurrences.Select(item => item.SourceReleaseId).Distinct().Count() != occurrences.Count ||
                occurrences.Any(item => string.IsNullOrWhiteSpace(item.Quality) ||
                    item.Quality.Length > MaximumQualityLength || item.ProperCount is < 0 or > 100))
                throw new ArgumentException("Unsupported release occurrences.", nameof(occurrences));
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireImportWrite(db, transaction, owner, runId, seriesId);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (occurrences.Any(item => !NativeIdentification.IsCanonical(series.Identification, item.Identifier)))
                throw new ArgumentException("Unsupported release occurrences.", nameof(occurrences));
            var stored = ReadOccurrences(db, transaction, owner, seriesId, cancellation)
                .ToDictionary(row => row.SourceReleaseId);

            SqliteCommand Command(string sql)
            {
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.Parameters.AddWithValue("@run", runId);
                command.Parameters.AddWithValue("@recorded", Stamp(now));
                return command;
            }

            if (source is not null && ReadGeneration(db, transaction, owner)?.Id != source.GenerationId)
                throw new NativeSeriesConflictException("The source generation is not the one of the owner.");
            var titles = new Dictionary<long, string>();
            using (var command = Command("SELECT source_release_id,title_digest FROM native_release_title WHERE owner=@owner AND series_id=@series"))
            using (var row = command.ExecuteReader())
                while (row.Read()) titles.Add(row.GetInt64(0), row.GetString(1));

            var changed = 0;
            foreach (var item in occurrences)
            {
                cancellation.ThrowIfCancellationRequested();
                var existing = stored.GetValueOrDefault(item.SourceReleaseId);
                if (existing is not null && (!existing.SameRelease(item) || existing.Downloaded && !item.Downloaded))
                    throw new NativeSeriesConflictException("A stored release occurrence differs from the source.");
                if (existing is null || item.Downloaded && !existing.Downloaded)
                {
                    using var command = Command("""
                        INSERT INTO native_release_occurrence(owner,series_id,source_release_id,identifier,quality,proper_count,downloaded,import_run,recorded)
                        VALUES(@owner,@series,@id,@identifier,@quality,@proper,@downloaded,@run,@recorded)
                        ON CONFLICT(owner,series_id,source_release_id) DO UPDATE SET
                            downloaded=excluded.downloaded, import_run=excluded.import_run, recorded=excluded.recorded
                        """);
                    command.Parameters.AddWithValue("@id", item.SourceReleaseId);
                    command.Parameters.AddWithValue("@identifier", item.Identifier);
                    command.Parameters.AddWithValue("@quality", item.Quality);
                    command.Parameters.AddWithValue("@proper", item.ProperCount);
                    command.Parameters.AddWithValue("@downloaded", item.Downloaded ? 1 : 0);
                    command.ExecuteNonQuery();
                    changed++;
                }
                if (source is not null && item.TitleDigest is not null)
                {
                    if (!titles.TryGetValue(item.SourceReleaseId, out var held))
                    {
                        using var command = Command("""
                            INSERT INTO native_release_title(owner,series_id,source_release_id,generation_id,title_digest,import_run,recorded)
                            VALUES(@owner,@series,@id,@generation,@digest,@run,@recorded)
                            """);
                        command.Parameters.AddWithValue("@id", item.SourceReleaseId);
                        command.Parameters.AddWithValue("@generation", source.GenerationId);
                        command.Parameters.AddWithValue("@digest", item.TitleDigest);
                        command.ExecuteNonQuery();
                    }
                    else if (held != item.TitleDigest)
                        throw new NativeSeriesConflictException("A stored release title differs from the source.");
                }
                observe?.Invoke();
            }
            if (source is not null) WriteSeriesSource(db, transaction, owner, runId, seriesId, source, now);
            using (var marker = Command("""
                INSERT INTO native_history_ordering(owner,series_id,import_run,recorded) VALUES(@owner,@series,@run,@recorded)
                ON CONFLICT(owner,series_id) DO UPDATE SET import_run=excluded.import_run, recorded=excluded.recorded
                """))
                marker.ExecuteNonQuery();
            if (changed > 0) AdvanceRevision(db, transaction, owner, now);
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
            return changed;
        }

        /// <summary>
        /// The stored release occurrences of one series, by ascending source release id. This
        /// is the stored evidence whatever its state; <see cref="OrderedHistory"/> says whether
        /// it may be relied on.
        /// </summary>
        internal IReadOnlyList<NativeReleaseOccurrence> ReleaseOccurrences(string owner, string seriesId,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            return ReadOccurrences(db, transaction, owner, seriesId, cancellation);
        }

        /// <summary>
        /// The history of a series in evaluation order, read in one transaction and never
        /// written. It is returned only when all of this holds:
        /// <list type="bullet">
        /// <item>the history of the series is complete;</item>
        /// <item>the run that currently holds the verification authority is the run that
        /// established the order;</item>
        /// <item>every release record has an occurrence, every occurrence a record, and a
        /// record is downloaded exactly when one of its occurrences is.</item>
        /// </list>
        /// It is not authoritative for any decision.
        /// </summary>
        internal NativeOrderedHistory OrderedHistory(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            return ReadOrdered(db, transaction, owner, seriesId, cancellation);
        }

        private static NativeOrderedHistory ReadOrdered(SqliteConnection db, SqliteTransaction transaction, string owner,
            string seriesId, CancellationToken cancellation)
        {
            var series = FindSeriesById(db, transaction, owner, seriesId);
            NativeOrderedHistory Refused(NativeOrderingStatus status) => new(status, series, [], false);
            if (series is null) return Refused(NativeOrderingStatus.SeriesUnknown);
            if (series.HistoryState != NativeHistoryState.Complete) return Refused(NativeOrderingStatus.HistoryNotComplete);

            SqliteCommand Command(string sql)
            {
                cancellation.ThrowIfCancellationRequested();
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                return command;
            }

            using (var verified = Command("""
                SELECT 1 FROM native_history_ordering o
                JOIN native_series_authority a ON a.owner=o.owner AND a.series_id=o.series_id AND a.run_id=o.import_run
                WHERE o.owner=@owner AND o.series_id=@series
                """))
                if (verified.ExecuteScalar() is null) return Refused(NativeOrderingStatus.OrderingUnknown);

            var releases = ReadOccurrences(db, transaction, owner, seriesId, cancellation);
            var records = new Dictionary<(string, string, int), bool>();
            using (var command = Command("""
                SELECT identifier,quality,proper_count,downloaded FROM native_episode_history
                WHERE owner=@owner AND series_id=@series LIMIT @limit
                """))
            {
                command.Parameters.AddWithValue("@limit", MaximumEpisodeHistory + 1);
                using var row = command.ExecuteReader();
                while (row.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (records.Count >= MaximumEpisodeHistory)
                        throw new NativeHistoryOverflowException(
                            $"The episode history of the series holds more than {MaximumEpisodeHistory} records.");
                    records.Add((row.GetString(0), row.GetString(1), row.GetInt32(2)), row.GetInt64(3) == 1);
                }
            }

            // An explicit switch to an unsupported mode leaves previous episodic rows
            // readable for provenance checks. Snapshot still refuses that mode.
            var storedMode = series.Identification == NativeIdentification.Sequence ? NativeIdentification.Sequence : NativeIdentification.Episode;
            var evidence = releases.GroupBy(item => (item.Identifier, item.Quality, item.ProperCount))
                .ToDictionary(group => group.Key, group => group.Any(item => item.Downloaded));
            if (evidence.Any(item => !records.TryGetValue(item.Key, out var downloaded) || item.Value && !downloaded) ||
                series.BeginIdentifier is { } begin && !NativeIdentification.IsCanonical(storedMode, begin, begin: true) ||
                releases.Any(item => !NativeIdentification.IsCanonical(storedMode, item.Identifier) || LegacyHistory.StoredQuality(item.Quality) is null))
                return Refused(NativeOrderingStatus.OrderingInconsistent);
            if (records.Any(record => !evidence.TryGetValue(record.Key, out var downloaded) || record.Value && !downloaded))
                return Refused(NativeOrderingStatus.OrderingUnknown);

            using var packs = Command("SELECT 1 FROM native_season_history WHERE owner=@owner AND series_id=@series AND pack_downloaded=1 LIMIT 1");
            return new(NativeOrderingStatus.Ordered, series, releases, packs.ExecuteScalar() is not null);
        }

        private static List<NativeReleaseOccurrence> ReadOccurrences(SqliteConnection db, SqliteTransaction transaction,
            string owner, string seriesId, CancellationToken cancellation)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT source_release_id,identifier,quality,proper_count,downloaded,import_run FROM native_release_occurrence
                WHERE owner=@owner AND series_id=@series ORDER BY source_release_id LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@limit", MaximumEpisodeHistory + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeReleaseOccurrence>();
            while (row.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                // A history that does not fit fails instead of being presented as a shorter one.
                if (result.Count >= MaximumEpisodeHistory)
                    throw new NativeHistoryOverflowException(
                        $"The series holds more than {MaximumEpisodeHistory} release occurrences.");
                result.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetInt32(3), row.GetInt64(4) == 1,
                    row.GetString(5)));
            }
            return result;
        }
    }
}
