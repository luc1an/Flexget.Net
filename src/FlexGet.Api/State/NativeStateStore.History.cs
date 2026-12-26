using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    public sealed partial class NativeStateStore
    {
        /// <summary>The number of episode history rows one series may hold.</summary>
        internal const int MaximumEpisodeHistory = 8192;
        /// <summary>The number of releases one episode may hold.</summary>
        internal const int MaximumEpisodeReleases = 1024;
        /// <summary>The number of seasons one series may hold.</summary>
        internal const int MaximumSeasonHistory = 1024;
        private const int MaximumQualityLength = 128;
        private const int MaximumProvenanceLength = 256;

        /// <summary>
        /// Records one episode of the history of a series.
        /// <para>
        /// The episode state says how far the episode has progressed. A submission is never a
        /// download: the stored downloaded flag follows the state, and the state never moves
        /// backwards. Recording the same episode again with an earlier state changes nothing.
        /// </para>
        /// <para>
        /// Nothing is inferred here. The caller states what is known; the store never promotes
        /// an episode to downloaded and never invents an episode.
        /// </para>
        /// </summary>
        /// <returns>True when the stored history changed.</returns>
        internal bool RecordEpisode(string owner, string seriesId, string identifier, string quality, int properCount,
            NativeEpisodeState state, string origin, string? provenance = null, string? importRun = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (string.IsNullOrWhiteSpace(quality) || quality.Length > MaximumQualityLength) throw new ArgumentException("Unsupported quality.", nameof(quality));
            if (properCount is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(properCount));
            if (provenance is { Length: > MaximumProvenanceLength }) throw new ArgumentException("Unsupported provenance.", nameof(provenance));
            var source = RequireText(origin, "origin");
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (!NativeIdentification.IsCanonical(series.Identification, identifier))
                throw new ArgumentException("Unsupported episode identifier.", nameof(identifier));
            if (importRun is not null) RequireImportWrite(db, transaction, owner, importRun, seriesId);
            var existing = ReadEpisodeRow(db, transaction, owner, seriesId, identifier, quality, properCount);
            if (existing is not null && Rank(existing.Value.State) >= Rank(state))
            {
                // The history never regresses. A repeated record changes nothing.
                transaction.Commit();
                return false;
            }
            var downloaded = state == NativeEpisodeState.Downloaded ? 1 : 0;
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO native_episode_history(id,owner,series_id,identifier,quality,proper_count,episode_state,downloaded,origin,provenance,import_run,recorded)
                    VALUES(@id,@owner,@series,@identifier,@quality,@proper,@state,@downloaded,@origin,@provenance,@import_run,@recorded)
                    ON CONFLICT(owner,series_id,identifier,quality,proper_count) DO UPDATE SET
                        episode_state=excluded.episode_state, downloaded=excluded.downloaded, origin=excluded.origin,
                        provenance=excluded.provenance, import_run=excluded.import_run, recorded=excluded.recorded
                    """;
                command.Parameters.AddWithValue("@id", OpaqueId("E", owner + "\0" + seriesId + "\0" + identifier + "\0" + quality + "\0" + properCount));
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.Parameters.AddWithValue("@identifier", identifier);
                command.Parameters.AddWithValue("@quality", quality);
                command.Parameters.AddWithValue("@proper", properCount);
                command.Parameters.AddWithValue("@state", EpisodeText(state));
                command.Parameters.AddWithValue("@downloaded", downloaded);
                command.Parameters.AddWithValue("@origin", source);
                command.Parameters.AddWithValue("@provenance", (object?)provenance ?? DBNull.Value);
                command.Parameters.AddWithValue("@import_run", (object?)importRun ?? DBNull.Value);
                command.Parameters.AddWithValue("@recorded", Stamp(now));
                command.ExecuteNonQuery();
            }
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
            return true;
        }

        /// <summary>The recorded episode history of one series.</summary>
        internal IReadOnlyList<NativeEpisodeRecord> EpisodeHistory(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT id,owner,series_id,identifier,quality,proper_count,downloaded,episode_state,origin,provenance,import_run,recorded
                FROM native_episode_history WHERE owner=@owner AND series_id=@series ORDER BY identifier, quality, proper_count LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            // One row beyond the bound: a history that does not fit fails instead of being
            // presented as a shorter, apparently complete one.
            command.Parameters.AddWithValue("@limit", MaximumEpisodeHistory + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeEpisodeRecord>();
            while (row.Read())
            {
                if (result.Count >= MaximumEpisodeHistory)
                    throw new NativeHistoryOverflowException(
                        $"The episode history of the series holds more than {MaximumEpisodeHistory} records.");
                result.Add(ReadEpisode(row));
            }
            return result;
        }

        /// <summary>The recorded episode history of one episode of one series.</summary>
        internal IReadOnlyList<NativeEpisodeRecord> EpisodeHistory(string owner, string seriesId, string identifier,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT id,owner,series_id,identifier,quality,proper_count,downloaded,episode_state,origin,provenance,import_run,recorded
                FROM native_episode_history WHERE owner=@owner AND series_id=@series AND identifier=@identifier
                ORDER BY quality, proper_count LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@identifier", identifier);
            command.Parameters.AddWithValue("@limit", MaximumEpisodeReleases + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeEpisodeRecord>();
            while (row.Read())
            {
                if (result.Count >= MaximumEpisodeReleases)
                    throw new NativeHistoryOverflowException(
                        $"The episode holds more than {MaximumEpisodeReleases} releases.");
                result.Add(ReadEpisode(row));
            }
            return result;
        }

        /// <summary>
        /// Records the season evidence of a series. A downloaded season pack is evidence, not
        /// permission: nothing in this milestone consumes it.
        /// </summary>
        /// <returns>True when the stored history changed.</returns>
        internal bool RecordSeason(string owner, string seriesId, int season, bool packDownloaded, string origin,
            string? importRun = null, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (season < 0) throw new ArgumentOutOfRangeException(nameof(season));
            var source = RequireText(origin, "origin");
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (series.Identification == NativeIdentification.Sequence) throw new NativeSeriesConflictException("identification-mismatch");
            if (importRun is not null) RequireImportWrite(db, transaction, owner, importRun, seriesId);
            var existing = ReadSeasonRow(db, transaction, owner, seriesId, season);
            if (existing == true && !packDownloaded)
            {
                // A downloaded season pack is never forgotten because a later record lacks it.
                transaction.Commit();
                return false;
            }
            if (existing is not null && existing.Value == packDownloaded)
            {
                transaction.Commit();
                return false;
            }
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO native_season_history(id,owner,series_id,season,pack_downloaded,origin,import_run,recorded)
                    VALUES(@id,@owner,@series,@season,@downloaded,@origin,@import_run,@recorded)
                    ON CONFLICT(owner,series_id,season) DO UPDATE SET
                        pack_downloaded=excluded.pack_downloaded, origin=excluded.origin,
                        import_run=excluded.import_run, recorded=excluded.recorded
                    """;
                command.Parameters.AddWithValue("@id", OpaqueId("H", owner + "\0" + seriesId + "\0" + season));
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.Parameters.AddWithValue("@season", season);
                command.Parameters.AddWithValue("@downloaded", packDownloaded ? 1 : 0);
                command.Parameters.AddWithValue("@origin", source);
                command.Parameters.AddWithValue("@import_run", (object?)importRun ?? DBNull.Value);
                command.Parameters.AddWithValue("@recorded", Stamp(now));
                command.ExecuteNonQuery();
            }
            // An import records its own evidence afterwards.
            if (importRun is null) StaleSourceEvidence(db, transaction, owner, seriesId);
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
            return true;
        }

        /// <summary>The recorded season evidence of one series.</summary>
        internal IReadOnlyList<NativeSeasonRecord> SeasonHistory(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT id,owner,series_id,season,pack_downloaded,origin,import_run,recorded
                FROM native_season_history WHERE owner=@owner AND series_id=@series ORDER BY season LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@limit", MaximumSeasonHistory + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeSeasonRecord>();
            while (row.Read())
            {
                if (result.Count >= MaximumSeasonHistory)
                    throw new NativeHistoryOverflowException(
                        $"The season history of the series holds more than {MaximumSeasonHistory} records.");
                result.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt32(3), row.GetInt64(4) == 1,
                    row.GetString(5), row.IsDBNull(6) ? null : row.GetString(6), Stamp(row.GetString(7))));
            }
            return result;
        }

        /// <summary>The completeness of the history evidence of one series.</summary>
        internal NativeHistoryState ReadHistoryState(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT history_state FROM native_series WHERE owner=@owner AND id=@id LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", seriesId);
            var value = command.ExecuteScalar();
            return value is null ? NativeHistoryState.None : HistoryValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!);
        }

        /// <summary>
        /// Marks the history of a series as pending. The import run that will produce the
        /// history must be running. It acquires the series the first time, exactly like
        /// <see cref="VerifyImportSeries"/>. A run that has lost the authority over a series
        /// it covered cannot mark it again.
        /// </summary>
        internal NativeSeriesRecord MarkHistoryPending(string owner, string seriesId, string importRunId,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, importRunId);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            var now = timeProvider.GetUtcNow();
            if (!AcquireSeries(db, transaction, owner, importRunId, series, now))
            {
                if (!IsAuthority(db, transaction, owner, importRunId, seriesId))
                    throw new NativeSeriesConflictException("The import run is no longer the verification authority of the series.");
                AwaitVerification(db, transaction, owner, importRunId, series, now);
            }
            var result = FindSeriesById(db, transaction, owner, seriesId)!;
            transaction.Commit();
            return result;
        }

        /// <summary>
        /// Marks the history of a series as complete and verified.
        /// <para>
        /// A completed import run alone is not enough. The run must have covered the series,
        /// must have finished successfully, must have no unresolved conflict for it and must
        /// still be its verification authority: no later run has acquired the series and
        /// nothing has invalidated it since.
        /// </para>
        /// <para>
        /// An empty episode table is not a shortcut. Without a completed run that covered the
        /// series the state stays unknown.
        /// </para>
        /// </summary>
        internal NativeSeriesRecord MarkHistoryComplete(string owner, string seriesId, string importRunId,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var run = RequireImportRun(db, transaction, owner, importRunId);
            if (run.Status != ImportStatusCompleted)
                throw new NativeSeriesConflictException("The import run has not completed.");
            if (!HasImportSeries(db, transaction, owner, importRunId, seriesId))
                throw new NativeSeriesConflictException("The import run did not cover the series.");
            if (UnresolvedConflicts(db, transaction, owner, importRunId, seriesId) > 0)
                throw new NativeSeriesConflictException("The import run has an unresolved conflict for the series.");
            if (!IsAuthority(db, transaction, owner, importRunId, seriesId))
                throw new NativeSeriesConflictException("The import run is no longer the verification authority of the series.");
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            var result = series.HistoryState == NativeHistoryState.Complete
                ? series
                : WriteHistoryState(db, transaction, owner, seriesId, NativeHistoryState.Complete, timeProvider.GetUtcNow());
            transaction.Commit();
            return result;
        }

        /// <summary>
        /// Marks the history of a series as incomplete. Only a run that acquires the series
        /// afterwards can complete it again.
        /// </summary>
        internal NativeSeriesRecord MarkHistoryIncomplete(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RevokeAuthority(db, transaction, owner, seriesId);
            var result = WriteHistoryState(db, transaction, owner, seriesId, NativeHistoryState.Incomplete, timeProvider.GetUtcNow());
            transaction.Commit();
            return result;
        }

        /// <summary>
        /// Marks the history of a series as conflicted. Only a run that acquires the series
        /// afterwards can complete it again.
        /// </summary>
        internal NativeSeriesRecord MarkHistoryConflicted(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RevokeAuthority(db, transaction, owner, seriesId);
            var result = WriteHistoryState(db, transaction, owner, seriesId, NativeHistoryState.Conflicted, timeProvider.GetUtcNow());
            transaction.Commit();
            return result;
        }

        /// <summary>
        /// Writes the completeness of a series and keeps the lifecycle honest.
        /// <para>
        /// A series that is tracked or active claims that its history is verified. When the
        /// completeness stops being complete, that claim is withdrawn in the same transaction:
        /// the series falls back to identified. A tracked or active series therefore never
        /// carries an unverified history, whichever order the operations arrive in.
        /// </para>
        /// </summary>
        private NativeSeriesRecord WriteHistoryState(SqliteConnection db, SqliteTransaction transaction, string owner, string seriesId,
            NativeHistoryState state, DateTimeOffset now)
        {
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            // A change of completeness is a material change of the historical reference.
            if (series.HistoryState != state) RecordReference(db, transaction, owner, seriesId, "history-state:" + HistoryText(state), null);
            var lifecycle = series.Lifecycle;
            if (state != NativeHistoryState.Complete && RequiresVerifiedHistory(lifecycle))
                lifecycle = NativeSeriesLifecycle.Identified;
            using (var update = db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE native_series SET history_state=@state, lifecycle=@lifecycle, updated=@updated WHERE owner=@owner AND id=@id";
                update.Parameters.AddWithValue("@state", HistoryText(state));
                update.Parameters.AddWithValue("@lifecycle", LifecycleText(lifecycle));
                update.Parameters.AddWithValue("@updated", Stamp(now));
                update.Parameters.AddWithValue("@owner", owner);
                update.Parameters.AddWithValue("@id", seriesId);
                update.ExecuteNonQuery();
            }
            AdvanceRevision(db, transaction, owner, now);
            return new(series.Id, series.Owner, series.CanonicalName, series.NormalizedName, series.Identification,
                series.BeginIdentifier, lifecycle, state, series.Origin, series.Created, now);
        }

        private static (NativeEpisodeState State, bool Downloaded)? ReadEpisodeRow(SqliteConnection db, SqliteTransaction? transaction,
            string owner, string seriesId, string identifier, string quality, int properCount)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT episode_state,downloaded FROM native_episode_history
                WHERE owner=@owner AND series_id=@series AND identifier=@identifier AND quality=@quality AND proper_count=@proper LIMIT 1
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@identifier", identifier);
            command.Parameters.AddWithValue("@quality", quality);
            command.Parameters.AddWithValue("@proper", properCount);
            using var row = command.ExecuteReader();
            if (!row.Read()) return null;
            return (EpisodeValue(row.GetString(0)), row.GetInt64(1) == 1);
        }

        private static bool? ReadSeasonRow(SqliteConnection db, SqliteTransaction? transaction, string owner, string seriesId, int season)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT pack_downloaded FROM native_season_history WHERE owner=@owner AND series_id=@series AND season=@season LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@season", season);
            using var row = command.ExecuteReader();
            return row.Read() ? row.GetInt64(0) == 1 : null;
        }

        private static NativeEpisodeRecord ReadEpisode(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2),
            row.GetString(3), row.GetString(4), row.GetInt32(5), row.GetInt64(6) == 1, EpisodeValue(row.GetString(7)), row.GetString(8),
            row.IsDBNull(9) ? null : row.GetString(9), row.IsDBNull(10) ? null : row.GetString(10), Stamp(row.GetString(11)));

        internal static string EpisodeText(NativeEpisodeState state) => state switch
        {
            NativeEpisodeState.Discovered => "discovered",
            NativeEpisodeState.Submitted => "submitted",
            NativeEpisodeState.Downloaded => "downloaded",
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };

        internal static NativeEpisodeState EpisodeValue(string value) => value switch
        {
            "discovered" => NativeEpisodeState.Discovered,
            "submitted" => NativeEpisodeState.Submitted,
            "downloaded" => NativeEpisodeState.Downloaded,
            _ => throw new InvalidDataException("Unsupported episode state.")
        };

        private static int Rank(NativeEpisodeState state) => state switch
        {
            NativeEpisodeState.Discovered => 0,
            NativeEpisodeState.Submitted => 1,
            NativeEpisodeState.Downloaded => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
    }
}
