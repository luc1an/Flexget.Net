using System.Globalization;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.Persistence;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Import
{
    /// <summary>One imported seen field: the value as a hash, and why it cannot be used when it cannot.</summary>
    internal sealed record SharedSeenRow(long FieldId, long? Record, string? Feed, bool? Local, string? Added, string? Field,
        string ValueHash, string? Refusal);

    /// <summary>One imported failure: the address as a hash only, the retry time in UTC.</summary>
    internal sealed record SharedFailureRow(long FailureId, string Title, string UrlHash, int? Count, string? RetryAt, string? Refusal);

    /// <summary>
    /// The seen, movie and retry history of one captured Python library (S1C). A part is
    /// <c>imported</c>, <c>missing</c> (its tables are absent) or <c>unsupported</c> (another layout
    /// or over the bound).
    /// </summary>
    internal sealed record SharedHistoryExtract(string Fingerprint, string SeenState, string FailureState,
        IReadOnlyList<SharedSeenRow> Seen, IReadOnlyList<SharedFailureRow> Failures);

    /// <summary>
    /// Reads the shared history exactly as <see cref="LegacyHistory"/> reads it during an
    /// evaluation, for every row instead of the rows one feed matches. A row the evaluation would
    /// refuse is kept with that refusal, so it still withholds an entry it matches; none is dropped.
    /// </summary>
    internal static class LegacySharedHistory
    {
        internal const int MaximumSeen = 500_000;
        internal const int MaximumFailures = 100_000;
        internal const string Imported = "imported", Missing = "missing", Unsupported = "unsupported";

        /// <returns>Null when the library is no longer the one the run imported.</returns>
        internal static SharedHistoryExtract? Read(string databasePath, string fingerprint, string? timeZone, CancellationToken cancellation)
        {
            var blockers = new List<string>();
            using var snapshot = LegacyDatabaseSnapshot.Capture(databasePath, blockers, cancellation);
            if (snapshot is null || blockers.Count > 0 || snapshot.Fingerprint != fingerprint) return null;
            using var db = ReadOnlyDatabase.Open(snapshot.Path);
            using var interrupt = cancellation.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
            var (seenState, seen) = ReadSeen(db, cancellation);
            var (failureState, failures) = ReadFailures(db, timeZone, cancellation);
            return new(fingerprint, seenState, failureState, seen, failures);
        }

        private static SqliteCommand Command(SqliteConnection db, string sql)
        {
            var command = db.CreateCommand();
            command.CommandText = sql;
            return command;
        }

        /// <summary>Null when the table is absent, false when it lacks a column.</summary>
        private static bool? Schema(SqliteConnection db, string table, params string[] columns)
        {
            using var command = Command(db, $"SELECT name FROM pragma_table_info('{table}')");
            using var row = command.ExecuteReader();
            var found = new HashSet<string>(StringComparer.Ordinal);
            while (row.Read()) found.Add(row.GetString(0));
            return found.Count == 0 ? null : columns.All(found.Contains);
        }

        private static string? Text(SqliteDataReader row, int i, int max) =>
            !row.IsDBNull(i) && row.GetFieldType(i) == typeof(string) && row.GetString(i) is { } value && value.Length <= max ? value : null;

        private static (string, IReadOnlyList<SharedSeenRow>) ReadSeen(SqliteConnection db, CancellationToken cancellation)
        {
            var entry = Schema(db, "seen_entry", "id", "feed", "added", "local");
            var field = Schema(db, "seen_field", "id", "seen_entry_id", "field", "value");
            if (entry is null && field is null) return (Missing, []);
            if (entry != true || field != true) return (Unsupported, []);
            var rows = new List<SharedSeenRow>();
            using var command = Command(db, "SELECT f.id,e.id,e.feed,e.added,e.local,f.field,f.value FROM seen_field f " +
                "LEFT JOIN seen_entry e ON e.id=f.seen_entry_id ORDER BY f.id");
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (rows.Count == MaximumSeen) return (Unsupported, []);
                if (row.IsDBNull(0) || row.GetFieldType(0) != typeof(long)) return (Unsupported, []);
                // The legacy query compares the stored value with the feed's text values: a value
                // that is not text never equals one. It is kept, under a hash no text can have.
                bool text = !row.IsDBNull(6) && row.GetFieldType(6) == typeof(string);
                var hash = text ? NativeStateStore.UrlHash(row.GetString(6))
                    : NativeStateStore.UrlHash("\0non-text\0" + (row.IsDBNull(6) ? "" : Convert.ToString(row.GetValue(6), CultureInfo.InvariantCulture)));
                string? refusal = null;
                long? record = !row.IsDBNull(1) && row.GetFieldType(1) == typeof(long) ? row.GetInt64(1) : null;
                // The same reading as an evaluation: the parent, its added time, the scope and the field.
                var feed = row.IsDBNull(2) ? null : Text(row, 2, 256);
                var added = Text(row, 3, 64);
                bool? local = row.IsDBNull(4) ? null : row.GetFieldType(4) == typeof(long) && row.GetInt64(4) is 0 or 1 ? row.GetInt64(4) == 1 : null;
                var name = Text(row, 5, 64);
                string? stamp = null;
                if (record is null) refusal = "seen-entry-missing";
                else if (!row.IsDBNull(2) && feed is null || !row.IsDBNull(4) && local is null || name is null) refusal = "seen-row-invalid";
                else if (!text) refusal = "seen-value-not-text";
                else if (added is null || !DateTime.TryParse(added, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var time))
                    refusal = "seen-added-invalid";
                else stamp = new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToString("O", CultureInfo.InvariantCulture);
                rows.Add(new(row.GetInt64(0), record, refusal is null ? feed : null, refusal is null ? local : null, stamp,
                    refusal is null ? name : null, hash, refusal));
            }
            return (Imported, rows);
        }

        private static (string, IReadOnlyList<SharedFailureRow>) ReadFailures(SqliteConnection db, string? timeZone, CancellationToken cancellation)
        {
            var schema = Schema(db, "failed", "id", "title", "url", "count", "retry_time");
            if (schema is null) return (Missing, []);
            if (schema != true) return (Unsupported, []);
            // Only a row stored as local time needs the zone; one that names no known zone cannot place it.
            TimeZoneInfo? zone = null;
            string zoneRefusal = "retry-timezone-unverified";
            try { if (!string.IsNullOrWhiteSpace(timeZone)) zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { zoneRefusal = "retry-timezone-unknown"; }
            var rows = new List<SharedFailureRow>();
            using var command = Command(db, "SELECT id,title,url,count,retry_time FROM failed ORDER BY id");
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (rows.Count == MaximumFailures) return (Unsupported, []);
                if (row.IsDBNull(0) || row.GetFieldType(0) != typeof(long)) return (Unsupported, []);
                var title = Text(row, 1, 1024);
                var url = Text(row, 2, 1024);
                // Without its title and address the row matches nothing an evaluation could match.
                if (title is null || url is null)
                {
                    rows.Add(new(row.GetInt64(0), title ?? "", NativeStateStore.UrlHash(url ?? ""), null, null, "failure-row-invalid"));
                    continue;
                }
                var hash = NativeStateStore.UrlHash(url);
                int? count = !row.IsDBNull(3) && row.GetFieldType(3) == typeof(long) && row.GetInt64(3) is >= 0 and <= 101 ? (int)row.GetInt64(3) : null;
                string? retry = null, refusal = count is null ? "failure-row-invalid" : null;
                if (refusal is null && !row.IsDBNull(4))
                {
                    var value = Text(row, 4, 64);
                    try
                    {
                        if (value is null) refusal = "failure-row-invalid";
                        else if (value.EndsWith('Z') || System.Text.RegularExpressions.Regex.IsMatch(value, "[+-][0-9]{2}:[0-9]{2}$"))
                            retry = Stamp(DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).ToUniversalTime());
                        // Python stored local time: only the configured zone of that library says which instant.
                        else if (zone is null) refusal = zoneRefusal;
                        else
                        {
                            var date = DateTime.SpecifyKind(DateTime.Parse(value, CultureInfo.InvariantCulture), DateTimeKind.Unspecified);
                            if (zone.IsAmbiguousTime(date) || zone.IsInvalidTime(date)) refusal = "retry-time-ambiguous";
                            else retry = Stamp(new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date, zone)));
                        }
                    }
                    catch (FormatException) { refusal = "failure-row-invalid"; }
                }
                rows.Add(new(row.GetInt64(0), title, hash, refusal is null ? count : null, refusal is null ? retry : null, refusal));
            }
            return (Imported, rows);
        }

        private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}
