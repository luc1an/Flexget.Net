using System.Globalization;
using System.Security.Cryptography;
using FlexGet.Api.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Trackers
{
    public sealed record PrivateTrackerSetting(string Id, string Hostname, string ParameterName, bool Enabled, bool HasPasskey);
    public sealed record PrivateTrackerInput(string? Id, string Hostname, bool Enabled, string ParameterName = "passkey", string? Passkey = null, bool RemovePasskey = false)
    {
        public override string ToString() => "PrivateTrackerInput";
    }

    /// <summary>Private encrypted credentials; read APIs expose metadata only.</summary>
    public sealed class PrivateTrackerStore
    {
        private readonly string connectionString;
        private readonly IDataProtector protector;
        private readonly object gate = new();

        public PrivateTrackerStore(IConfiguration configuration, IDataProtectionProvider protection)
        {
            protector = protection.CreateProtector("FlexGet.NET.PrivateTrackers.v1");
            var folder = Path.GetDirectoryName(Path.GetFullPath(configuration["FLEXGET_AUTH_DB"] ?? "data/auth.sqlite"))!;
            // Keep credentials in the application's private data volume, separate from imported databases.
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "private-trackers.sqlite");
            if (configuration["FLEXGET_LEGACY_DB"] is { } legacy && !string.IsNullOrWhiteSpace(legacy) && string.Equals(path, Path.GetFullPath(legacy), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ExecutionProblem("tracker-storage-invalid", 503);
            if (!File.Exists(path))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var created = new FileStream(path, options);
            }
            connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name != 'private_trackers'";
            if ((long)command.ExecuteScalar()! > 0) throw new ExecutionProblem("tracker-storage-invalid", 503);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            command.CommandText = "CREATE TABLE IF NOT EXISTS private_trackers(id TEXT PRIMARY KEY,hostname TEXT NOT NULL UNIQUE,parameter TEXT NOT NULL,secret TEXT,enabled INTEGER NOT NULL)";
            command.ExecuteNonQuery();
        }

        private SqliteConnection Open()
        {
            var db = new SqliteConnection(connectionString);
            try
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA busy_timeout=5000";
                command.ExecuteNonQuery();
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        public PrivateTrackerSetting[] List()
        {
            lock (gate)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT id,hostname,parameter,enabled,secret IS NOT NULL FROM private_trackers ORDER BY hostname";
                using var rows = command.ExecuteReader();
                var result = new List<PrivateTrackerSetting>();
                while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3), rows.GetBoolean(4)));
                return result.ToArray();
            }
        }

        /// <summary>True when every stored passkey can still be decrypted with the current keys.</summary>
        internal bool SecretsReadable()
        {
            lock (gate)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT secret FROM private_trackers WHERE secret IS NOT NULL";
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    try { protector.Unprotect(rows.GetString(0)); }
                    catch (CryptographicException) { return false; }
                }
                return true;
            }
        }

        public PrivateTrackerSetting Save(PrivateTrackerInput input)
        {
            string hostname = NormalizeHostname(input.Hostname);
            if (input.ParameterName is not { Length: > 0 and <= 128 } || input.ParameterName.Any(char.IsControl) ||
                input.Passkey is { } key && (key.Length is 0 or > 2048 || key.Any(char.IsControl)) || input.RemovePasskey && input.Passkey is not null)
                throw new ExecutionProblem("tracker-input-invalid", 400);
            if (input.Id is not null && !ValidId(input.Id)) throw new ExecutionProblem("tracker-input-invalid", 400);
            lock (gate)
            {
                var existing = List();
                PrivateTrackerSetting? previous = null;
                if (input.Id is not null)
                    previous = existing.SingleOrDefault(t => t.Id == input.Id)
                        ?? throw new ExecutionProblem("tracker-not-found", 404);
                if (existing.Any(t => t.Hostname == hostname && t.Id != input.Id)) throw new ExecutionProblem("tracker-host-already-configured", 409);
                if (previous is null && existing.Length >= 32) throw new ExecutionProblem("tracker-capacity", 409);
                string id = previous?.Id ?? Guid.NewGuid().ToString("N");
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO private_trackers VALUES(@id,@host,@parameter,@secret,@enabled) ON CONFLICT(id) DO UPDATE SET hostname=@host,parameter=@parameter,enabled=@enabled,secret=CASE WHEN @replace THEN @secret ELSE private_trackers.secret END";
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@host", hostname);
                command.Parameters.AddWithValue("@parameter", input.ParameterName);
                command.Parameters.AddWithValue("@enabled", input.Enabled);
                command.Parameters.AddWithValue("@replace", input.Passkey is not null || input.RemovePasskey);
                command.Parameters.AddWithValue("@secret", input.Passkey is null ? DBNull.Value : protector.Protect(input.Passkey));
                command.ExecuteNonQuery();
                bool hasPasskey = input.Passkey is not null || !input.RemovePasskey && previous?.HasPasskey == true;
                return new(id, hostname, input.ParameterName, input.Enabled, hasPasskey);
            }
        }

        public void Delete(string id)
        {
            if (!ValidId(id)) throw new ExecutionProblem("tracker-input-invalid", 400);
            lock (gate)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "DELETE FROM private_trackers WHERE id=@id";
                command.Parameters.AddWithValue("@id", id);
                if (command.ExecuteNonQuery() == 0) throw new ExecutionProblem("tracker-not-found", 404);
            }
        }

        internal TrackerAuthorization? AuthorizationFor(Uri original)
        {
            lock (gate)
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT parameter,secret FROM private_trackers WHERE hostname=@host AND enabled=1 AND secret IS NOT NULL";
                command.Parameters.AddWithValue("@host", original.IdnHost.ToLowerInvariant());
                using var row = command.ExecuteReader();
                if (!row.Read()) return null;
                try { return new(original, row.GetString(0), protector.Unprotect(row.GetString(1))); }
                catch (CryptographicException) { throw new ExecutionProblem("tracker-secret-unavailable", 503); }
            }
        }

        private static bool ValidId(string id) => id.Length == 32 && id.All(Uri.IsHexDigit);
        private static string NormalizeHostname(string? hostname)
        {
            try
            {
                if (hostname is null || hostname.Length is 0 or > 253 || hostname != hostname.Trim() || hostname.EndsWith('.')) throw new ArgumentException();
                string ascii = new IdnMapping().GetAscii(hostname).ToLowerInvariant();
                if (ascii.Length > 253 || Uri.CheckHostName(ascii) != UriHostNameType.Dns || ascii.Contains('*')) throw new ArgumentException();
                return ascii;
            }
            catch (ArgumentException) { throw new ExecutionProblem("tracker-host-invalid", 400); }
        }
    }
}
