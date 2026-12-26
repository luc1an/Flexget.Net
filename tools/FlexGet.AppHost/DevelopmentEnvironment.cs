using System.Collections;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using FlexGet.Development;

namespace FlexGet.AppHost;

internal sealed record DevelopmentEnvironment(string Instance, string Root, string PasswordFile,
    int ApiPort, int WebPort, IReadOnlyDictionary<string, string> ApiEnvironment, string[] ClearedEnvironment)
{
    /// <summary>
    /// A disposable instance nothing was created for yet. Data without an identity, or an identity
    /// without data, is never provisioned again: its API refuses to start and says why.
    /// </summary>
    internal bool IsNew => !File.Exists(ApiEnvironment["FLEXGET_INSTALLATION_IDENTITY"]) &&
        !Directory.EnumerateFileSystemEntries(Path.Combine(Root, "data")).Any();

    internal static DevelopmentEnvironment Create(string appHostDirectory, IReadOnlyDictionary<string, string?>? environment = null,
        Action<string>? initializationCheckpoint = null)
    {
        environment ??= Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => e.Value?.ToString(), StringComparer.OrdinalIgnoreCase);
        var repository = Path.GetFullPath(Path.Combine(appHostDirectory, "../.."));
        var instance = DevelopmentConfiguration.ValidateInstance(environment.GetValueOrDefault("FLEXGET_ASPIRE_INSTANCE") ?? "default");
        int Port(string key, int fallback)
        {
            var value = environment.GetValueOrDefault(key);
            if (value is null) return fallback;
            if (!int.TryParse(value, out var port) || port is < 1024 or > 65535)
                throw new InvalidOperationException($"{key} must be a port from 1024 through 65535.");
            return port;
        }
        var apiPort = Port("FLEXGET_ASPIRE_API_PORT", 5080);
        var webPort = Port("FLEXGET_ASPIRE_WEB_PORT", 5183);
        if (apiPort == webPort) throw new InvalidOperationException("API and Vite require distinct ports.");

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in environment)
        {
            DevelopmentConfiguration.RejectInherited(name, value);
            if (name.StartsWith("FLEXGET_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("SMTP", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("WEBHOOK", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("TRACKER", StringComparison.OrdinalIgnoreCase)) values[name] = "";
        }
        var clearedEnvironment = values.Keys.ToArray();
        // Vite loads dotenv files itself; do not silently load a user's existing local configuration.
        foreach (var name in new[] { ".env", ".env.local", ".env.development", ".env.development.local" })
            if (File.Exists(Path.Combine(repository, "web", name)))
                throw new InvalidOperationException($"Move web/{name} out of the development checkout before starting AppHost; it may contain live configuration.");

        var root = Path.Combine(repository, ".artifacts", "aspire-dev", instance);
        DevelopmentStorage.CheckPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        DevelopmentStorage.CreatePrivateDirectory(root);
        using var initialization = new InitializationLease(root);
        DevelopmentStorage.ValidateTree(root);
        var marker = Path.Combine(root, ".development-instance");
        var journal = Path.Combine(root, ".development-initializing-v1");
        DevelopmentStorage.CheckPath(marker);
        if (!File.Exists(marker))
        {
            if (!File.Exists(journal))
            {
                if (Directory.EnumerateFileSystemEntries(root).Any())
                    throw new InvalidOperationException("development-storage-unowned");
                initializationCheckpoint?.Invoke("before-claim");
                // The versioned, zero-length journal is the ownership claim.
                // CreateNew publishes it atomically: there is no partial payload
                // that a crash could leave ambiguous before any temporary file.
                var claimOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) claimOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var claim = new FileStream(journal, claimOptions);
                claim.Flush(flushToDisk: true);
            }
            ValidateJournal(journal);
            RecoverMarkerPublication(root, journal);
            PrivateWrite(marker, DevelopmentSettings.Marker, initializationCheckpoint);
        }
        if (File.ReadAllText(marker) != DevelopmentSettings.Marker)
            throw new InvalidOperationException("development-storage-marker-invalid");
        if (File.Exists(journal))
        {
            ValidateJournal(journal);
            File.Delete(journal);
        }
        foreach (var directory in new[] { "data", "keys", "sources", "installation" })
        {
            DevelopmentStorage.CreatePrivateDirectory(Path.Combine(root, directory));
        }
        // Reject links even when the store already exists; never redirect a native database or key directory.
        var yaml = Path.Combine(root, "sources", "config.yml");
        if (!File.Exists(yaml)) PrivateWrite(yaml, DevelopmentSettings.SyntheticYaml);
        if (File.ReadAllText(yaml) != DevelopmentSettings.SyntheticYaml)
            throw new InvalidOperationException("development-yaml-changed");
        var legacy = Path.Combine(root, "sources", "db-config.sqlite");
        if (!File.Exists(legacy)) PrivateWrite(legacy, "");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacy, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS series(id INTEGER PRIMARY KEY,name TEXT,name_lower TEXT,identified_by TEXT,begin_episode_id INTEGER);
                CREATE TABLE IF NOT EXISTS series_tasks(series_id INTEGER,name TEXT);
                CREATE TABLE IF NOT EXISTS series_alternate_names(series_id INTEGER,alt_name TEXT,alt_name_normalized TEXT);
                CREATE TABLE IF NOT EXISTS series_episodes(id INTEGER PRIMARY KEY,series_id INTEGER,identifier TEXT,season INTEGER,number INTEGER,identified_by TEXT);
                CREATE TABLE IF NOT EXISTS episode_releases(id INTEGER PRIMARY KEY,episode_id INTEGER,quality TEXT,proper_count INTEGER,downloaded INTEGER);
                CREATE TABLE IF NOT EXISTS series_seasons(id INTEGER PRIMARY KEY,series_id INTEGER);
                CREATE TABLE IF NOT EXISTS seen_entry(id INTEGER PRIMARY KEY,feed TEXT,added TEXT,local INTEGER);
                CREATE TABLE IF NOT EXISTS seen_field(id INTEGER PRIMARY KEY,seen_entry_id INTEGER,field TEXT,value TEXT);
                CREATE TABLE IF NOT EXISTS failed(id INTEGER PRIMARY KEY,title TEXT,url TEXT,count INTEGER,retry_time TEXT);
                """;
            command.ExecuteNonQuery();
        }
        var passwordFile = Path.Combine(root, "bootstrap-password.txt");
        if (!File.Exists(passwordFile)) PrivateWrite(passwordFile, "Aspire9!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        // The child repeats validation before loading state. Bootstrap secrets
        // never enter Aspire's resource model.
        foreach (var (key, value) in DevelopmentSettings.Build(root, instance, apiPort))
            if ((key.StartsWith("FLEXGET_", StringComparison.Ordinal) && key != "FLEXGET_BOOTSTRAP_ADMIN_PASSWORD") || key == "DOTNET_RUNNING_IN_CONTAINER")
                values[key] = value;
        return new(instance, root, passwordFile, apiPort, webPort, values, clearedEnvironment);
    }

    internal sealed class InitializationLease : IDisposable
    {
        private readonly Mutex mutex;
        internal InitializationLease(string root)
        {
            var identity = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
            mutex = new Mutex(false, "FlexGet.Aspire.Init." + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity))));
            try
            {
                if (!mutex.WaitOne(0)) throw new InvalidOperationException("development-initialization-in-progress");
            }
            catch (AbandonedMutexException) { /* Atomic fixture files allow safe recovery. */ }
            catch { mutex.Dispose(); throw; }
        }
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }

    private static void ValidateJournal(string journal)
    {
        if (new FileInfo(journal).Length != 0)
            throw new InvalidOperationException("development-initialization-journal-invalid");
    }

    private static void RecoverMarkerPublication(string root, string journal)
    {
        var pending = new List<string>();
        var markerBytes = System.Text.Encoding.UTF8.GetBytes(DevelopmentSettings.Marker);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            if (path == journal) continue;
            if (!File.Exists(path) || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),
                "\\A\\.development-instance\\.pending-[0-9a-f]{32}\\z"))
                throw new InvalidOperationException("development-initialization-artifacts-invalid");
            if (new FileInfo(path).Length > markerBytes.Length)
                throw new InvalidOperationException("development-initialization-artifacts-invalid");
            var bytes = File.ReadAllBytes(path);
            if (!markerBytes.AsSpan().StartsWith(bytes))
                throw new InvalidOperationException("development-initialization-artifacts-invalid");
            pending.Add(path);
        }
        // Validate the complete set before removing any positively identified
        // partial marker. Never adopt or clean arbitrary nonempty directories.
        foreach (var path in pending) File.Delete(path);
    }

    private static void PrivateWrite(string path, string value, Action<string>? initializationCheckpoint = null)
    {
        var temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            initializationCheckpoint?.Invoke("before-temporary-file");
            using (var file = new FileStream(temporary, options))
            {
                initializationCheckpoint?.Invoke("after-temporary-file");
                using var writer = new StreamWriter(file, leaveOpen: true);
                writer.Write(value);
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            initializationCheckpoint?.Invoke("before-marker-publication");
            File.Move(temporary, path, overwrite: false);
            initializationCheckpoint?.Invoke("after-marker-publication");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
