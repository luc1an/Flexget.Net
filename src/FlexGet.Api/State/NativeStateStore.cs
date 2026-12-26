using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Execution;
using FlexGet.Rss;
using FlexGet.StatefulCompatibility;
using FlexGet.Core.Execution;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>One remembered match. Only field names and non-secret values are stored.</summary>
    public sealed record NativeSeen(string Owner, string Field, string Value, string Task,
        DateTimeOffset Added, DateTimeOffset Updated, string ReceiptId, string EntryId, string? InfoHash);

    /// <summary>A remembered failure. The address is only kept as a hash, never as a usable URL.</summary>
    public sealed record NativeFailure(string Owner, string Id, string Title, string UrlHash,
        int Count, DateTimeOffset? RetryAt, DateTimeOffset FirstFailedAt, DateTimeOffset LastFailedAt,
        string ReceiptId, string EntryId);

    public sealed record NativeStateSnapshot(NativeSeen[] Seen, NativeFailure[] Failures);

    /// <summary>
    /// Durable native state. It never writes to the imported Python database and never stores
    /// credentials, authenticated URLs or acquisition material beyond the fields the decision
    /// engine has to match on.
    /// </summary>
    public sealed partial class NativeStateStore
    {
        private readonly TimeProvider timeProvider;
        public const int MaximumSeen = 4096;
        public const int MaximumFailures = 1024;
        internal const int MaximumValueLength = 1024;
        internal static readonly string[] MovieFields = ["imdb_id", "tmdb_id", "trakt_movie_id"];
        private readonly string connectionString;

        internal Configuration.ImportedSources? HistoricalSources { get; }
        internal IConfiguration HistoricalConfiguration { get; }

        internal static string StatePath(IConfiguration configuration) => Path.GetFullPath(configuration["FLEXGET_STATE_DB"] ??
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration["FLEXGET_AUTH_DB"] ?? "data/auth.sqlite"))!, "state.sqlite"));

        /// <param name="established">
        /// The installation the store must belong to (S4B.2). With it nothing is created, and the
        /// store is compared on the writing connection before any migration.
        /// </param>
        public NativeStateStore(IConfiguration configuration, TimeProvider timeProvider, Configuration.ImportedSources? historicalSources = null,
            Authority.InstallationIdentity? established = null)
        {
            this.timeProvider = timeProvider;
            HistoricalSources = historicalSources;
            HistoricalConfiguration = configuration;
            var path = StatePath(configuration);
            if (configuration["FLEXGET_LEGACY_DB"] is { } legacy && !string.IsNullOrWhiteSpace(legacy) && string.Equals(path, Path.GetFullPath(legacy),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Native state storage must be separate from imported history.");
            var folder = Path.GetDirectoryName(path)!;
            if (established is null && !Directory.Exists(folder))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
                else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (established is null && !File.Exists(path))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var created = new FileStream(path, options);
            }
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = established is null ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();
            using var db = Open();
            if (established is not null) Authority.InstallationStorage.RequireState(established, db);
            RequireApplicationStore(db);
            // The schema version is explicit and recorded in the database. The migration is
            // transactional and idempotent, so an interrupted upgrade leaves the previous
            // version completely intact.
            NativeStateMigrator.Apply(db, timeProvider.GetUtcNow());
            // The tables themselves are established by the migration, in one transaction. The
            // adoption below only moves already selected artwork and is safe to repeat.
            InitializeSubmissionSeriesArtwork(db);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        private SqliteConnection Open()
        {
            var db = new SqliteConnection(connectionString);
            try
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA busy_timeout=5000; PRAGMA trusted_schema=OFF";
                command.ExecuteNonQuery();
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        /// <summary>
        /// Refuses a database that is not an application state store. The check runs before any
        /// statement is executed, so a foreign database is never modified.
        /// </summary>
        private static void RequireApplicationStore(SqliteConnection db)
        {
            var owned = new HashSet<string>(NativeStateSchema.OwnedTables, StringComparer.Ordinal);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' LIMIT 4096";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (!owned.Contains(reader.GetString(0)))
                    throw new InvalidOperationException("Native state storage is not an application state store.");
        }

        /// <summary>Everything this owner has remembered. Never another owner's rows.</summary>
        public NativeStateSnapshot Read(string owner)
        {
            using var db = Open();
            return ReadCore(db, null, owner);
        }

        /// <summary>The remembered rows of one owner, optionally inside a caller's transaction.</summary>
        private static NativeStateSnapshot ReadCore(SqliteConnection db, SqliteTransaction? transaction, string owner)
        {
            var seen = new List<NativeSeen>();
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT field,value,task,added,updated,receipt_id,entry_id,info_hash FROM native_seen WHERE owner=@owner ORDER BY field, value LIMIT @limit";
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@limit", MaximumSeen);
                using var rows = command.ExecuteReader();
                while (rows.Read())
                    seen.Add(new(owner, rows.GetString(0), rows.GetString(1), rows.GetString(2),
                        Stamp(rows.GetString(3)), Stamp(rows.GetString(4)), rows.GetString(5), rows.GetString(6),
                        rows.IsDBNull(7) ? null : rows.GetString(7)));
            }
            var failures = new List<NativeFailure>();
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT id,title,url_hash,count,retry_at,first_failed_at,last_failed_at,receipt_id,entry_id FROM native_failures WHERE owner=@owner ORDER BY title, url_hash LIMIT @limit";
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@limit", MaximumFailures);
                using var rows = command.ExecuteReader();
                while (rows.Read())
                    failures.Add(new(owner, rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt32(3),
                        rows.IsDBNull(4) ? null : Stamp(rows.GetString(4)), Stamp(rows.GetString(5)), Stamp(rows.GetString(6)),
                        rows.GetString(7), rows.GetString(8)));
            }
            return new(seen.ToArray(), failures.ToArray());
        }

        /// <summary>
        /// Remembers a confirmed submission. Only "submitted" and "already-present" entries count;
        /// an uncertain outcome is never remembered until a reconciliation resolves it.
        /// </summary>
        public void Remember(string owner, string receiptId, string task, ExecutionEntry entry, string[]? matchKeys = null)
        {
            if (entry.Status is not ("submitted" or "already-present")) return;
            var keys = Keys(entry, matchKeys);
            if (keys.Count == 0) return;
            var now = Truncate(timeProvider.GetUtcNow());
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            foreach (var (field, value) in keys)
            {
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO native_seen(owner,field,value,task,added,updated,receipt_id,entry_id,info_hash)
                    VALUES(@owner,@field,@value,@task,@added,@updated,@receipt,@entry,@hash)
                    ON CONFLICT(owner,field,value) DO UPDATE SET
                        updated=excluded.updated, receipt_id=excluded.receipt_id,
                        entry_id=excluded.entry_id, info_hash=excluded.info_hash
                    """;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@field", field);
                command.Parameters.AddWithValue("@value", value);
                command.Parameters.AddWithValue("@task", task);
                command.Parameters.AddWithValue("@added", Stamp(now));
                command.Parameters.AddWithValue("@updated", Stamp(now));
                command.Parameters.AddWithValue("@receipt", receiptId);
                command.Parameters.AddWithValue("@entry", entry.Id);
                command.Parameters.AddWithValue("@hash", (object?)entry.InfoHash ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
            // The remembered rows are decision relevant, so the evidence revision advances in
            // the same transaction as the rows themselves.
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
        }

        /// <summary>
        /// Remembers a failed submission so the retry rule can act. The original URL is only stored
        /// when it cannot carry a credential.
        /// </summary>
        /// <param name="native">
        /// Whether the failure was of a native execution (S1D). Only then does the count continue from
        /// the imported history, and only when that history is usable; a legacy execution keeps
        /// counting native failures alone, as before, beside the library it reads.
        /// </param>
        public void RememberFailure(string owner, string receiptId, string entryId, string title, string originalUrl,
            int retrySeconds, bool exponential, bool native = false)
        {
            var imported = native && SharedHistory(owner) is { Usable: true };
            if (title is not { Length: > 0 } || title.Length > MaximumValueLength || originalUrl.Length is 0 or > 2048) return;
            var now = Truncate(timeProvider.GetUtcNow());
            // Only a hash of the address is stored: an authenticated URL must never reach the database.
            var hash = UrlHash(originalUrl);
            var id = "F" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "\0" + title + "\0" + hash))).Substring(0, 16);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            int count;
            using (var read = db.CreateCommand())
            {
                read.Transaction = transaction;
                // S1C.1: the count continues from the latest established failure, imported or native,
                // so a native failure after an imported one is the newer one in every merge.
                read.CommandText = "SELECT MAX(count) FROM (SELECT count FROM native_failures WHERE owner=@owner AND title=@title AND url_hash=@hash" +
                    (imported ? " UNION ALL SELECT count FROM native_shared_failure WHERE owner=@owner AND title=@title AND url_hash=@hash AND refusal IS NULL)" : ")");
                read.Parameters.AddWithValue("@owner", owner);
                read.Parameters.AddWithValue("@title", title);
                read.Parameters.AddWithValue("@hash", hash);
                count = (read.ExecuteScalar() is long known ? (int)known : 0) + 1;
            }
            long delay = retrySeconds * (exponential ? 1L << Math.Min(count - 1, 16) : 1L);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO native_failures(owner,id,title,url_hash,count,retry_at,first_failed_at,last_failed_at,receipt_id,entry_id)
                VALUES(@owner,@id,@title,@hash,@count,@retry,@now,@now,@receipt,@entry)
                ON CONFLICT(owner,title,url_hash) DO UPDATE SET
                    count=excluded.count, retry_at=excluded.retry_at, last_failed_at=excluded.last_failed_at,
                    receipt_id=excluded.receipt_id, entry_id=excluded.entry_id
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@title", title);
            command.Parameters.AddWithValue("@hash", hash);
            command.Parameters.AddWithValue("@count", count);
            command.Parameters.AddWithValue("@retry", Stamp(now.AddSeconds(delay)));
            command.Parameters.AddWithValue("@now", Stamp(now));
            command.Parameters.AddWithValue("@receipt", receiptId);
            command.Parameters.AddWithValue("@entry", entryId);
            command.ExecuteNonQuery();
            AdvanceRevision(db, transaction, owner, now);
            transaction.Commit();
        }

        /// <summary>Removes every remembered row of one owner. Only used to repair a lost update.</summary>
        public void Clear(string owner)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM native_seen WHERE owner=@owner; DELETE FROM native_failures WHERE owner=@owner";
                command.Parameters.AddWithValue("@owner", owner);
                command.ExecuteNonQuery();
            }
            AdvanceRevision(db, transaction, owner, timeProvider.GetUtcNow());
            transaction.Commit();
        }

        /// <summary>
        /// Replays receipts whose state update was lost between the receipt write and the state
        /// write. The primary key makes the replay idempotent.
        /// </summary>
        public int Replay(string owner, IReadOnlyList<ExecutionRecord> receipts, Func<string, string, string[]?> matchKeys)
        {
            int applied = 0;
            var existing = Read(owner);
            var known = new HashSet<string>(existing.Seen.Select(row => Key(row.Field, row.Value ?? "")), StringComparer.Ordinal);
            foreach (var receipt in receipts)
                foreach (var entry in receipt.Entries)
                {
                    if (entry.Status is not ("submitted" or "already-present")) continue;
                    var keys = Keys(entry, matchKeys(receipt.Id, entry.Id));
                    bool missing = keys.Any(key => !known.Contains(Key(key.Field, key.Value)));
                    if (!missing) continue;
                    Remember(owner, receipt.Id, receipt.Task, entry, matchKeys(receipt.Id, entry.Id));
                    foreach (var key in keys) known.Add(Key(key.Field, key.Value));
                    applied++;
                }
            return applied;
        }

        /// <summary>
        /// Combines the native rows with the legacy history. The imported history always wins: a
        /// native row is only added when the legacy history does not already match the same entry,
        /// and never when it would produce a second match for an entry. The decision engine rejects
        /// an ambiguous state, so a duplicate would break the whole evaluation.
        /// </summary>
        public static SyntheticState Merge(SyntheticState state, NativeStateSnapshot native, IReadOnlyList<RssEntry> entries,
            CompiledStateRules rules, string task)
        {
            if (native.Seen.Length == 0 && native.Failures.Length == 0) return state;
            var seen = new List<SeenRecord>(state.Seen);
            // The values the decision engine can match per entry: the seen fields and the movie fields.
            var lookups = entries.Select(entry => new[]
            {
                Values(entry, rules.SeenFields),
                Values(entry, MovieFields)
            }).ToArray();
            // A legacy row only matches when its scope fits the rule: a local rule only accepts a
            // record of its own task, a global rule only accepts a record that is not local.
            bool InScope(SeenRecord row, bool local) => local ? row.Task == rules.Task : row.Local is null or false;
            var legacyValues = new[]
            {
                state.Seen.Where(row => InScope(row, rules.LocalSeen)).Select(row => row.Value ?? "").Where(value => value.Length > 0).ToHashSet(StringComparer.Ordinal),
                state.Seen.Where(row => InScope(row, rules.LocalMovies)).Select(row => row.Value ?? "").Where(value => value.Length > 0).ToHashSet(StringComparer.Ordinal)
            };
            // A legacy row that already matches an entry keeps that entry to the imported history.
            var claimed = lookups.Select(pair => new[]
            {
                pair[0].Any(legacyValues[0].Contains),
                pair[1].Any(legacyValues[1].Contains)
            }).ToArray();
            // One opaque owner group per (owner, task) with a single evidence timestamp.
            // The group prefix keeps it apart from the imported history owner identifiers.
            var groups = native.Seen.GroupBy(row => OpaqueId("G", row.Owner + "\0" + row.Task), StringComparer.Ordinal);
            var taken = new bool[lookups.Length][];
            for (int i = 0; i < taken.Length; i++) taken[i] = [false, false];
            foreach (var group in groups)
            {
                var added = group.Min(row => row.Added);
                // A local seen rule only accepts a record of the task that produced it.
                var scope = group.First().Task == task ? rules.Task : "T998";
                foreach (var row in group.OrderBy(row => row.Field, StringComparer.Ordinal).ThenBy(row => row.Value, StringComparer.Ordinal))
                {
                    var value = row.Value ?? "";
                    if (value.Length == 0) continue;
                    var hits = new List<(int Entry, int Family)>();
                    bool skip = false;
                    for (int i = 0; i < lookups.Length && !skip; i++)
                        for (int family = 0; family < 2 && !skip; family++)
                            if (lookups[i][family].Contains(value))
                            {
                                // The imported history wins; one match is enough.
                                if (claimed[i][family] || taken[i][family]) skip = true;
                                else hits.Add((i, family));
                            }
                    if (skip) continue;
                    foreach (var hit in hits) taken[hit.Entry][hit.Family] = true;
                    // The state ids are opaque and the task name stays in the native store, not in the snapshot.
                    seen.Add(new(OpaqueId("N", group.Key + "\0" + row.Field + "\0" + value), group.Key, scope, null, row.Field, value, added));
                }
            }
            var failures = new List<FailureRecord>(state.Failures);
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            // S1C.1: each imported failure at its own position, so a native one of the same title and
            // address replaces exactly that one when it is the later (higher count) state.
            for (int i = 0; i < state.Failures.Count; i++) index[Key(state.Failures[i].Title, state.Failures[i].OriginalUrl)] = i;
            foreach (var failure in native.Failures)
            {
                // The stored failure only carries a hash of the address. The address itself comes
                // from the feed entry that is being evaluated, never from the state database.
                var entry = entries.FirstOrDefault(candidate =>
                    candidate.Title == failure.Title && UrlHash(OriginalUrl(candidate)) == failure.UrlHash);
                if (entry is null) continue;
                var url = OriginalUrl(entry);
                var key = Key(failure.Title, url);
                if (index.TryGetValue(key, out var at))
                {
                    if (failure.Count > failures[at].Count)
                        failures[at] = new(failure.Id, failure.Title, url, failure.Count, failure.RetryAt);
                }
                else
                {
                    index[key] = failures.Count;
                    failures.Add(new(failure.Id, failure.Title, url, failure.Count, failure.RetryAt));
                }
            }
            return new SyntheticState(state.Version, state.Complete, seen, failures, state.Existing,
                state.Releases, state.Episodes, state.EpisodeAcceptance, state.SeriesHistories);
        }

        /// <summary>Match keys of a receipt entry: the title and the explicit movie identity keys.</summary>
        internal static List<(string Field, string Value)> Keys(ExecutionEntry entry, string[]? matchKeys)
        {
            var keys = new List<(string Field, string Value)>();
            if (entry.Title is { Length: > 0 } title && title.Length <= MaximumValueLength) keys.Add(("title", title));
            foreach (var key in matchKeys ?? [])
            {
                int split = key.IndexOf('=');
                if (split <= 0) continue;
                string field = key[..split];
                string value = key[(split + 1)..];
                if (!MovieIdentifiers.IsValid(field, value)) continue;
                keys.Add((field, value));
            }
            return keys;
        }

        /// <summary>Builds the persisted match keys of a raw feed entry.</summary>
        internal static string[] MatchKeys(IReadOnlyDictionary<string, RssValue> fields)
        {
            var keys = new List<string>();
            foreach (var field in MovieFields)
                if (fields.TryGetValue(field, out var value) && value.Text is { } text && MovieIdentifiers.IsValid(field, text))
                    keys.Add(field + "=" + text);
            return keys.ToArray();
        }

        /// <summary>The address of one feed entry, as the decision engine sees it.</summary>
        internal static string OriginalUrl(RssEntry entry) =>
            entry.Fields.TryGetValue("original_url", out var value) ? value.Text ?? entry.Url : entry.Url;

        /// <summary>A bounded, non-reversible hash of an address. The address itself is never stored.</summary>
        internal static string UrlHash(string url) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url))).Substring(0, 32);

        private static string Key(string field, string value) => field + "\u0000" + value;

        /// <summary>The values of the named fields of one feed entry, as the decision engine sees them.</summary>
        private static string[] Values(RssEntry entry, IReadOnlyList<string> fields)
        {
            var values = new List<string>();
            foreach (string field in fields)
            {
                string? text = field switch
                {
                    "title" => entry.Title,
                    "url" => entry.Url,
                    // The engine falls back to the link when the feed carries no original address.
                    "original_url" => entry.Fields.TryGetValue("original_url", out var original) ? original.Text : entry.Url,
                    _ => entry.Fields.TryGetValue(field, out var value) ? value.Text : null
                };
                if (text is { Length: > 0 }) values.Add(text);
            }
            return values.ToArray();
        }

        /// <summary>An opaque, bounded identifier for one state row.</summary>
        private static string OpaqueId(string prefix, string value) =>
            prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value))).Substring(0, 16);

        private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        /// <summary>The evaluator requires evidence timestamps on a ten-tick boundary.</summary>
        private static DateTimeOffset Truncate(DateTimeOffset value)
        {
            var utc = value.ToUniversalTime();
            return utc.Ticks % 10 == 0 ? utc : utc.AddTicks(-(utc.Ticks % 10));
        }

        private static DateTimeOffset Stamp(string value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.UnixEpoch;
    }
}
