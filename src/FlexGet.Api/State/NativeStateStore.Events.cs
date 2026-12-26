using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>One fact of the execution ledger to project. It never carries a title.</summary>
    /// <param name="Kind">
    /// <c>observed</c>, which becomes <c>discovered</c> or <c>rediscovered</c>, or the outcome
    /// of an intent: <c>handed-off</c>, <c>reconciled</c>, <c>not-submitted</c>, <c>uncertain</c>.
    /// </param>
    /// <param name="LedgerSequence">Of the observation, or of the intent.</param>
    /// <param name="Refusal">Why the fact can never be placed in an order, or null.</param>
    internal sealed record NativeReleaseFact(string Kind, string ExecutionId, string EntryId, long LedgerSequence,
        string? ConfiguredSeries, string? CanonicalSeries, string? Episode, string? Quality, int? ProperCount,
        string? TitleDigest, string? Provenance = null, string? BaselineRun = null, string? Refusal = null);

    /// <summary>One stored event.</summary>
    internal sealed record NativeReleaseEvent(long Sequence, string Id, string LedgerId, string Kind, string ExecutionId,
        string EntryId, long LedgerSequence, string? ConfiguredSeries, string? CanonicalSeries, string? SeriesId,
        string? Episode, string? Quality, int? ProperCount, string? TitleDigest, string? Provenance, string? GenerationId,
        long? SourceReleaseId, string? BaselineRun, string? Refusal)
    {
        internal bool IsObservation => Kind is "discovered" or "rediscovered";
        internal bool IsHandoff => Kind is "handed-off" or "reconciled";
        internal bool HasIdentity => Episode is not null && Quality is not null && ProperCount is not null && TitleDigest is not null;
    }

    public sealed partial class NativeStateStore
    {
        private const int MaximumReleaseEvents = 200_000;

        /// <summary>The last ledger observation projected for an owner, or zero.</summary>
        internal long ObservationCheckpoint(string owner, string ledgerId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT observation_sequence FROM native_event_checkpoint WHERE owner=@owner AND ledger_id=@ledger";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@ledger", ledgerId);
            return command.ExecuteScalar() is long value ? value : 0;
        }

        /// <summary>The latest completed import run of an owner, or null.</summary>
        internal string? LatestCompletedImportRun(string owner)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT id FROM native_import_runs WHERE owner=@owner AND status='completed' ORDER BY rowid DESC LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            return command.ExecuteScalar() as string;
        }

        private static string EventId(string ledgerId, NativeReleaseFact fact) => "E" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\0', ledgerId, fact.ExecutionId, fact.EntryId,
                fact.Kind == "observed" ? "observed" : fact.Kind))));

        /// <summary>
        /// Projects one ledger fact in one transaction: the event and, for an observation, the
        /// checkpoint. A fact that is stored already changes nothing but the checkpoint. The
        /// series is only identified, never created, and only among this owner's series.
        /// </summary>
        /// <returns>True when an event was written.</returns>
        internal bool ProjectRelease(string owner, string ledgerId, NativeReleaseFact fact, Action? beforeCommit = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            var id = EventId(ledgerId, fact);
            var now = timeProvider.GetUtcNow();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);

            SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
            {
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@ledger", ledgerId);
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                return command;
            }

            bool stored;
            using (var existing = Command("SELECT 1 FROM native_release_event WHERE id=@id", ("@id", id)))
                stored = existing.ExecuteScalar() is not null;
            if (!stored)
            {
                var (seriesId, ambiguous) = IdentifySeries(db, transaction, owner, fact.CanonicalSeries, fact.ConfiguredSeries);
                var refusal = fact.Refusal ?? (ambiguous ? "series-identity-ambiguous" : null);
                var kind = fact.Kind;
                string? generation = null;
                long? sourceRelease = null;
                if (kind == "observed")
                {
                    kind = "discovered";
                    if (refusal is null && fact is { Episode: { } episode, Quality: { } quality, ProperCount: { } proper, TitleDigest: { } digest })
                    {
                        if (seriesId is not null)
                        {
                            using var imported = Command("""
                                SELECT o.source_release_id,o.quality,t.generation_id FROM native_release_occurrence o
                                JOIN native_release_title t ON t.owner=o.owner AND t.series_id=o.series_id AND t.source_release_id=o.source_release_id
                                WHERE o.owner=@owner AND o.series_id=@series AND o.identifier=@episode AND o.proper_count=@proper
                                    AND t.title_digest=@digest ORDER BY o.source_release_id
                                """, ("@series", seriesId), ("@episode", episode), ("@proper", proper), ("@digest", digest));
                            using var row = imported.ExecuteReader();
                            while (sourceRelease is null && row.Read())
                                if (SameQuality(row.GetString(1), quality))
                                    (sourceRelease, generation) = (row.GetInt64(0), row.GetString(2));
                        }
                        using var earlier = Command("""
                            SELECT series_id,configured_series,canonical_series,quality FROM native_release_event
                            WHERE owner=@owner AND kind IN ('discovered','rediscovered') AND refusal IS NULL
                                AND episode=@episode AND proper_count=@proper AND title_digest=@digest
                            """, ("@episode", episode), ("@proper", proper), ("@digest", digest));
                        using var rows = earlier.ExecuteReader();
                        var again = sourceRelease is not null;
                        while (!again && rows.Read())
                            again = SameQuality(rows.GetString(3), quality) && (seriesId is not null && !rows.IsDBNull(0)
                                ? rows.GetString(0) == seriesId
                                : SharesName(fact, rows.IsDBNull(1) ? null : rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2)));
                        if (again) kind = "rediscovered";
                    }
                }
                using var insert = Command("""
                    INSERT INTO native_release_event(id,owner,ledger_id,kind,execution_id,entry_id,ledger_sequence,configured_series,
                        canonical_series,series_id,episode,quality,proper_count,title_digest,provenance,generation_id,source_release_id,
                        baseline_run,refusal,recorded)
                    VALUES(@id,@owner,@ledger,@kind,@execution,@entry,@sequence,@configured,@canonical,@series,@episode,@quality,
                        @proper,@digest,@provenance,@generation,@source,@baseline,@refusal,@recorded)
                    """,
                    ("@id", id), ("@kind", kind), ("@execution", fact.ExecutionId), ("@entry", fact.EntryId),
                    ("@sequence", fact.LedgerSequence), ("@configured", fact.ConfiguredSeries), ("@canonical", fact.CanonicalSeries),
                    ("@series", ambiguous ? null : seriesId), ("@episode", fact.Episode), ("@quality", fact.Quality),
                    ("@proper", fact.ProperCount), ("@digest", fact.TitleDigest), ("@provenance", fact.Provenance),
                    ("@generation", generation), ("@source", sourceRelease), ("@baseline", fact.BaselineRun),
                    ("@refusal", refusal), ("@recorded", Stamp(now)));
                insert.ExecuteNonQuery();
            }
            if (fact.Kind == "observed")
            {
                using var checkpoint = Command("""
                    INSERT INTO native_event_checkpoint(owner,ledger_id,observation_sequence) VALUES(@owner,@ledger,@sequence)
                    ON CONFLICT(owner,ledger_id) DO UPDATE SET observation_sequence=MAX(observation_sequence,excluded.observation_sequence)
                    """, ("@sequence", fact.LedgerSequence));
                checkpoint.ExecuteNonQuery();
            }
            beforeCommit?.Invoke();
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
            return !stored;
        }

        /// <summary>The ids of the events stored for an owner and ledger.</summary>
        internal IReadOnlySet<string> ReleaseEventIds(string owner, string ledgerId)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT id FROM native_release_event WHERE owner=@owner AND ledger_id=@ledger";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@ledger", ledgerId);
            using var row = command.ExecuteReader();
            var result = new HashSet<string>(StringComparer.Ordinal);
            while (row.Read()) result.Add(row.GetString(0));
            return result;
        }

        internal static string ReleaseEventId(string ledgerId, NativeReleaseFact fact) => EventId(ledgerId, fact);

        /// <summary>Every event of an owner in ledger order of its observations. More than the bound fails.</summary>
        internal IReadOnlyList<NativeReleaseEvent> ReleaseEvents(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT sequence,id,ledger_id,kind,execution_id,entry_id,ledger_sequence,configured_series,canonical_series,series_id,
                    episode,quality,proper_count,title_digest,provenance,generation_id,source_release_id,baseline_run,refusal
                FROM native_release_event WHERE owner=@owner ORDER BY ledger_id,ledger_sequence,sequence LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@limit", MaximumReleaseEvents + 1);
            using var row = command.ExecuteReader();
            string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
            var result = new List<NativeReleaseEvent>();
            while (row.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (result.Count >= MaximumReleaseEvents)
                    throw new NativeHistoryOverflowException($"More than {MaximumReleaseEvents} release events are stored.");
                result.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
                    row.GetString(5), row.GetInt64(6), Text(7), Text(8), Text(9), Text(10), Text(11),
                    row.IsDBNull(12) ? null : row.GetInt32(12), Text(13), Text(14), Text(15),
                    row.IsDBNull(16) ? null : row.GetInt64(16), Text(17), Text(18)));
            }
            return result;
        }

        /// <summary>
        /// For each titled imported release of a series, the position among the import runs of
        /// the one that first stored its title; and the position of each run of the owner.
        /// </summary>
        internal (IReadOnlyDictionary<long, long> TitleRuns, IReadOnlyDictionary<string, long> Runs) ImportPositions(string owner, string seriesId)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            var runs = new Dictionary<string, long>(StringComparer.Ordinal);
            command.CommandText = "SELECT id,rowid FROM native_import_runs WHERE owner=@owner";
            using (var row = command.ExecuteReader())
                while (row.Read()) runs.Add(row.GetString(0), row.GetInt64(1));
            var titles = new Dictionary<long, long>();
            command.CommandText = "SELECT source_release_id,import_run FROM native_release_title WHERE owner=@owner AND series_id=@series";
            using (var row = command.ExecuteReader())
                while (row.Read())
                    titles.Add(row.GetInt64(0), runs.GetValueOrDefault(row.GetString(1), long.MaxValue));
            return (titles, runs);
        }

        /// <summary>
        /// The one series of an owner that the names of a release resolve to. Two names that
        /// resolve to different series identify neither.
        /// </summary>
        private (string? SeriesId, bool Ambiguous) IdentifySeries(SqliteConnection db, SqliteTransaction transaction, string owner,
            params string?[] names)
        {
            var selected = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => SeriesReader.NormalizeName(n!)).Distinct().ToArray();
            if (selected.Length == 0) return (null, false);
            var association = new NativeEvidenceAssociation(ReadNameClaims(db, transaction, owner, selected)).Resolve(null,
                names.FirstOrDefault(), names.Skip(1).FirstOrDefault(), historical: false);
            return (association.SeriesId, association.Kind is "ambiguous" or "contradictory");
        }

        private static bool SharesName(NativeReleaseFact fact, string? configured, string? canonical)
        {
            static string? Key(string? name) => name is null ? null : SeriesReader.NormalizeName(name);
            var mine = new[] { Key(fact.ConfiguredSeries), Key(fact.CanonicalSeries) }.Where(key => key is not null).ToArray();
            return mine.Contains(Key(configured)) && configured is not null || canonical is not null && mine.Contains(Key(canonical));
        }

        /// <summary>Two spellings of one quality.</summary>
        internal static bool SameQuality(string left, string right) => left == right ||
            Simulation.LegacyHistory.StoredQuality(left) is { } first && Simulation.LegacyHistory.StoredQuality(right) is { } second && first.Equals(second);
    }
}
