using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>The archived or to be archived rows of one table, as a count and a digest.</summary>
    internal sealed record ArchivedTable(string Name, int Rows, string Digest);

    /// <summary>What retiring the current generation of an owner would archive, as it is now.</summary>
    /// <param name="Digest">Of every table together: equal only for the same rows.</param>
    internal sealed record RetirementScope(int Series, int SeriesBecomingPending, IReadOnlyList<ArchivedTable> Tables,
        string Digest, IReadOnlyList<string> SourceFingerprints);

    /// <param name="Integrity">
    /// <c>verified</c> when the archived rows still have the counts and digests recorded at
    /// retirement, <c>mismatch</c> when they do not, <c>no-manifest</c> for a retirement that
    /// recorded none.
    /// </param>
    internal sealed record RetiredGeneration(string GenerationId, string DispositionId, string RetiredAt, string? Basis,
        string? Contradiction, IReadOnlyList<string> SourceFingerprints, int? Series, string Integrity,
        IReadOnlyList<ArchivedTable> Tables, string? Digest);

    public sealed partial class NativeStateStore
    {
        /// <summary>
        /// The tables whose rows are comparable only within one source generation: their rows
        /// move to the archive.
        /// </summary>
        private static readonly string[] GenerationTables = ["native_release_occurrence", "native_release_title",
            "native_history_ordering", "native_series_source", "native_episode_history", "native_season_history"];

        /// <summary>
        /// Tables that stay, but whose rows a retirement changes or removes: what they said is
        /// archived too. Release events, aliases, tasks, import runs and conflicts are left
        /// exactly as they are.
        /// </summary>
        private static readonly string[] PreservedTables = ["native_series", "native_series_authority"];

        private const string ManifestTable = "manifest";
        private const int MaximumArchivedRows = 2_000_000;

        private sealed record Manifest(string GenerationId, string Basis, string? Contradiction, string[] SourceFingerprints,
            int Series, ArchivedTable[] Tables, string Digest);

        private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// How many owners hold a series of each normalized name, as its name or as an alias.
        /// Only the count crosses owners; nothing of another owner is read.
        /// </summary>
        internal IReadOnlyDictionary<string, long> OwnersByName(IReadOnlyList<string> names, CancellationToken cancellation = default)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            using var db = Open();
            foreach (var batch in names.Distinct(StringComparer.Ordinal).Chunk(200))
            {
                cancellation.ThrowIfCancellationRequested();
                using var command = db.CreateCommand();
                var list = string.Join(',', batch.Select((_, i) => "@n" + i));
                command.CommandText = "SELECT name,COUNT(DISTINCT owner) FROM (" +
                    $"SELECT normalized_name AS name,owner FROM native_series WHERE normalized_name IN ({list}) UNION " +
                    $"SELECT normalized AS name,owner FROM native_series_alias WHERE normalized IN ({list})) GROUP BY name";
                for (var i = 0; i < batch.Length; i++) command.Parameters.AddWithValue("@n" + i, batch[i]);
                using var row = command.ExecuteReader();
                while (row.Read()) result[row.GetString(0)] = row.GetInt64(1);
            }
            return result;
        }

        internal bool GenerationRetired(string owner, string generationId)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1 FROM native_generation_retirement WHERE owner=@owner AND generation_id=@generation";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@generation", generationId);
            return command.ExecuteScalar() is not null;
        }

        /// <summary>The retirements of an owner, oldest first: generation and the decision behind it.</summary>
        internal IReadOnlyList<(string GenerationId, string DispositionId)> Retirements(string owner)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT generation_id,disposition_id FROM native_generation_retirement WHERE owner=@owner ORDER BY rowid";
            command.Parameters.AddWithValue("@owner", owner);
            using var row = command.ExecuteReader();
            var result = new List<(string, string)>();
            while (row.Read()) result.Add((row.GetString(0), row.GetString(1)));
            return result;
        }

        /// <summary>One row as the archive holds it: every column, by name.</summary>
        private static List<string> ReadRows(SqliteConnection db, SqliteTransaction transaction, string table, string owner,
            CancellationToken cancellation)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT * FROM {table} WHERE owner=@owner";
            command.Parameters.AddWithValue("@owner", owner);
            using var row = command.ExecuteReader();
            var rows = new List<string>();
            while (row.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (rows.Count >= MaximumArchivedRows) throw new NativeHistoryOverflowException("The generation is too large to archive.");
                rows.Add(JsonSerializer.Serialize(Enumerable.Range(0, row.FieldCount)
                    .ToDictionary(row.GetName, i => row.IsDBNull(i) ? null : row.GetValue(i))));
            }
            return rows;
        }

        /// <summary>Independent of the order the rows were read in.</summary>
        private static ArchivedTable Describe(string table, IEnumerable<string> rows)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var count = 0;
            foreach (var row in rows.Order(StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes(row.Length.ToString(CultureInfo.InvariantCulture) + ":" + row));
                count++;
            }
            return new(table, count, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }

        private static string Combine(IEnumerable<ArchivedTable> tables) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', tables.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => $"{t.Name}:{t.Rows}:{t.Digest}")))));

        private static (RetirementScope Scope, Dictionary<string, List<string>> Rows) ReadScope(SqliteConnection db,
            SqliteTransaction transaction, string owner, CancellationToken cancellation)
        {
            var rows = GenerationTables.Concat(PreservedTables)
                .ToDictionary(table => table, table => ReadRows(db, transaction, table, owner, cancellation));
            var tables = rows.Select(pair => Describe(pair.Key, pair.Value)).OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
            long Count(string sql)
            {
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            var fingerprints = new List<string>();
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT DISTINCT r.source_fingerprint FROM native_import_runs r WHERE r.owner=@owner AND r.source_fingerprint IS NOT NULL
                        AND r.id IN (SELECT import_run FROM native_series_source WHERE owner=@owner
                            UNION SELECT import_run FROM native_release_occurrence WHERE owner=@owner
                            UNION SELECT first_run FROM native_source_generation WHERE owner=@owner
                                AND id NOT IN (SELECT generation_id FROM native_generation_retirement WHERE owner=@owner))
                    ORDER BY 1
                    """;
                command.Parameters.AddWithValue("@owner", owner);
                using var row = command.ExecuteReader();
                while (row.Read()) fingerprints.Add(row.GetString(0));
            }
            return (new((int)Count("SELECT COUNT(*) FROM native_series WHERE owner=@owner"),
                (int)Count("SELECT COUNT(*) FROM native_series WHERE owner=@owner AND history_state NOT IN ('none','pending')"),
                tables, Combine(tables), fingerprints), rows);
        }

        /// <summary>Read only: what a retirement would archive and reset now.</summary>
        internal RetirementScope PreviewRetirement(string owner, CancellationToken cancellation = default)
        {
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            return ReadScope(db, transaction, owner, cancellation).Scope;
        }

        /// <summary>
        /// Moves the history of one source generation of an owner into the archive, whole, in
        /// one transaction, with a manifest. Every series keeps its identity and is left
        /// without history until an import. Repeating it changes nothing. Only an operator
        /// decision calls this.
        /// </summary>
        /// <param name="reviewed">
        /// The scope digest the operator reviewed. Anything else than what is there now is
        /// not retired.
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// The generation is not the current one, or its content is not what was reviewed.
        /// </exception>
        internal void RetireSourceGeneration(string owner, string generationId, string dispositionId, string reviewed,
            Action? beforeCommit = null, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            SqliteCommand Command(string sql)
            {
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@generation", generationId);
                return command;
            }
            using (var done = Command("SELECT 1 FROM native_generation_retirement WHERE owner=@owner AND generation_id=@generation"))
                if (done.ExecuteScalar() is not null) return;
            // Retirement archives the whole library of the owner, a frozen baseline included.
            using (var frozen = Command("SELECT 1 FROM native_series_freeze WHERE owner=@owner"))
                if (frozen.ExecuteScalar() is not null) throw new NativeSeriesFrozenException();
            if (ReadGeneration(db, transaction, owner) is not { } generation || generation.Id != generationId)
                throw new InvalidOperationException("source-generation-not-current");
            var (scope, rows) = ReadScope(db, transaction, owner, cancellation);
            if (scope.Digest != reviewed) throw new InvalidOperationException("source-generation-changed-since-review");

            void Keep(string table, string body)
            {
                using var keep = Command("INSERT INTO native_archived_row(owner,generation_id,source_table,body) VALUES(@owner,@generation,@table,@body)");
                keep.Parameters.AddWithValue("@table", table);
                keep.Parameters.AddWithValue("@body", body);
                keep.ExecuteNonQuery();
            }
            foreach (var (table, bodies) in rows)
                foreach (var body in bodies) Keep(table, body);
            Keep(ManifestTable, JsonSerializer.Serialize(new Manifest(generationId, generation.Basis, generation.Contradiction,
                [.. scope.SourceFingerprints], scope.Series, [.. scope.Tables], scope.Digest), ManifestJson));

            foreach (var table in GenerationTables)
            {
                using var remove = Command($"DELETE FROM {table} WHERE owner=@owner");
                remove.ExecuteNonQuery();
            }
            // No series is verified any more, whatever it was.
            using (var series = Command("UPDATE native_series SET history_state=CASE WHEN history_state='none' THEN 'none' ELSE 'pending' END, " +
                "lifecycle=CASE WHEN lifecycle IN ('tracked','active') THEN 'identified' ELSE lifecycle END WHERE owner=@owner"))
                series.ExecuteNonQuery();
            using (var authority = Command("DELETE FROM native_series_authority WHERE owner=@owner"))
                authority.ExecuteNonQuery();
            using (var retire = Command("INSERT INTO native_generation_retirement VALUES(@generation,@owner,@disposition,@recorded)"))
            {
                retire.Parameters.AddWithValue("@disposition", dispositionId);
                retire.Parameters.AddWithValue("@recorded", Stamp(timeProvider.GetUtcNow()));
                retire.ExecuteNonQuery();
            }
            AdvanceRevision(db, transaction, owner, timeProvider.GetUtcNow());
            beforeCommit?.Invoke();
            transaction.Commit();
        }

        /// <summary>
        /// The retired generations of an owner, newest first, each verified against its
        /// manifest. Counts and digests only; no row is returned. Read only.
        /// </summary>
        internal (IReadOnlyList<RetiredGeneration> Items, int Total) RetiredGenerations(string owner, int page, int perPage,
            CancellationToken cancellation = default)
        {
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            SqliteCommand Command(string sql, string? generation = null)
            {
                var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@owner", owner);
                if (generation is not null) command.Parameters.AddWithValue("@generation", generation);
                return command;
            }
            var found = new List<(string Id, string Disposition, string Recorded)>();
            using (var command = Command("SELECT generation_id,disposition_id,recorded FROM native_generation_retirement WHERE owner=@owner ORDER BY rowid DESC"))
            using (var row = command.ExecuteReader())
                while (row.Read()) found.Add((row.GetString(0), row.GetString(1), row.GetString(2)));

            var result = new List<RetiredGeneration>();
            foreach (var item in found.Skip((int)Math.Min((long)(page - 1) * perPage, found.Count)).Take(perPage))
            {
                cancellation.ThrowIfCancellationRequested();
                var rows = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                using (var command = Command("SELECT source_table,body FROM native_archived_row WHERE owner=@owner AND generation_id=@generation", item.Id))
                using (var row = command.ExecuteReader())
                {
                    var count = 0;
                    while (row.Read())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (++count > MaximumArchivedRows + 1) throw new NativeHistoryOverflowException("The archive is too large to verify.");
                        if (!rows.TryGetValue(row.GetString(0), out var list)) rows[row.GetString(0)] = list = [];
                        list.Add(row.GetString(1));
                    }
                }
                var manifest = rows.TryGetValue(ManifestTable, out var bodies) && bodies.Count == 1
                    ? JsonSerializer.Deserialize<Manifest>(bodies[0], ManifestJson) : null;
                rows.Remove(ManifestTable);
                // A table without rows has no archived row, and its manifest entry says none.
                var tables = rows.Keys.Union(manifest?.Tables.Select(t => t.Name) ?? [])
                    .Select(name => Describe(name, rows.GetValueOrDefault(name) ?? []))
                    .OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
                var integrity = manifest is null ? "no-manifest"
                    : tables.SequenceEqual(manifest.Tables.OrderBy(t => t.Name, StringComparer.Ordinal)) && Combine(tables) == manifest.Digest
                        ? "verified" : "mismatch";
                string? basis = manifest?.Basis, contradiction = manifest?.Contradiction;
                if (manifest is null)
                {
                    using var command = Command("SELECT basis,contradiction FROM native_source_generation WHERE owner=@owner AND id=@generation", item.Id);
                    using var row = command.ExecuteReader();
                    if (row.Read()) (basis, contradiction) = (row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1));
                }
                result.Add(new(item.Id, item.Disposition, item.Recorded, basis, contradiction, manifest?.SourceFingerprints ?? [],
                    manifest?.Series, integrity, tables, manifest?.Digest));
            }
            return (result, found.Count);
        }

        /// <summary>
        /// A digest of everything native an assessment reads: the decision revision does not
        /// cover import records, source generations, events or the names other owners hold.
        /// </summary>
        internal string AssessmentDigest(string owner, CancellationToken cancellation = default)
        {
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var query in GenerationTables.Concat(PreservedTables)
                         .Concat(["native_series_alias", "native_series_task", "native_import_runs", "native_import_conflicts",
                             "native_import_series", "native_source_generation", "native_event_checkpoint", "native_generation_retirement"])
                         .Select(table => $"SELECT * FROM {table} WHERE owner=@owner ORDER BY rowid")
                         .Concat([
                             "SELECT COUNT(*),MAX(sequence) FROM native_release_event WHERE owner=@owner",
                             "SELECT COUNT(*),MAX(sequence) FROM native_archived_row WHERE owner=@owner",
                             "SELECT series_id,epoch,reason FROM native_series_freeze WHERE owner=@owner ORDER BY series_id",
                             // The pairing identity, not the checkpoint, which every send moves.
                             "SELECT installation,state_id,ledger_id FROM native_store_identity WHERE @owner IS NOT NULL",
                             // How many owners hold each of this owner's names: a count, nothing else.
                             """
                             SELECT name,COUNT(DISTINCT owner) FROM (SELECT normalized_name AS name,owner FROM native_series
                                 UNION SELECT normalized,owner FROM native_series_alias)
                             WHERE name IN (SELECT normalized_name FROM native_series WHERE owner=@owner
                                 UNION SELECT normalized FROM native_series_alias WHERE owner=@owner)
                             GROUP BY name ORDER BY name
                             """
                         ]))
            {
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = query;
                command.Parameters.AddWithValue("@owner", owner);
                using var row = command.ExecuteReader();
                digest.AppendData("|"u8);
                while (row.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (var i = 0; i < row.FieldCount; i++)
                    {
                        var value = row.IsDBNull(i) ? "~" : Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture)!;
                        digest.AppendData(Encoding.UTF8.GetBytes(value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value));
                    }
                }
            }
            return Convert.ToHexStringLower(digest.GetHashAndReset());
        }
    }
}
