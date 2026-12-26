using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution
{
    /// <summary>One release seen at the series stage by one execution. No title is kept.</summary>
    /// <param name="Unverified">Why the discovery cannot be claimed, or null when it can.</param>
    /// <param name="BaselineRun">The latest completed import run of the owner at the time, if it was known.</param>
    internal sealed record ReleaseObservation(string EntryId, ReleaseIdentity Release, string? Unverified, string? BaselineRun)
    {
        /// <summary>Assigned by the ledger: the order of observation.</summary>
        internal long Sequence { get; init; }
        internal string ExecutionId { get; init; } = "";
    }

    /// <summary>
    /// What the ledger knows that the native projection may not.
    /// </summary>
    /// <param name="ReceiptConflicts">Intents whose state contradicts the status of their receipt entry.</param>
    /// <param name="SubmissionsWithoutIntent">Reserved submissions of the owner that have no intent.</param>
    /// <param name="ExecutionsWithoutDiscovery">Task executions with entries that recorded no discovery batch.</param>
    internal sealed record LedgerReleaseEvidence(IReadOnlyList<StoredSubmissionIntent> Intents,
        IReadOnlyList<StoredSubmissionIntent> ReceiptConflicts, int SubmissionsWithoutIntent, int ExecutionsWithoutDiscovery);

    /// <summary>The ledger as the outbox of native release events.</summary>
    internal interface IReleaseLedger
    {
        /// <summary>Names this ledger, so events of another one are never taken for its own.</summary>
        string ReleaseLedgerId { get; }
        /// <summary>
        /// Records the discoveries of one execution, all of them or none, once. An execution
        /// with nothing to record is recorded too. Of one release only the first two sightings
        /// are kept, its discovery and a rediscovery: a later one says nothing new, and a
        /// schedule would otherwise add the same rows for ever.
        /// </summary>
        void RecordDiscoveries(string owner, string executionId, IReadOnlyList<ReleaseObservation> releases);
        /// <summary>Observations of an owner after a sequence, in ledger order.</summary>
        IReadOnlyList<ReleaseObservation> Observations(string owner, long after, int limit);
        IReadOnlyList<StoredSubmissionIntent> SubmissionIntents(string owner);
        LedgerReleaseEvidence ReleaseEvidence(string owner);
    }

    public sealed partial class ExecutionHistoryStore : IReleaseLedger
    {
        private const int ReleaseObservationSchemaVersion = 1;

        /// <summary>
        /// Adds the observation tables in one transaction. The executions that exist at that
        /// moment are listed as predating observation; nothing is derived for them.
        /// </summary>
        private static void InitializeReleaseObservationSchema(SqliteConnection db)
        {
            using var tx = db.BeginTransaction(deferred: false);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "CREATE TABLE IF NOT EXISTS release_observation_schema(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT version FROM release_observation_schema WHERE id=1";
            var version = command.ExecuteScalar();
            if (version is not null && Convert.ToInt64(version, CultureInfo.InvariantCulture) != ReleaseObservationSchemaVersion)
                throw new InvalidDataException("Unsupported release observation schema version.");
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS release_observation_batches(
                    execution_id TEXT PRIMARY KEY, owner TEXT NOT NULL, recorded TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS release_observations(
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                    execution_id TEXT NOT NULL, entry_id TEXT NOT NULL, owner TEXT NOT NULL,
                    configured_series TEXT, canonical_series TEXT, episode TEXT, quality TEXT, proper_count INTEGER,
                    title_digest TEXT, unverified TEXT, baseline_run TEXT,
                    UNIQUE(execution_id, entry_id));
                CREATE INDEX IF NOT EXISTS release_observations_owner ON release_observations(owner, sequence);
                CREATE INDEX IF NOT EXISTS release_observations_release ON release_observations(owner, title_digest);
                CREATE TABLE IF NOT EXISTS release_observation_predating(execution_id TEXT PRIMARY KEY);
                """;
            command.ExecuteNonQuery();
            if (version is null)
            {
                command.CommandText = """
                    INSERT OR IGNORE INTO release_observation_predating
                        SELECT id FROM executions UNION SELECT id FROM execution_safety_receipts;
                    INSERT INTO release_observation_schema VALUES(1,1);
                    """;
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }

        string IReleaseLedger.ReleaseLedgerId => LedgerIdOf(key);

        void IReleaseLedger.RecordDiscoveries(string owner, string executionId, IReadOnlyList<ReleaseObservation> releases)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using (var batch = db.CreateCommand())
            {
                batch.Transaction = tx;
                batch.CommandText = "INSERT OR IGNORE INTO release_observation_batches VALUES(@execution,@owner,@recorded)";
                batch.Parameters.AddWithValue("@execution", executionId);
                batch.Parameters.AddWithValue("@owner", owner);
                batch.Parameters.AddWithValue("@recorded", scheduleClock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
                // Recorded before: the first record stands.
                if (batch.ExecuteNonQuery() == 0) return;
            }
            foreach (var item in releases)
            {
                using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = """
                    INSERT INTO release_observations(execution_id,entry_id,owner,configured_series,canonical_series,episode,
                        quality,proper_count,title_digest,unverified,baseline_run)
                    SELECT @execution,@entry,@owner,@configured,@canonical,@episode,@quality,@proper,@digest,@unverified,@baseline
                    WHERE (SELECT COUNT(*) FROM release_observations WHERE owner=@owner AND title_digest IS @digest
                        AND configured_series IS @configured AND canonical_series IS @canonical AND episode IS @episode
                        AND quality IS @quality AND proper_count IS @proper AND unverified IS @unverified) < 2
                    """;
                foreach (var (name, value) in new (string, object?)[]
                {
                    ("@execution", executionId), ("@entry", item.EntryId), ("@owner", owner),
                    ("@configured", item.Release.ConfiguredSeries), ("@canonical", item.Release.CanonicalSeries),
                    ("@episode", item.Release.Episode), ("@quality", item.Release.Quality), ("@proper", item.Release.ProperCount),
                    ("@digest", item.Release.TitleDigest), ("@unverified", item.Unverified), ("@baseline", item.BaselineRun)
                })
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }

        IReadOnlyList<ReleaseObservation> IReleaseLedger.Observations(string owner, long after, int limit)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT sequence,execution_id,entry_id,configured_series,canonical_series,episode,quality,proper_count,title_digest,
                    unverified,baseline_run
                FROM release_observations WHERE owner=@owner AND sequence>@after ORDER BY sequence LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@after", after);
            command.Parameters.AddWithValue("@limit", limit);
            using var row = command.ExecuteReader();
            string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
            var result = new List<ReleaseObservation>();
            while (row.Read())
                result.Add(new(row.GetString(2),
                    new(Text(3), Text(4), Text(5), Text(6), row.IsDBNull(7) ? null : row.GetInt32(7), Text(8)),
                    Text(9), Text(10))
                { Sequence = row.GetInt64(0), ExecutionId = row.GetString(1) });
            return result;
        }

        IReadOnlyList<StoredSubmissionIntent> IReleaseLedger.SubmissionIntents(string owner) => SubmissionIntents(owner);

        LedgerReleaseEvidence IReleaseLedger.ReleaseEvidence(string owner)
        {
            var intents = SubmissionIntents(owner);
            var receipts = ReplayReceipts(owner);
            var statuses = receipts.SelectMany(receipt => receipt.Entries.Select(entry => (receipt.Id, Entry: entry.Id, entry.Status)))
                .GroupBy(item => (item.Id, item.Entry)).ToDictionary(group => group.Key, group => group.First().Status);
            bool Sent(string status) => status is "submitted" or "already-present";
            var conflicts = intents.Where(intent => statuses.TryGetValue((intent.ExecutionId, intent.EntryId), out var status) &&
                (intent.State == IntentOutcome.HandedOffState && status is "failed" or "blocked" or "filtered-out"
                    || intent.State is IntentOutcome.NotSubmittedState or IntentOutcome.UncertainState && Sent(status))).ToArray();

            using var db = Open();
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("@owner", owner);
            command.CommandText = """
                SELECT COUNT(*) FROM (
                    SELECT DISTINCT r.execution_id,r.entry_id FROM submission_reservations r
                    JOIN (SELECT id,owner FROM executions UNION SELECT id,owner FROM execution_safety_receipts) e ON e.id=r.execution_id
                    LEFT JOIN submission_intents i ON i.execution_id=r.execution_id AND i.entry_id=r.entry_id
                    WHERE e.owner=@owner AND i.execution_id IS NULL)
                """;
            var unintended = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            command.CommandText = "SELECT execution_id FROM release_observation_batches WHERE owner=@owner " +
                "UNION SELECT execution_id FROM release_observation_predating";
            var accounted = new HashSet<string>(StringComparer.Ordinal);
            using (var row = command.ExecuteReader())
                while (row.Read()) accounted.Add(row.GetString(0));
            var unaccounted = receipts.Count(receipt => receipt.Mode == "execute" && receipt.Origin != "manual" &&
                receipt.Entries.Length > 0 && !accounted.Contains(receipt.Id));
            return new(intents, conflicts, unintended, unaccounted);
        }
    }
}
