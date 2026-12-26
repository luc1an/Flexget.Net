using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    public sealed partial class NativeStateStore
    {
        private const int MaximumSeries = 4096;
        private const int MaximumSeriesAliases = 4096;
        private const int MaximumSeriesTasks = 256;
        private const int MaximumOwnerLength = 256;
        private const int MaximumNameLength = 128;
        private const int MaximumTaskLength = 256;

        /// <summary>
        /// Registers a native series record. The series starts as <see cref="NativeSeriesLifecycle.Discovered"/>
        /// with <see cref="NativeHistoryState.None"/>: a registered series has no history evidence
        /// at all. No episode is ever fabricated by this call, and the completeness of the
        /// history is not touched.
        /// </summary>
        internal NativeSeriesRecord RegisterSeries(string owner, string canonicalName, string? identification = null,
            string origin = "configured", CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var name = RequireName(canonicalName, "series name");
            var normalized = SeriesReader.NormalizeName(name);
            if (normalized.Length == 0) throw new NativeSeriesConflictException("A series name must normalize to a non-empty value.");
            var mode = identification ?? NativeIdentification.Auto;
            if (!NativeIdentification.IsKnown(mode)) throw new ArgumentException("Unsupported series identification.", nameof(identification));
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var result = RegisterSeries(db, transaction, owner, name, normalized, mode, origin);
            transaction.Commit();
            return result;
        }

        private NativeSeriesRecord RegisterSeries(SqliteConnection db, SqliteTransaction transaction, string owner,
            string name, string normalized, string mode, string origin)
        {
            var existing = FindSeries(db, transaction, owner, normalized);
            if (existing is not null)
            {
                return existing;
            }
            // A canonical name may not take the name of an alias of another series: the alias
            // would then resolve to two different series.
            if (AliasOwner(db, transaction, owner, normalized) is { } aliasOwner)
                throw new NativeSeriesConflictException("The series name is already an alias of another series.");
            var now = timeProvider.GetUtcNow();
            var id = OpaqueId("S", owner + "\0" + normalized);
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO native_series(id,owner,canonical_name,normalized_name,identification,begin_identifier,lifecycle,history_state,origin,created,updated)
                    VALUES(@id,@owner,@name,@normalized,@identification,NULL,'discovered','none',@origin,@now,@now)
                    """;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@owner", owner);
                insert.Parameters.AddWithValue("@name", name);
                insert.Parameters.AddWithValue("@normalized", normalized);
                insert.Parameters.AddWithValue("@identification", mode);
                insert.Parameters.AddWithValue("@origin", RequireText(origin, "origin"));
                insert.Parameters.AddWithValue("@now", Stamp(now));
                insert.ExecuteNonQuery();
            }
            RecordReference(db, transaction, owner, id, "identity-registered", origin);
            AdvanceRevision(db, transaction, owner, now);
            return FindSeriesById(db, transaction, owner, id)!;
        }

        /// <summary>One series of one owner.</summary>
        internal NativeSeriesRecord? GetSeries(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = SeriesColumns + " WHERE owner=@owner AND id=@id";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", seriesId);
            using var row = command.ExecuteReader();
            return row.Read() ? ReadSeries(row) : null;
        }

        /// <summary>
        /// Resolves a name to a series of one owner. The canonical name is tried first, then the
        /// alternative names. The normalization is the one of the compatibility layer; there is
        /// no second spelling rule.
        /// </summary>
        internal NativeSeriesRecord? ResolveSeries(string owner, string nameOrAlias, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var normalized = SeriesReader.NormalizeName(RequireName(nameOrAlias, "series name"));
            if (normalized.Length == 0) return null;
            using var db = Open();
            var direct = FindSeries(db, null, owner, normalized);
            if (direct is not null) return direct;
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT s.id,s.owner,s.canonical_name,s.normalized_name,s.identification,s.begin_identifier,s.lifecycle,s.history_state,s.origin,s.created,s.updated
                FROM native_series_alias a JOIN native_series s ON s.id=a.series_id AND s.owner=a.owner
                WHERE a.owner=@owner AND a.normalized=@normalized LIMIT 1
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@normalized", normalized);
            using var row = command.ExecuteReader();
            return row.Read() ? ReadSeries(row) : null;
        }

        /// <summary>Every series of one owner.</summary>
        internal IReadOnlyList<NativeSeriesRecord> ListSeries(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = SeriesColumns + " WHERE owner=@owner ORDER BY normalized_name LIMIT @limit";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@limit", MaximumSeries);
            using var row = command.ExecuteReader();
            var result = new List<NativeSeriesRecord>();
            while (row.Read()) result.Add(ReadSeries(row));
            return result;
        }

        /// <summary>
        /// Adds an alternative name to a series. The alias space of an owner is shared with the
        /// canonical name space, so an alias may never collide with the canonical name of another
        /// series or with the alias of another series.
        /// </summary>
        internal bool AddSeriesAlias(string owner, string seriesId, string alias, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var text = RequireName(alias, "alias");
            var normalized = SeriesReader.NormalizeName(text);
            if (normalized.Length == 0) throw new NativeSeriesConflictException("An alias must normalize to a non-empty value.");
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            if (normalized == series.NormalizedName)
            {
                // The canonical name of the series is already resolvable.
                transaction.Commit();
                return false;
            }
            var canonical = FindSeries(db, transaction, owner, normalized);
            if (canonical is not null && canonical.Id != seriesId)
                throw new NativeSeriesConflictException("The alias is the canonical name of another series.");
            var aliasOwner = AliasOwner(db, transaction, owner, normalized);
            if (aliasOwner is not null && aliasOwner != seriesId)
                throw new NativeSeriesConflictException("The alias belongs to another series.");
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO native_series_alias(id,owner,series_id,alias,normalized) VALUES(@id,@owner,@series,@alias,@normalized)
                    ON CONFLICT(owner,normalized) DO NOTHING
                    """;
                insert.Parameters.AddWithValue("@id", OpaqueId("A", owner + "\0" + normalized));
                insert.Parameters.AddWithValue("@owner", owner);
                insert.Parameters.AddWithValue("@series", seriesId);
                insert.Parameters.AddWithValue("@alias", text);
                insert.Parameters.AddWithValue("@normalized", normalized);
                if (insert.ExecuteNonQuery() == 0)
                {
                    transaction.Commit();
                    return false;
                }
            }
            StaleSourceEvidence(db, transaction, owner, seriesId);
            RecordReference(db, transaction, owner, seriesId, "identity-semantics", null);
            AdvanceRevision(db, transaction, owner, timeProvider.GetUtcNow());
            transaction.Commit();
            return true;
        }

        /// <summary>Removes an alternative name of a series.</summary>
        internal bool RemoveSeriesAlias(string owner, string seriesId, string alias, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var normalized = SeriesReader.NormalizeName(RequireName(alias, "alias"));
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            using var remove = db.CreateCommand();
            remove.Transaction = transaction;
            remove.CommandText = "DELETE FROM native_series_alias WHERE owner=@owner AND series_id=@series AND normalized=@normalized";
            remove.Parameters.AddWithValue("@owner", owner);
            remove.Parameters.AddWithValue("@series", seriesId);
            remove.Parameters.AddWithValue("@normalized", normalized);
            if (remove.ExecuteNonQuery() == 0)
            {
                transaction.Commit();
                return false;
            }
            StaleSourceEvidence(db, transaction, owner, seriesId);
            RecordReference(db, transaction, owner, seriesId, "identity-semantics", null);
            AdvanceRevision(db, transaction, owner, timeProvider.GetUtcNow());
            transaction.Commit();
            return true;
        }

        /// <summary>The alternative names of one series.</summary>
        internal IReadOnlyList<NativeSeriesAliasRecord> SeriesAliases(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT id,owner,series_id,alias,normalized FROM native_series_alias WHERE owner=@owner AND series_id=@series ORDER BY normalized LIMIT @limit";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@limit", MaximumSeriesAliases);
            using var row = command.ExecuteReader();
            var result = new List<NativeSeriesAliasRecord>();
            while (row.Read())
                result.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4)));
            return result;
        }

        /// <summary>
        /// Records which task refers to a series. The association is informational: the YAML
        /// stays the authoritative source of the subscription configuration.
        /// </summary>
        internal bool SetSeriesTask(string owner, string seriesId, string task, bool present, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (string.IsNullOrWhiteSpace(task) || task.Length > MaximumTaskLength) throw new ArgumentException("Unsupported task name.", nameof(task));
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            if (FindSeriesById(db, transaction, owner, seriesId) is null) throw new NativeSeriesConflictException("The series does not exist.");
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            var changed = WriteSeriesTask(db, transaction, owner, seriesId, task, present);
            if (changed == 0)
            {
                transaction.Commit();
                return false;
            }
            AdvanceRevision(db, transaction, owner, timeProvider.GetUtcNow());
            transaction.Commit();
            return true;
        }

        private static int WriteSeriesTask(SqliteConnection db, SqliteTransaction transaction, string owner,
            string seriesId, string task, bool present)
        {
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                if (present)
                {
                    command.CommandText = "INSERT INTO native_series_task(owner,series_id,task) VALUES(@owner,@series,@task) ON CONFLICT(owner,series_id,task) DO NOTHING";
                }
                else
                {
                    command.CommandText = "DELETE FROM native_series_task WHERE owner=@owner AND series_id=@series AND task=@task";
                }
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                command.Parameters.AddWithValue("@task", task);
                return command.ExecuteNonQuery();
            }
        }

        /// <summary>The tasks that refer to one series.</summary>
        internal IReadOnlyList<string> SeriesTasks(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT task FROM native_series_task WHERE owner=@owner AND series_id=@series ORDER BY task LIMIT @limit";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@limit", MaximumSeriesTasks);
            using var row = command.ExecuteReader();
            var result = new List<string>();
            while (row.Read()) result.Add(row.GetString(0));
            return result;
        }

        /// <summary>
        /// Sets the lifecycle stage of a series.
        /// <para>
        /// The stages that imply operational readiness — tracked and active — may only be
        /// entered when the history of the series is verified complete. The guard applies to
        /// the target stage, so no sequence of transitions reaches a readiness stage without
        /// that evidence.
        /// </para>
        /// </summary>
        internal NativeSeriesRecord SetSeriesLifecycle(string owner, string seriesId, NativeSeriesLifecycle lifecycle,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (RequiresVerifiedHistory(lifecycle) && series.HistoryState != NativeHistoryState.Complete)
                throw new NativeSeriesConflictException("A series may only be tracked or active when its history is complete.");
            var now = timeProvider.GetUtcNow();
            using (var update = db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE native_series SET lifecycle=@lifecycle, updated=@updated WHERE owner=@owner AND id=@id";
                update.Parameters.AddWithValue("@lifecycle", LifecycleText(lifecycle));
                update.Parameters.AddWithValue("@updated", Stamp(now));
                update.Parameters.AddWithValue("@owner", owner);
                update.Parameters.AddWithValue("@id", seriesId);
                update.ExecuteNonQuery();
            }
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
            return GetSeries(owner, seriesId, cancellation) ?? throw new NativeSeriesConflictException("The series could not be read back after it was updated.");
        }

        /// <summary>Sets the identification mode of a series.</summary>
        internal NativeSeriesRecord SetSeriesIdentification(string owner, string seriesId, string identification,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            if (!NativeIdentification.IsKnown(identification)) throw new ArgumentException("Unsupported series identification.", nameof(identification));
            return UpdateIdentification(owner, seriesId, identification, cancellation);
        }

        /// <summary>
        /// Sets a canonical begin identifier in the series' own numbering mode. A null value clears the begin.
        /// </summary>
        internal NativeSeriesRecord SetSeriesBegin(string owner, string seriesId, string? beginIdentifier,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            if (beginIdentifier is not null && !NativeIdentification.IsCanonical(series.Identification, beginIdentifier, begin: true))
                throw new ArgumentException("Unsupported begin identifier.", nameof(beginIdentifier));
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            var now = timeProvider.GetUtcNow();
            using (var update = db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE native_series SET begin_identifier=@value, updated=@updated WHERE owner=@owner AND id=@id";
                update.Parameters.AddWithValue("@value", (object?)beginIdentifier ?? DBNull.Value);
                update.Parameters.AddWithValue("@updated", Stamp(now));
                update.Parameters.AddWithValue("@owner", owner);
                update.Parameters.AddWithValue("@id", seriesId);
                if (update.ExecuteNonQuery() != 1) throw new NativeSeriesConflictException("The series does not exist.");
            }
            StaleSourceEvidence(db, transaction, owner, seriesId);
            RecordReference(db, transaction, owner, seriesId, "identity-semantics", null);
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
            return GetSeries(owner, seriesId, cancellation) ?? throw new NativeSeriesConflictException("The series could not be read back after it was updated.");
        }

        // An unresolved auto identity can become sequence only before evidence has been bound.
        private static void RequireCompatibleMode(SqliteConnection db, SqliteTransaction transaction,
            NativeSeriesRecord series, string mode)
        {
            if (series.Identification == mode ||
                series.Identification != NativeIdentification.Sequence && mode != NativeIdentification.Sequence) return;
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT 1 FROM native_episode_history WHERE owner=@owner AND series_id=@series
                UNION ALL SELECT 1 FROM native_season_history WHERE owner=@owner AND series_id=@series
                UNION ALL SELECT 1 FROM native_release_occurrence WHERE owner=@owner AND series_id=@series
                UNION ALL SELECT 1 FROM native_release_event WHERE owner=@owner AND series_id=@series AND episode IS NOT NULL
                UNION ALL SELECT 1 FROM native_external_episode_evidence WHERE owner=@owner AND series_id=@series
                UNION ALL SELECT 1 FROM native_series_source WHERE owner=@owner AND series_id=@series
                LIMIT 1
                """;
            command.Parameters.AddWithValue("@owner", series.Owner);
            command.Parameters.AddWithValue("@series", series.Id);
            if (series.Identification != NativeIdentification.Auto || series.BeginIdentifier is not null || command.ExecuteScalar() is not null)
                throw new NativeSeriesConflictException("identification-mismatch");
        }

        private NativeSeriesRecord UpdateIdentification(string owner, string seriesId, string identification,
            CancellationToken cancellation)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            if (IsFrozen(db, transaction, owner, seriesId)) throw new NativeSeriesFrozenException();
            var series = FindSeriesById(db, transaction, owner, seriesId) ?? throw new NativeSeriesConflictException("The series does not exist.");
            RequireCompatibleMode(db, transaction, series, identification);
            var now = timeProvider.GetUtcNow();
            using (var update = db.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE native_series SET identification=@value, updated=@updated WHERE owner=@owner AND id=@id";
                update.Parameters.AddWithValue("@value", identification);
                update.Parameters.AddWithValue("@updated", Stamp(now));
                update.Parameters.AddWithValue("@owner", owner);
                update.Parameters.AddWithValue("@id", seriesId);
                if (update.ExecuteNonQuery() != 1) throw new NativeSeriesConflictException("The series does not exist.");
            }
            StaleSourceEvidence(db, transaction, owner, seriesId);
            RecordReference(db, transaction, owner, seriesId, "identity-semantics", null);
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
            return GetSeries(owner, seriesId, cancellation) ?? throw new NativeSeriesConflictException("The series could not be read back after it was updated.");
        }

        private const string SeriesColumns =
            "SELECT id,owner,canonical_name,normalized_name,identification,begin_identifier,lifecycle,history_state,origin,created,updated FROM native_series";

        private static NativeSeriesRecord ReadSeries(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2),
            row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5),
            LifecycleValue(row.GetString(6)), HistoryValue(row.GetString(7)), row.GetString(8),
            Stamp(row.GetString(9)), Stamp(row.GetString(10)));

        private static NativeSeriesRecord? FindSeries(SqliteConnection db, SqliteTransaction? transaction, string owner, string normalized)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = SeriesColumns + " WHERE owner=@owner AND normalized_name=@normalized LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@normalized", normalized);
            using var row = command.ExecuteReader();
            return row.Read() ? ReadSeries(row) : null;
        }

        private static NativeSeriesRecord? FindSeriesById(SqliteConnection db, SqliteTransaction? transaction, string owner, string seriesId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = SeriesColumns + " WHERE owner=@owner AND id=@id LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", seriesId);
            using var row = command.ExecuteReader();
            return row.Read() ? ReadSeries(row) : null;
        }

        /// <summary>The series an alias belongs to, or null when the alias is free.</summary>
        private static string? AliasOwner(SqliteConnection db, SqliteTransaction? transaction, string owner, string normalized)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT series_id FROM native_series_alias WHERE owner=@owner AND normalized=@normalized LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@normalized", normalized);
            var value = command.ExecuteScalar();
            return value is null ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Whether the lifecycle stage implies that the series is operationally ready. A ready
        /// series claims that its history is verified.
        /// </summary>
        internal static bool RequiresVerifiedHistory(NativeSeriesLifecycle lifecycle) =>
            lifecycle is NativeSeriesLifecycle.Tracked or NativeSeriesLifecycle.Active;

        internal static string LifecycleText(NativeSeriesLifecycle lifecycle) => lifecycle switch
        {
            NativeSeriesLifecycle.Discovered => "discovered",
            NativeSeriesLifecycle.Identified => "identified",
            NativeSeriesLifecycle.Tracked => "tracked",
            NativeSeriesLifecycle.Active => "active",
            NativeSeriesLifecycle.Retired => "retired",
            _ => throw new ArgumentOutOfRangeException(nameof(lifecycle))
        };

        internal static NativeSeriesLifecycle LifecycleValue(string value) => value switch
        {
            "discovered" => NativeSeriesLifecycle.Discovered,
            "identified" => NativeSeriesLifecycle.Identified,
            "tracked" => NativeSeriesLifecycle.Tracked,
            "active" => NativeSeriesLifecycle.Active,
            "retired" => NativeSeriesLifecycle.Retired,
            _ => throw new InvalidDataException("Unsupported series lifecycle.")
        };

        internal static string HistoryText(NativeHistoryState state) => state switch
        {
            NativeHistoryState.None => "none",
            NativeHistoryState.Pending => "pending",
            NativeHistoryState.Complete => "complete",
            NativeHistoryState.Incomplete => "incomplete",
            NativeHistoryState.Conflicted => "conflicted",
            NativeHistoryState.InitializedEmpty => "initialized-empty",
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };

        internal static NativeHistoryState HistoryValue(string value) => value switch
        {
            "none" => NativeHistoryState.None,
            "pending" => NativeHistoryState.Pending,
            "complete" => NativeHistoryState.Complete,
            "incomplete" => NativeHistoryState.Incomplete,
            "conflicted" => NativeHistoryState.Conflicted,
            "initialized-empty" => NativeHistoryState.InitializedEmpty,
            _ => throw new InvalidDataException("Unsupported history state.")
        };

        private static void RequireOwner(string owner)
        {
            if (string.IsNullOrWhiteSpace(owner) || owner.Length > MaximumOwnerLength || owner.Any(char.IsControl))
                throw new ArgumentException("Unsupported owner.", nameof(owner));
        }

        private static string RequireName(string value, string what)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumNameLength || value.Any(c => c > 127 || char.IsControl(c)))
                throw new ArgumentException($"Unsupported {what}.", nameof(value));
            return value;
        }

        private static string RequireText(string value, string what)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl))
                throw new ArgumentException($"Unsupported {what}.", nameof(value));
            return value;
        }

        /// <summary>
        /// Whether the value is a canonical episode identifier, the form the acceptance
        /// evaluator requires. This is a format check only; it interprets nothing.
        /// </summary>
        internal static bool IsCanonicalEpisode(string identifier)
        {
            if (identifier.Length is < 6 or > 24 || identifier[0] != 'S') return false;
            var marker = identifier.IndexOf('E', 1);
            if (marker <= 1 || marker == identifier.Length - 1) return false;
            var season = identifier.AsSpan(1, marker - 1);
            var episode = identifier.AsSpan(marker + 1);
            if (season.IndexOfAnyExceptInRange('0', '9') >= 0 || episode.IndexOfAnyExceptInRange('0', '9') >= 0) return false;
            if (!int.TryParse(season, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s)) return false;
            if (!int.TryParse(episode, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var e)) return false;
            return identifier == string.Create(System.Globalization.CultureInfo.InvariantCulture, $"S{s:00}E{e:00}");
        }
    }
}
