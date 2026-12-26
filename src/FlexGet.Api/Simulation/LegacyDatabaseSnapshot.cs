using System.Security.Cryptography;
using FlexGet.Api.Configuration;
using FlexGet.Persistence;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Simulation
{
    /// <summary>Private, bounded standalone bytes shared by the identity and history readers.</summary>
    internal sealed class LegacyDatabaseSnapshot : IDisposable
    {
        private readonly string folder;
        private readonly string source;
        private readonly byte[] hash;
        internal string Path { get; }

        /// <summary>The hash of the captured bytes, as a source fingerprint.</summary>
        internal string Fingerprint => "sha256:" + Convert.ToHexStringLower(hash);

        private LegacyDatabaseSnapshot(string folder, string source, byte[] hash)
        { this.folder = folder; this.source = source; this.hash = hash; Path = System.IO.Path.Combine(folder, "history.sqlite"); }

        internal static LegacyDatabaseSnapshot? Capture(string source, List<string> blockers, CancellationToken cancellation)
        {
            var folder = Directory.CreateTempSubdirectory("flexget-history-").FullName;
            try
            {
                RequireStandalone(source);
                using var input = File.OpenRead(source);
                if (input.Length is < 100 or > ImportedSources.MaxDatabaseBytes)
                    throw new SimulationProblem(422, "standalone-history-snapshot-required");
                var header = new byte[100]; input.ReadExactly(header);
                // WAL snapshots require their sidecars. Only standalone rollback-mode files are supported.
                if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1)
                    throw new SimulationProblem(422, "standalone-history-snapshot-required");
                // A rollback-mode SQLite read lock prevents page writes while the bytes are copied.
                using var db = ReadOnlyDatabase.Open(source);
                using var interrupt = cancellation.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
                using var transaction = db.BeginTransaction(deferred: true);
                using (var command = db.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandTimeout = 2;
                    command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; SELECT COUNT(*) FROM sqlite_master";
                    command.ExecuteScalar();
                }
                input.Position = 0;
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var output = File.Create(System.IO.Path.Combine(folder, "history.sqlite")))
                {
                    var buffer = new byte[81920]; long total = 0; int read;
                    while ((read = input.Read(buffer)) != 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if ((total += read) > ImportedSources.MaxDatabaseBytes)
                            throw new SimulationProblem(422, "standalone-history-snapshot-required");
                        output.Write(buffer, 0, read); digest.AppendData(buffer, 0, read);
                    }
                }
                var snapshot = new LegacyDatabaseSnapshot(folder, source, digest.GetHashAndReset());
                input.Position = 0;
                if (!snapshot.hash.SequenceEqual(SHA256.HashData(input))) blockers.Add("mounted-history-changed-during-simulation");
                RequireStandalone(source);
                return snapshot;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or SimulationProblem)
            {
                Directory.Delete(folder, recursive: true);
                cancellation.ThrowIfCancellationRequested();
                blockers.Add(e is SimulationProblem problem ? problem.Message : "legacy-history-unavailable");
                return null;
            }
            catch { Directory.Delete(folder, recursive: true); throw; }
        }

        internal void VerifyCurrent(List<string> blockers, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                RequireStandalone(source);
                using var current = File.OpenRead(source);
                if (current.Length > ImportedSources.MaxDatabaseBytes || !hash.SequenceEqual(SHA256.HashData(current)))
                    blockers.Add("mounted-history-changed-during-simulation");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SimulationProblem)
            { blockers.Add(e is SimulationProblem problem ? problem.Message : "legacy-history-unavailable"); }
        }

        private static void RequireStandalone(string source)
        {
            foreach (var suffix in new[] { "-journal", "-wal" })
                if (File.Exists(source + suffix) && new FileInfo(source + suffix).Length > 0)
                    throw new SimulationProblem(422, "standalone-history-snapshot-required");
        }

        public void Dispose() => Directory.Delete(folder, recursive: true);
    }
}
