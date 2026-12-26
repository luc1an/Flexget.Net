using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Auth;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexGet.Api.Authority;

/// <summary>The identities an installation's stores were paired with, as kept outside their volume.</summary>
public sealed record InstallationIdentity(string InstallationId, string LedgerId, string StateId);

/// <summary>Storage that is not shown to be the installation's. Names the category, never a path or stored value.</summary>
public sealed class InstallationStorageException(string code, string explanation)
    : Exception($"installation-storage-refused: {code}. {explanation}")
{
    public string Code { get; } = code;
}

/// <summary>
/// Tells an established installation from an empty or foreign volume (S4B.2). The expected
/// identities live in a small file outside the database volume. Ordinary startup only compares
/// with it; only the two offline operations here write it, once, and nothing replaces it.
/// </summary>
internal static partial class InstallationStorage
{
    internal const string Setting = "FLEXGET_INSTALLATION_IDENTITY";
    internal const string ProvisionCommand = "--provision-installation", AdoptCommand = "--adopt-installation";
    private const int Version = 1, MaximumIdentityBytes = 4096;

    [GeneratedRegex(@"\AIN[0-9a-f]{24}\z")] private static partial Regex InstallationPattern();
    [GeneratedRegex(@"\AL[0-9a-f]{16}\z")] private static partial Regex LedgerPattern();
    [GeneratedRegex(@"\AST[0-9a-f]{24}\z")] private static partial Regex StatePattern();

    private sealed record Locations(string Identity, string Ledger, string State, string Authentication);
    private sealed record LedgerIdentity(string LedgerId, PairingRow Pairing);

    // ---------- ordinary startup ----------

    /// <summary>
    /// The identity of the installation, after both stores were read and found to carry it.
    /// Nothing is created or changed. The stores compare again on the connections they write with.
    /// </summary>
    internal static InstallationIdentity RequireEstablished(IConfiguration configuration, string contentRoot)
    {
        var at = Locate(configuration, contentRoot);
        var expected = ReadIdentity(at.Identity);
        var (ledger, state) = InspectStores(at);
        if (ledger.Pairing.Installation == state.Installation && state.Installation != expected.InstallationId)
            throw Mismatch("installation-identity-mismatch", "The databases belong to another installation.");
        Require(expected, ledger);
        Require(expected, state);
        ImportedSources.RequireEstablishedStorage(configuration, expected);
        return expected;
    }

    /// <summary>Compares the ledger behind an open connection, before anything is written through it.</summary>
    internal static void RequireLedger(InstallationIdentity expected, SqliteConnection db) =>
        Require(expected, ReadLedger(db) ?? throw Unidentified("execution-database"));

    /// <summary>Compares the state store behind an open connection, before anything is written through it.</summary>
    internal static void RequireState(InstallationIdentity expected, SqliteConnection db) =>
        Require(expected, ReadState(db) ?? throw Unidentified("native-state-database"));

    private static void Require(InstallationIdentity expected, LedgerIdentity ledger)
    {
        if (ledger.LedgerId != expected.LedgerId)
            throw Mismatch("execution-ledger-identity-mismatch", "The execution database is not this installation's.");
        if (ledger.Pairing.Installation != expected.InstallationId)
            throw Mismatch("installation-identity-mismatch", "The execution database names another installation.");
        if (ledger.Pairing.LedgerId != expected.LedgerId || ledger.Pairing.StateId != expected.StateId)
            throw Mismatch("pairing-identity-inconsistent", "The execution database is paired with other stores.");
    }

    private static void Require(InstallationIdentity expected, StoreIdentity state)
    {
        if (state.StateId != expected.StateId)
            throw Mismatch("native-state-identity-mismatch", "The native state database is not this installation's.");
        if (state.Installation != expected.InstallationId)
            throw Mismatch("installation-identity-mismatch", "The native state database names another installation.");
        if (state.LedgerId != expected.LedgerId)
            throw Mismatch("pairing-identity-inconsistent", "The native state database is paired with another ledger.");
    }

    // ---------- offline operations ----------

    /// <summary>Runs one offline operation and reports it. Nothing of the application is started.</summary>
    internal static int Run(string command, IConfiguration configuration, string contentRoot, TextWriter output, TextWriter error, string? sourceGeneration = null)
    {
        try
        {
            var identity = command == ProvisionCommand ? Provision(configuration, contentRoot) : Adopt(configuration, contentRoot, sourceGeneration);
            output.WriteLine($"{(command == ProvisionCommand ? "Provisioned" : "Adopted")} installation {identity.InstallationId}. " +
                "Installation storage verified. Keep its identity outside the database volume and back up the coordinated set.");
            return 0;
        }
        catch (Exception e) when (e is InstallationStorageException or SourceStorageException or ExecutionProblem)
        {
            error.WriteLine(e.Message);
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException or DbUpdateException)
        {
            error.WriteLine($"installation-storage-refused: operation-failed ({e.GetType().Name}). Nothing was removed or repaired.");
            return 1;
        }
    }

    /// <summary>Creates and pairs the stores of a new installation, then publishes its identity.</summary>
    /// <param name="observe">Lets a test stop between two steps. Unused by the application.</param>
    internal static InstallationIdentity Provision(IConfiguration configuration, string contentRoot, Action<string>? observe = null)
    {
        var at = Locate(configuration, contentRoot);
        RequirePublishable(at.Identity);
        RequireUnused(at, configuration);
        ImportedSources.RequireNewStorage(configuration);
        // Claiming the files is what excludes another attempt: only one can create them.
        Claim(at.Ledger);
        Claim(at.State);
        observe?.Invoke("claimed");
        using var ledger = new ExecutionHistoryStore(configuration);
        var state = new NativeStateStore(configuration, TimeProvider.System);
        // Before pairing, so a completed pair always has all it needs to be adopted.
        CreateAuthentication(at.Authentication);
        observe?.Invoke("stores-created");
        var pairing = new StorePairing(ledger, state, TimeProvider.System, NullLogger<StorePairing>.Instance) { Observe = observe }.Verify();
        if (!pairing.Paired || ((IPairingLedger)ledger).Pairing() is not { } row)
            throw new InstallationStorageException("provisioning-not-paired", "The new stores could not be paired. Nothing was removed.");
        observe?.Invoke("paired");
        var identity = new InstallationIdentity(row.Installation, row.LedgerId, row.StateId);
        ImportedSources.ProvisionStorage(configuration, identity);
        Publish(at.Identity, identity);
        return identity;
    }

    /// <summary>
    /// Publishes the identity of stores that are already paired. The databases are only read: stores
    /// that were never paired, or contradict each other, stay subject to the existing pairing rules.
    /// </summary>
    internal static InstallationIdentity Adopt(IConfiguration configuration, string contentRoot, string? sourceGeneration = null)
    {
        var at = Locate(configuration, contentRoot);
        var existing = File.Exists(at.Identity) ? ReadIdentity(at.Identity) : null;
        if (existing is null) RequirePublishable(at.Identity);
        else if (ImportedSources.StorageRoot(configuration) is null) throw Published();
        InspectStores(at);
        ExecutionLedgerOwnership owned;
        try { owned = ExecutionLedgerOwnership.Acquire(at.Ledger); }
        catch (ExecutionProblem) { throw new InstallationStorageException("storage-in-use", "Stop the application before adopting its storage."); }
        using (owned)
        {
            // Again, now that no other process can own the ledger.
            var (ledger, state) = InspectStores(at, integrity: true);
            if (ledger.Pairing.Phase != StorePairing.Paired)
                throw new InstallationStorageException("pairing-incomplete", "Pairing was begun and not completed.");
            var (verdict, detail) = StorePairing.Judge(ledger.Pairing, state, ledger.LedgerId);
            if (verdict != StorePairing.Paired) throw new InstallationStorageException("pairing-" + verdict, detail!);
            var identity = new InstallationIdentity(ledger.Pairing.Installation, ledger.LedgerId, state.StateId);
            if (existing is not null) { Require(existing, ledger); Require(existing, state); }
            ImportedSources.AdoptStorage(configuration, identity, sourceGeneration);
            if (existing is null) Publish(at.Identity, identity);
            return identity;
        }
    }

    private static void Claim(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try { using var created = new FileStream(path, options); }
        catch (IOException) when (File.Exists(path)) { throw Populated(); }
    }

    private static void CreateAuthentication(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var database = new AuthDbContext(new DbContextOptionsBuilder<AuthDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
        database.Database.EnsureCreated();
    }

    /// <summary>Refuses storage that holds, or has held, anything of an installation.</summary>
    private static void RequireUnused(Locations at, IConfiguration configuration)
    {
        var files = new[] { at.Ledger, at.State, at.Authentication, Path.Combine(Path.GetDirectoryName(at.Authentication)!, "private-trackers.sqlite") }
            .SelectMany(path => new[] { path, path + "-journal", path + "-wal", path + "-shm" }).Append(at.Ledger + ".owner.lock");
        if (files.Any(path => File.Exists(path) || Directory.Exists(path))) throw Populated();
        foreach (var name in new[] { "FLEXGET_DATA_PROTECTION_KEYS_DIR", "FLEXGET_LOG_DIR", "FLEXGET_SOURCE_UPLOAD_DIR" })
            if (configuration[name] is { Length: > 0 } folder && Directory.Exists(folder) &&
                Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any()) throw Populated();
    }

    // ---------- the identity file ----------

    private static Locations Locate(IConfiguration configuration, string contentRoot)
    {
        if (configuration[Setting] is not { } configured || string.IsNullOrWhiteSpace(configured))
            throw new InstallationStorageException("identity-not-configured", $"Set {Setting} to the installation identity file.");
        var at = new Locations(ExecutionLedgerOwnership.CanonicalPath(configured), ExecutionHistoryStore.LedgerPath(configuration),
            ExecutionLedgerOwnership.CanonicalPath(NativeStateStore.StatePath(configuration)),
            ExecutionLedgerOwnership.CanonicalPath(AuthenticationServices.DatabasePath(configuration, contentRoot)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // What is replaced together with the databases cannot tell that they were replaced.
        foreach (var store in new[] { at.Ledger, at.State, at.Authentication })
            if (at.Identity.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(store)!) + Path.DirectorySeparatorChar, comparison))
                throw new InstallationStorageException("identity-inside-storage", "The identity file must be kept outside the database directories.");
        return at;
    }

    private static InstallationIdentity ReadIdentity(string path)
    {
        if (Directory.Exists(path)) throw Malformed();
        if (!File.Exists(path))
            throw new InstallationStorageException("identity-missing", $"A new installation is created with {ProvisionCommand}; " +
                $"an existing one is adopted once with {AdoptCommand}. Ordinary startup does neither.");
        try
        {
            if (new FileInfo(path).Length > MaximumIdentityBytes) throw Malformed();
            using var json = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number)) throw Malformed();
            if (number != Version)
                throw new InstallationStorageException("identity-version-unsupported", "This build does not read that version of the identity file.");
            string Text(string name, Regex pattern) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() is { } text && pattern.IsMatch(text) ? text : throw Malformed();
            if (root.EnumerateObject().Count() != 4) throw Malformed();
            return new(Text("installationId", InstallationPattern()), Text("ledgerId", LedgerPattern()), Text("stateId", StatePattern()));
        }
        catch (JsonException) { throw Malformed(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new InstallationStorageException("identity-unreadable", "The identity file could not be read."); }
    }

    /// <summary>Refused before any database is touched, so a read-only mount never costs a half-made installation.</summary>
    private static void RequirePublishable(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) throw Published();
        var folder = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(folder))
            throw new InstallationStorageException("identity-directory-missing", "Create the directory of the identity file first.");
        var probe = Path.Combine(folder, ".probe-" + Guid.NewGuid().ToString("N"));
        try { using var written = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new InstallationStorageException("identity-directory-read-only", "The directory of the identity file must be writable for this operation."); }
    }

    private static void Publish(string path, InstallationIdentity identity)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = Version, installationId = identity.InstallationId, ledgerId = identity.LedgerId, stateId = identity.StateId
                }, new JsonSerializerOptions { WriteIndented = true }));
                file.Flush(flushToDisk: true);
            }
            // It holds no secret, and the host operator has to be able to back it up.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { throw Published(); }
        }
        finally { File.Delete(temporary); }
    }

    // ---------- reading the stores ----------

    private static (LedgerIdentity Ledger, StoreIdentity State) InspectStores(Locations at, bool integrity = false)
    {
        // Every file first: the diagnosis is of what is missing, not of what was reached.
        RequireDatabase(at.Ledger, "execution-database");
        RequireDatabase(at.State, "native-state-database");
        RequireDatabase(at.Authentication, "authentication-database");
        return (Inspect(at.Ledger, "execution-database", integrity, ReadLedger), Inspect(at.State, "native-state-database", integrity, ReadState));
    }

    /// <returns>The start of the SQLite header.</returns>
    private static byte[] RequireDatabase(string path, string store)
    {
        if (!File.Exists(path))
            throw new InstallationStorageException(store + "-missing", "Storage of the installation is missing. Check that its own volume is mounted.");
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length == 0) throw new InstallationStorageException(store + "-empty", "An empty file stands where the installation's database was.");
            var header = new byte[20];
            if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
                header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8)) return header;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        throw Unreadable(store);
    }

    /// <summary>
    /// Reads one store without the possibility of writing to it. What a stopped process left to be
    /// rolled back or checkpointed can only be applied by a writer, so it is applied to a private copy.
    /// </summary>
    private static T Inspect<T>(string path, string store, bool integrity, Func<SqliteConnection, T?> read) where T : class
    {
        DirectoryInfo? copy = null;
        try
        {
            var header = RequireDatabase(path, store);
            var journal = new FileInfo(path + "-journal");
            if (header[18] == 2 || header[19] == 2 || journal.Exists && journal.Length > 0)
            {
                copy = Directory.CreateTempSubdirectory("flexget-inspect-");
                var target = Path.Combine(copy.FullName, "store.sqlite");
                File.Copy(path, target);
                foreach (var suffix in new[] { "-journal", "-wal" })
                    if (File.Exists(path + suffix)) File.Copy(path + suffix, target + suffix);
                path = target;
            }
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = copy is null ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            Scalar(db, "PRAGMA trusted_schema=OFF");
            Scalar(db, "PRAGMA busy_timeout=5000");
            if (integrity && Scalar(db, "PRAGMA integrity_check") is not "ok") throw Unreadable(store);
            return read(db) ?? throw Unidentified(store);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException) { throw Unreadable(store); }
        finally { copy?.Delete(recursive: true); }
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static bool Table(SqliteConnection db, string name) =>
        Scalar(db, $"SELECT 1 FROM sqlite_master WHERE type='table' AND name='{name}'") is not null;

    private static LedgerIdentity? ReadLedger(SqliteConnection db)
    {
        if (!Table(db, "execution_meta") || !Table(db, "installation_pairing")) return null;
        if (Scalar(db, "SELECT key FROM execution_meta WHERE id=1") is not byte[] key) return null;
        using var command = db.CreateCommand();
        command.CommandText = "SELECT installation,ledger_id,state_id,phase,checkpoint,pending FROM installation_pairing WHERE id=1";
        using var row = command.ExecuteReader();
        return row.Read() ? new(ExecutionHistoryStore.LedgerIdOf(key),
            new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt64(4), row.GetInt64(5))) : null;
    }

    private static StoreIdentity? ReadState(SqliteConnection db) => Table(db, "native_store_identity") ? NativeStateStore.Identity(db) : null;

    // ---------- diagnoses ----------

    private static InstallationStorageException Mismatch(string code, string what) => new(code, what + " Mount or restore the right storage; nothing was changed.");
    private static InstallationStorageException Unreadable(string store) => new(store + "-unreadable", "It is not a readable, intact database.");
    private static InstallationStorageException Unidentified(string store) => new(store + "-unidentified",
        "It carries no established installation identity: it was never paired, or it is a replacement.");
    private static InstallationStorageException Malformed() => new("identity-malformed", "The identity file is not valid. Restore it from the deployment backup.");
    private static InstallationStorageException Published() => new("identity-already-exists", "An identity file is never replaced.");
    private static InstallationStorageException Populated() => new("storage-not-empty",
        "The storage already holds files of an installation. Nothing was removed; use new storage, or adopt a completed installation.");
}
