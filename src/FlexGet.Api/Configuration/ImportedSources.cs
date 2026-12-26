using System.Text;
using System.Text.RegularExpressions;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using FlexGet.Api.Series;
using FlexGet.Persistence;
using FlexGet.Api.Authority;

namespace FlexGet.Api.Configuration
{
    /// <summary>Private immutable uploaded copies. Never overwrites mounted legacy sources.</summary>
    public sealed partial class ImportedSources
    {
        public const long MaxDatabaseBytes = 128 * 1024 * 1024;
        /// <summary>
        /// Marks a pair saved deliberately without a library (S2A). A pair without its library and
        /// without this marker has lost it: its library is still configured, and missing.
        /// </summary>
        private const string ConfigurationOnly = "configuration-only";
        public const long MaxRequestBytes = 130 * 1024 * 1024;
        private readonly IConfiguration configuration;
        private readonly ReaderWriterLockSlim gate = new();
        private readonly SemaphoreSlim upload = new(1, 1);
        private readonly SemaphoreSlim receiving = new(1, 1);
        private readonly string? root;
        private string? active;
        private readonly InstallationIdentity? installation;
        internal Action? BeforeActivation { get; set; }
        internal Action<string>? Observe { get; set; }
        public bool Enabled => root is not null;
        public string ActiveSource => active is null ? "mounted" : "uploaded";
        public ImportedSources(IConfiguration configuration, InstallationIdentity? established = null)
        {
            this.configuration = configuration;
            installation = established;
            root = StorageRoot(configuration);
            if (root is null) return;
            try
            {
                var activated = RequireAssociation(root, established);
                if (OperatingSystem.IsWindows()) ValidateWindowsTree(root);
                active = ReadActive(root, activated);
                Cleanup();
            }
            catch (SourceStorageException) { throw; }
            catch { throw Refused("source-storage-invalid"); }
        }
        public Lease Acquire()
        {
            gate.EnterReadLock();
            try { if (root is not null) RequireCurrent(); }
            catch { gate.ExitReadLock(); throw; }
            var folder = active is null ? null : Folder(active);
            // S1D, S2A: an uploaded pair holds the configuration alone only when it was saved that way.
            return new(gate, folder is null ? configuration["FLEXGET_CONFIG_PATH"] : Path.Combine(folder, "config.yml"),
                folder is null ? configuration["FLEXGET_LEGACY_DB"]
                    : !File.Exists(Path.Combine(folder, "db-config.sqlite")) && File.Exists(Path.Combine(folder, ConfigurationOnly))
                        ? null : Path.Combine(folder, "db-config.sqlite"));
        }
        public IDisposable? TryReceive() => receiving.Wait(0) ? new ReceiveLease(receiving) : null;
        private sealed class ReceiveLease(SemaphoreSlim semaphore) : IDisposable { public void Dispose() => semaphore.Release(); }
        public sealed class Lease(ReaderWriterLockSlim gate, string? configPath, string? databasePath) : IDisposable
        {
            public string? ConfigurationPath { get; } = configPath;
            public string? DatabasePath { get; } = databasePath;
            public void Dispose() => gate.ExitReadLock();
        }
        internal static byte[] ReadConfigurationBytes(string path, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            using var file = File.OpenRead(path);
            if (file.Length > TaskYamlMetadata.MaximumBytes) throw new InvalidDataException();
            var bytes = new byte[TaskYamlMetadata.MaximumBytes + 1];
            int count = 0;
            while (count < bytes.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                int read = file.Read(bytes, count, Math.Min(65536, bytes.Length - count));
                if (read == 0) break;
                count += read;
            }
            cancellation.ThrowIfCancellationRequested();
            if (count > TaskYamlMetadata.MaximumBytes) throw new InvalidDataException();
            return bytes[..count];
        }

        public string ReadRawConfiguration(CancellationToken cancellation = default)
        {
            using var lease = Acquire();
            if (string.IsNullOrWhiteSpace(lease.ConfigurationPath)) throw new IOException();
            // Preserve BOM, newlines and all other text; no YAML round trip.
            return new UTF8Encoding(false, true).GetString(ReadConfigurationBytes(lease.ConfigurationPath, cancellation));
        }

        public int? SaveConfiguration(string yaml, CancellationToken cancellation, bool configurationOnly = false)
        {
            if (!Enabled) throw new InvalidOperationException();
            if (!upload.Wait(0, cancellation)) return null;
            string? folder = null;
            try
            {
                if (!ConfigurationEditor.Validate(yaml, cancellation).Valid) throw new InvalidDataException();
                CheckAncestors(root!);
                if (OperatingSystem.IsWindows()) ValidateWindowsTree(root!);
                RequireMutation(); Cleanup();
                if (Directory.EnumerateDirectories(root!).Count() > 1) throw new IOException();
                var id = Guid.NewGuid().ToString("N"); folder = Folder(id);
                if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException();
                CreatePrivateDirectory(folder);
                WritePrivate(Path.Combine(folder, "config.yml"), yaml);
                // Never hold the thread-affine read lease across an await. The
                // shared mutation lock keeps the active pair stable while staging.
                // S1D, S2A: with no library configured (native execution) the configuration is saved
                // alone, and marked so. A configured library that is missing refuses the save.
                using (var lease = Acquire())
                if (configurationOnly || string.IsNullOrWhiteSpace(lease.DatabasePath)) WritePrivate(Path.Combine(folder, ConfigurationOnly), "S2A");
                else
                {
                    CheckAncestors(lease.DatabasePath);
                    using var input = File.OpenRead(lease.DatabasePath);
                    if (input.Length is < 100 or > MaxDatabaseBytes) throw new InvalidDataException();
                    using var output = PrivateFile(Path.Combine(folder, "db-config.sqlite"));
                    var buffer = new byte[65536]; long total = 0; int read;
                    while ((read = input.Read(buffer)) != 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if ((total += read) > MaxDatabaseBytes) throw new InvalidDataException();
                        output.Write(buffer, 0, read);
                    }
                    output.Flush(true);
                }
                int count = ValidatePair(folder); Observe?.Invoke("staged"); cancellation.ThrowIfCancellationRequested();
                Activate(id, cancellation); folder = null;
                return count;
            }
            finally { if (folder is not null) DiscardStaging(folder); upload.Release(); }
        }
        public async Task<int?> Import(IFormFile config, IFormFile database, CancellationToken cancellation)
        {
            if (!Enabled) throw new InvalidOperationException();
            if (!await upload.WaitAsync(0, cancellation)) return null;
            string? folder = null;
            try
            {
                CheckAncestors(root!);
                if (OperatingSystem.IsWindows()) ValidateWindowsTree(root!);
                RequireMutation(); Cleanup();
                if (Directory.EnumerateDirectories(root!).Count() > 1) throw new IOException();
                if (config.Length is <= 0 or > TaskYamlMetadata.MaximumBytes || database.Length is < 100 or > MaxDatabaseBytes) throw new InvalidDataException();
                var id = Guid.NewGuid().ToString("N"); folder = Folder(id);
                if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException();
                CreatePrivateDirectory(folder);
                await Copy(config, Path.Combine(folder, "config.yml"), TaskYamlMetadata.MaximumBytes, cancellation);
                await Copy(database, Path.Combine(folder, "db-config.sqlite"), MaxDatabaseBytes, cancellation);
                int count = ValidatePair(folder); Observe?.Invoke("staged"); cancellation.ThrowIfCancellationRequested();
                // Existing synchronous readers hold leases, so neither member can disappear mid-read.
                Activate(id, cancellation); folder = null;
                return count;
            }
            finally { if (folder is not null) DiscardStaging(folder); upload.Release(); }
        }
        private void Activate(string id, CancellationToken cancellation)
        {
            // Leases are thread-affine; poll synchronously without making an
            // abandoned request wait for an execution to release its source lease.
            cancellation.ThrowIfCancellationRequested();
            while (!gate.TryEnterWriteLock(50)) cancellation.ThrowIfCancellationRequested();
            try { Activating(id, cancellation); }
            finally
            {
                gate.ExitWriteLock();
            }
        }
        private void Activating(string id, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireCurrent();
            if (active is not null) RequireGeneration(root!, active);
            BeforeActivation?.Invoke();
            Observe?.Invoke("fenced");
            RequireCurrent();
            var pointer = Path.Combine(root!, "next");
            if (File.Exists(pointer)) File.Delete(pointer);
            WritePrivate(pointer, id);
            Observe?.Invoke("pointer-staged");
            if (cancellation.IsCancellationRequested)
            {
                File.Delete(pointer);
                cancellation.ThrowIfCancellationRequested();
            }
            RequireCurrent();
            // Monotonic evidence: after first activation begins, an empty root can never look unused.
            // Publish before the pointer; interruption here preserves staging for explicit recovery.
            if (active is null)
            {
                ReplaceMetadata(root!, Marker, Association(installation!, activated: true));
                Observe?.Invoke("activation-marked");
            }
            File.Move(pointer, Path.Combine(root!, "active"), true);
            active = id; Cleanup();
        }
        private static async Task Copy(IFormFile source, string path, long limit, CancellationToken cancellation)
        {
            await using var input = source.OpenReadStream(); await using var output = PrivateFile(path);
            var buffer = new byte[65536]; long total = 0; int read;
            while ((read = await input.ReadAsync(buffer, cancellation)) != 0)
            { total += read; if (total > limit) throw new InvalidDataException(); await output.WriteAsync(buffer.AsMemory(0, read), cancellation); }
            if (total != source.Length) throw new InvalidDataException();
        }
        private static int ValidatePair(string folder)
        {
            var yaml = Path.Combine(folder, "config.yml"); var sqlite = Path.Combine(folder, "db-config.sqlite");
            CheckAncestors(yaml); CheckAncestors(sqlite); CheckAncestors(Path.Combine(folder, ConfigurationOnly));
            // S1D: a configuration saved without a library is validated as configuration alone.
            if (!File.Exists(sqlite))
            {
                if (!File.Exists(Path.Combine(folder, ConfigurationOnly))) throw new InvalidDataException();
                if (new FileInfo(Path.Combine(folder, ConfigurationOnly)).Length != 3 || File.ReadAllText(Path.Combine(folder, ConfigurationOnly)) != "S2A") throw new InvalidDataException();
                if (new FileInfo(yaml).Length is <= 0 or > TaskYamlMetadata.MaximumBytes) throw new InvalidDataException();
                return new ConfiguredTaskReader(new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["FLEXGET_CONFIG_PATH"] = yaml }).Build()).Read().Count;
            }
            if (new FileInfo(yaml).Length is <= 0 or > TaskYamlMetadata.MaximumBytes || new FileInfo(sqlite).Length is < 100 or > MaxDatabaseBytes) throw new InvalidDataException();
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_CONFIG_PATH"] = yaml, ["FLEXGET_LEGACY_DB"] = sqlite }).Build();
            int count = new ConfiguredTaskReader(settings).Read().Count;
            using (var input = File.OpenRead(sqlite))
            {
                var header = new byte[100]; input.ReadExactly(header);
                if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1) throw new InvalidDataException();
            }
            using (var db = ReadOnlyDatabase.Open(sqlite))
            {
                using var command = db.CreateCommand(); command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA quick_check";
                if (command.ExecuteScalar() as string != "ok") throw new InvalidDataException();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('series','series_tasks','series_alternate_names')";
                if (Convert.ToInt32(command.ExecuteScalar()) != 3) throw new InvalidDataException();
            }
            _ = new SeriesReader(settings).List("all", perPage: 1);
            return count;
        }
        private string Folder(string id) { ValidateId(id); return Path.Combine(root!, id); }
        private static void ValidateId(string id) { if (!Regex.IsMatch(id, "\\A[0-9a-f]{32}\\z")) throw new IOException(); }
        private void Cleanup()
        {
            try
            {
                // Never infer a committed generation from memory, nor clean an unused root.
                if (active is null) return;
                var activated = RequireAssociation(root!, installation);
                if (ReadActive(root!, activated) != active) return;
                foreach (var folder in Directory.EnumerateDirectories(root!))
                    if (Path.GetFileName(folder) != active && Regex.IsMatch(Path.GetFileName(folder), "\\A[0-9a-f]{32}\\z"))
                    {
                        RequireAssociation(root!, installation);
                        if (ReadPointer(root!) != active) return;
                        Remove(folder);
                    }
            }
            catch (SourceStorageException) { /* Ambiguity preserves every remaining generation. */ }
            catch (IOException) { /* Post-commit cleanup failure must not report activation as rejected. */ }
            catch (UnauthorizedAccessException) { }
        }
        private void DiscardStaging(string folder)
        {
            // Only our uncommitted attempt, never a generation named by a changed durable pointer.
            try { RequireCurrent(); if (Path.GetFileName(folder) != active) Remove(folder); }
            catch (SourceStorageException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        private void Remove(string folder)
        {
            try
            {
                var absolute = Path.GetFullPath(folder);
                if (!absolute.StartsWith(root! + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new IOException();
                CheckAncestors(absolute);
                // Fixed names only; never recursively traverse arbitrary user-owned directories.
                File.Delete(Path.Combine(absolute, "config.yml")); File.Delete(Path.Combine(absolute, "db-config.sqlite"));
                File.Delete(Path.Combine(absolute, ConfigurationOnly));
                Directory.Delete(absolute, false);
            }
            catch (IOException) { /* Retry cleanup on the next upload; never disturb the active pair. */ }
            catch (UnauthorizedAccessException) { }
        }
        private static void CheckAncestors(string path)
        {
            for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            {
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException(); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        private static FileStream PrivateFile(string path)
        {
            CheckAncestors(path);
            if (OperatingSystem.IsWindows()) ValidateWindowsPermissions(Path.GetDirectoryName(path)!, directory: true);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return new(path, options);
        }
        private static void WritePrivate(string path, string text)
        { using var file = PrivateFile(path); file.Write(Encoding.UTF8.GetBytes(text)); file.Flush(true); }

        private static void CreatePrivateDirectory(string path)
        {
            CheckAncestors(path);
            if (OperatingSystem.IsWindows())
            {
                if (!Directory.Exists(path))
                {
                    var owner = WindowsIdentity.GetCurrent().User!;
                    var security = new DirectorySecurity();
                    security.SetOwner(owner);
                    security.SetAccessRuleProtection(true, false);
                    security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    new DirectoryInfo(path).Create(security);
                }
                ValidateWindowsPermissions(path, directory: true);
            }
            else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        [SupportedOSPlatform("windows")]
        private static void ValidateWindowsTree(string path)
        {
            CheckAncestors(path);
            var directory = Directory.Exists(path);
            ValidateWindowsPermissions(path, directory);
            if (directory)
                foreach (var child in Directory.EnumerateFileSystemEntries(path)) ValidateWindowsTree(child);
        }

        [SupportedOSPlatform("windows")]
        private static void ValidateWindowsPermissions(string path, bool directory)
        {
            var owner = WindowsIdentity.GetCurrent().User!;
            FileSystemSecurity security = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            if (!owner.Equals(security.GetOwner(typeof(SecurityIdentifier))) ||
                new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null ||
                directory && !security.AreAccessRulesProtected)
                throw new IOException("Private source storage permissions are unsafe.");
            bool privateInheritance = false;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (!owner.Equals(rule.IdentityReference)) throw new IOException("Private source storage permissions are unsafe.");
                if (rule.FileSystemRights == FileSystemRights.FullControl &&
                    rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) &&
                    rule.PropagationFlags == PropagationFlags.None) privateInheritance = true;
            }
            if (directory && !privateInheritance) throw new IOException("Private source storage permissions are unsafe.");
        }
    }
}
