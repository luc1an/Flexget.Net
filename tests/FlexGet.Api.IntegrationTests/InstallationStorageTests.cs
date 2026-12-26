using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4B.2: an established installation never starts on storage that is missing, empty or another's,
/// and never creates a replacement for it. Every start here is the application's own Main, in this
/// process or in a child, over disposable directories. What a restart, a refusal and an adoption do
/// to acquisitions already made is in NativeReleaseEventTests.Storage.cs.
/// </summary>
[Collection(ChildApiProcessCollection.Name)]
public sealed class InstallationStorageTests
{
    private const string ExecutionDb = "executions.sqlite", StateDb = "state.sqlite", AuthDb = "auth.sqlite";

    /// <summary>One disposable deployment: a storage directory, and its identity beside it.</summary>
    private sealed class Install : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "flexget-storage-test-" + Guid.NewGuid().ToString("N"));
        public string Storage => Path.Combine(Root, "storage");
        public string Identity => Path.Combine(Root, "installation", "installation.json");
        public readonly Dictionary<string, string?> Settings;

        public Install()
        {
            Directory.CreateDirectory(Storage);
            Directory.CreateDirectory(Path.GetDirectoryName(Identity)!);
            Settings = new()
            {
                ["FLEXGET_AUTH_DB"] = At(AuthDb),
                ["FLEXGET_EXECUTION_DB"] = At(ExecutionDb),
                ["FLEXGET_STATE_DB"] = At(StateDb),
                ["FLEXGET_DATA_PROTECTION_KEYS_DIR"] = At("keys"),
                ["FLEXGET_LOG_DIR"] = At("logs"),
                [InstallationStorage.Setting] = Identity,
                ["FLEXGET_BOOTSTRAP_ADMIN_USERNAME"] = "fixture-admin",
                ["FLEXGET_BOOTSTRAP_ADMIN_PASSWORD"] = ApiFixture.Password,
                ["FLEXGET_TRANSMISSION_ENABLED"] = "false"
            };
        }

        public string At(string name) => Path.Combine(Storage, name);
        public IConfiguration Configuration => new ConfigurationBuilder().AddInMemoryCollection(Settings).Build();
        public InstallationIdentity Provision(Action<string>? observe = null) => InstallationStorage.Provision(Configuration, Root, observe);
        public InstallationIdentity Adopt() => InstallationStorage.Adopt(Configuration, Root);

        public WebApplicationFactory<Program> Factory(string environment = "Production") => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            foreach (var (key, value) in Settings) builder.UseSetting(key, value);
        });

        /// <summary>
        /// Every file below the deployment, with its content. Adoption takes the ledger ownership,
        /// which is recorded in the lock file beside the ledger and nowhere else.
        /// </summary>
        public SortedDictionary<string, string> FilesButLock() { var files = Files(); files.Remove(Path.GetRelativePath(Root, At(ExecutionDb) + ".owner.lock")); return files; }
        public SortedDictionary<string, string> Files() => new(Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Root, path), path => Directory.Exists(path) ? "directory" : Hash(path)), StringComparer.Ordinal);

        /// <summary>An ordinary start that must be refused for this reason, and leave every byte as it was.</summary>
        public void Refused(string code, string environment = "Production")
        {
            var before = Files();
            using var factory = Factory(environment);
            var refusal = Refusal(Record.Exception(() => factory.Services));
            Assert.Equal(code, refusal.Code);
            Assert.Equal(before, Files());
            Assert.DoesNotContain(Root, refusal.Message);
            Assert.DoesNotContain(ApiFixture.Password, refusal.Message);
        }

        public async Task Starts()
        {
            using var factory = Factory();
            using var client = await SeriesEndpointTests.Login(factory);
            using var me = await client.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            using var health = await client.GetAsync("/healthz");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.True(factory.Services.GetRequiredService<StorePairing>().Inspect().Paired);
            client.Dispose();
            factory.Dispose();
            SqliteConnection.ClearAllPools(); // As the end of its process: accounts are read through a pool.
        }

        public void DeleteIdentity()
        {
            File.SetAttributes(Identity, FileAttributes.Normal);
            File.Delete(Identity);
        }

        public string[] Rows(string name, string query)
        {
            using var db = new SqliteConnection($"Data Source={At(name)};Pooling=False;Mode=ReadOnly");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = query;
            using var row = command.ExecuteReader();
            var rows = new List<string>();
            while (row.Read()) rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
            return [.. rows];
        }

        public void Sql(string name, string sql)
        {
            using var db = new SqliteConnection($"Data Source={At(name)};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
            }
        }
    }

    private static string Hash(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    private static InstallationStorageException Refusal(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
            if (current is InstallationStorageException refusal) return refusal;
        throw new InvalidOperationException("Not refused by the storage check: " + error);
    }

    private static string Code(Action action) => Refusal(Record.Exception(action)).Code;

    // ---------- provisioning and ordinary startup ----------

    [Fact]
    public async Task AFreshInstallationIsProvisionedOfflineAndThenStartsRepeatedly()
    {
        using var install = new Install();
        install.Refused("identity-missing");

        var identity = install.Provision();

        using (var json = JsonDocument.Parse(File.ReadAllText(install.Identity)))
            Assert.Equal([("version", "1"), ("installationId", identity.InstallationId), ("ledgerId", identity.LedgerId), ("stateId", identity.StateId)],
                json.RootElement.EnumerateObject().Select(p => (p.Name, p.Value.ToString())));
        Assert.Equal([$"{identity.InstallationId}|{identity.LedgerId}|{identity.StateId}|paired"],
            install.Rows(ExecutionDb, "SELECT installation,ledger_id,state_id,phase FROM installation_pairing"));
        Assert.Equal([$"{identity.InstallationId}|{identity.LedgerId}|{identity.StateId}"],
            install.Rows(StateDb, "SELECT installation,ledger_id,state_id FROM native_store_identity"));
        // The operator's account belongs to the first ordinary start, not to provisioning.
        Assert.Empty(install.Rows(AuthDb, "SELECT Id FROM AspNetUsers"));

        var published = (Hash(install.Identity), File.GetLastWriteTimeUtc(install.Identity));
        string[]? accounts = null;
        for (var start = 0; start < 3; start++)
        {
            await install.Starts();
            accounts ??= install.Rows(AuthDb, "SELECT Id,UserName FROM AspNetUsers");
            Assert.Single(accounts);
            Assert.Equal(accounts, install.Rows(AuthDb, "SELECT Id,UserName FROM AspNetUsers"));
            Assert.Equal(published, (Hash(install.Identity), File.GetLastWriteTimeUtc(install.Identity)));
        }
        Assert.Equal(["installation.json"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(install.Identity)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task TheIdentityMayBeReadOnlyInNormalOperation()
    {
        using var install = new Install();
        install.Provision();
        File.SetAttributes(install.Identity, FileAttributes.ReadOnly);

        await install.Starts();
    }

    [Theory]
    [InlineData("executions.sqlite")]
    [InlineData("state.sqlite")]
    [InlineData("auth.sqlite")]
    [InlineData("state.sqlite-journal")]
    [InlineData("executions.sqlite.owner.lock")]
    [InlineData("private-trackers.sqlite")]
    [InlineData("keys/key-fixture.xml")]
    [InlineData("logs/flexget.log")]
    public void ProvisioningRefusesStorageThatHoldsAnything(string name)
    {
        using var install = new Install();
        Directory.CreateDirectory(Path.GetDirectoryName(install.At(name))!);
        File.WriteAllText(install.At(name), "something of an earlier installation");
        var before = install.Files();

        Assert.Equal("storage-not-empty", Code(() => install.Provision()));

        Assert.Equal(before, install.Files());
    }

    [Fact]
    public void AnIdentityIsNeverReplacedByEitherOperation()
    {
        using var install = new Install();
        install.Provision();
        var before = install.Files();
        Assert.Equal("identity-already-exists", Code(() => install.Provision()));
        Assert.Equal("identity-already-exists", Code(() => install.Adopt()));
        Assert.Equal(before, install.Files());

        // Not for empty storage either, and not when another attempt publishes in between.
        using var raced = new Install();
        File.WriteAllText(raced.Identity, "the operator's file");
        Assert.Equal("identity-already-exists", Code(() => raced.Provision()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(raced.Storage));
        File.Delete(raced.Identity);
        Assert.Equal("identity-already-exists", Code(() => raced.Provision(point =>
        {
            if (point == "paired") File.WriteAllText(raced.Identity, "published meanwhile");
        })));
        Assert.Equal("published meanwhile", File.ReadAllText(raced.Identity));
    }

    [Fact]
    public void ProvisioningNeedsAPublishableIdentityBeforeItTouchesStorage()
    {
        using var install = new Install();
        Directory.Delete(Path.GetDirectoryName(install.Identity)!);
        Assert.Equal("identity-directory-missing", Code(() => install.Provision()));
        install.Settings[InstallationStorage.Setting] = install.At("installation.json");
        Assert.Equal("identity-inside-storage", Code(() => install.Provision()));
        install.Settings[InstallationStorage.Setting] = " ";
        Assert.Equal("identity-not-configured", Code(() => install.Provision()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(install.Storage));
    }

    // ---------- refused starts ----------

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Development")]
    public void NoEnvironmentNameInitializesStorage(string environment)
    {
        using var install = new Install();
        install.Refused("identity-missing", environment);
        Assert.Empty(Directory.EnumerateFileSystemEntries(install.Storage));
        install.Settings.Remove(InstallationStorage.Setting);
        install.Refused("identity-not-configured", environment);
    }

    [Theory]
    [InlineData("deleted", "identity-missing")]
    [InlineData("directory", "identity-malformed")]
    [InlineData("empty", "identity-malformed")]
    [InlineData("not-json", "identity-malformed")]
    [InlineData("array", "identity-malformed")]
    [InlineData("oversized", "identity-malformed")]
    [InlineData("extra-property", "identity-malformed")]
    [InlineData("missing-property", "identity-malformed")]
    [InlineData("duplicate-property", "identity-malformed")]
    [InlineData("malformed-installation", "identity-malformed")]
    [InlineData("malformed-ledger", "identity-malformed")]
    [InlineData("malformed-state", "identity-malformed")]
    [InlineData("text-version", "identity-malformed")]
    [InlineData("version-0", "identity-version-unsupported")]
    [InlineData("version-2", "identity-version-unsupported")]
    public async Task AnUnusableIdentityRefusesAnEstablishedInstallation(string change, string expected)
    {
        using var install = new Install();
        var id = install.Provision();
        await install.Starts();
        var valid = File.ReadAllText(install.Identity);
        install.DeleteIdentity();
        if (change == "directory") Directory.CreateDirectory(install.Identity);
        else if (change != "deleted")
        {
            var text = change switch
            {
                "empty" => "",
                "not-json" => "{",
                "array" => "[]",
                "oversized" => valid + new string(' ', 5000),
                "extra-property" => valid.Replace("\"version\"", "\"note\": \"x\", \"version\""),
                "missing-property" => valid.Replace($"\"ledgerId\": \"{id.LedgerId}\",", ""),
                "duplicate-property" => valid.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"),
                "malformed-installation" => valid.Replace(id.InstallationId, "IN1"),
                "malformed-ledger" => valid.Replace(id.LedgerId, id.LedgerId + "X"),
                "malformed-state" => valid.Replace(id.StateId, "../state"),
                "text-version" => valid.Replace("\"version\": 1", "\"version\": \"1\""),
                "version-0" => valid.Replace("\"version\": 1", "\"version\": 0"),
                "version-2" => valid.Replace("\"version\": 1", "\"version\": 2"),
                _ => throw new ArgumentOutOfRangeException(nameof(change))
            };
            Assert.NotEqual(valid, text);
            File.WriteAllText(install.Identity, text);
        }

        install.Refused(expected);
    }

    [Theory]
    [InlineData("ledger-missing", "execution-database-missing")]
    [InlineData("state-missing", "native-state-database-missing")]
    [InlineData("both-missing", "execution-database-missing")]
    [InlineData("auth-missing", "authentication-database-missing")]
    [InlineData("empty-volume", "execution-database-missing")]
    [InlineData("no-directory", "execution-database-missing")]
    [InlineData("both-empty", "execution-database-empty")]
    [InlineData("ledger-empty", "execution-database-empty")]
    [InlineData("state-empty", "native-state-database-empty")]
    [InlineData("auth-empty", "authentication-database-empty")]
    [InlineData("not-a-database", "execution-database-unreadable")]
    [InlineData("truncated-state", "native-state-database-unreadable")]
    [InlineData("foreign-schema", "execution-database-unidentified")]
    [InlineData("never-paired", "execution-database-unidentified")]
    [InlineData("state-never-paired", "native-state-database-unidentified")]
    public async Task MissingOrReplacedStorageIsRefusedAndNotReplaced(string change, string expected)
    {
        using var install = new Install();
        install.Provision();
        await install.Starts();
        void Delete(params string[] names) { foreach (var name in names) File.Delete(install.At(name)); }
        void Empty(params string[] names) { foreach (var name in names) File.WriteAllBytes(install.At(name), []); }
        switch (change)
        {
            case "ledger-missing": Delete(ExecutionDb); break;
            case "state-missing": Delete(StateDb); break;
            case "both-missing": Delete(ExecutionDb, StateDb); break;
            case "auth-missing": Delete(AuthDb); break;
            case "empty-volume": Directory.Delete(install.Storage, true); Directory.CreateDirectory(install.Storage); break;
            case "no-directory": Directory.Delete(install.Storage, true); break;
            case "both-empty": Empty(ExecutionDb, StateDb); break;
            case "ledger-empty": Empty(ExecutionDb); break;
            case "state-empty": Empty(StateDb); break;
            case "auth-empty": Empty(AuthDb); break;
            case "not-a-database": File.WriteAllText(install.At(ExecutionDb), new string('x', 8192)); break;
            case "truncated-state": File.WriteAllBytes(install.At(StateDb), File.ReadAllBytes(install.At(StateDb))[..100]); break;
            case "foreign-schema": Delete(ExecutionDb); install.Sql(ExecutionDb, "CREATE TABLE other(id INTEGER)"); break;
            // What two stores initialized on an empty volume look like before they are paired.
            case "never-paired":
                Delete(ExecutionDb, StateDb);
                using (new ExecutionHistoryStore(install.Configuration)) _ = new NativeStateStore(install.Configuration, TimeProvider.System);
                break;
            case "state-never-paired": Delete(StateDb); _ = new NativeStateStore(install.Configuration, TimeProvider.System); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        install.Refused(expected);
        // Nor is it taken for something that could be adopted.
        install.DeleteIdentity();
        var before = install.FilesButLock();
        Assert.Equal(expected, Code(() => install.Adopt()));
        Assert.Equal(before, install.FilesButLock());
    }

    [Theory]
    [InlineData("both", "installation-identity-mismatch")]
    [InlineData("state", "native-state-identity-mismatch")]
    [InlineData("ledger", "execution-ledger-identity-mismatch")]
    [InlineData("identity-installation", "installation-identity-mismatch")]
    [InlineData("identity-ledger", "execution-ledger-identity-mismatch")]
    [InlineData("identity-state", "pairing-identity-inconsistent")]
    [InlineData("ledger-row", "pairing-identity-inconsistent")]
    [InlineData("state-row", "pairing-identity-inconsistent")]
    public async Task StorageOfAnotherInstallationIsRefused(string change, string expected)
    {
        using var install = new Install();
        using var other = new Install();
        var identity = install.Provision();
        var foreign = other.Provision();
        await install.Starts();
        await other.Starts();
        void Identity(string from, string to)
        {
            var text = File.ReadAllText(install.Identity).Replace(from, to);
            install.DeleteIdentity();
            File.WriteAllText(install.Identity, text);
        }
        if (change is "both" or "ledger") File.Copy(other.At(ExecutionDb), install.At(ExecutionDb), true);
        if (change is "both" or "state") File.Copy(other.At(StateDb), install.At(StateDb), true);
        if (change is "identity-installation") Identity(identity.InstallationId, foreign.InstallationId);
        if (change is "identity-ledger") Identity(identity.LedgerId, foreign.LedgerId);
        if (change is "identity-state") Identity(identity.StateId, foreign.StateId);
        // The right files, paired with stores that are not here.
        if (change is "ledger-row") install.Sql(ExecutionDb, $"DROP TRIGGER installation_pairing_final; UPDATE installation_pairing SET state_id='{foreign.StateId}'");
        if (change is "state-row") install.Sql(StateDb, $"DROP TRIGGER native_store_identity_final; UPDATE native_store_identity SET ledger_id='{foreign.LedgerId}'");

        install.Refused(expected);

        if (change is "both" || change.StartsWith("identity-", StringComparison.Ordinal)) return;
        install.DeleteIdentity();
        var before = install.FilesButLock();
        // Adoption follows the pairing rules: it does not make a pair of what is none.
        Assert.StartsWith("pairing-", Code(() => install.Adopt()));
        Assert.Equal(before, install.FilesButLock());
    }

    [Fact]
    public async Task AStoreReplacedAfterTheReadOnlyCheckIsRefusedBeforeItIsWritten()
    {
        using var install = new Install();
        using var other = new Install();
        install.Provision();
        other.Provision();
        await install.Starts();
        var established = InstallationStorage.RequireEstablished(install.Configuration, install.Root);
        void Ledger() => new ExecutionHistoryStore(install.Configuration, established: established).Dispose();
        void State() => _ = new NativeStateStore(install.Configuration, TimeProvider.System, established: established);

        File.Copy(other.At(ExecutionDb), install.At(ExecutionDb), true);
        File.Copy(other.At(StateDb), install.At(StateDb), true);
        var before = (Hash(install.At(ExecutionDb)), Hash(install.At(StateDb)));
        Assert.Equal("execution-ledger-identity-mismatch", Code(Ledger));
        Assert.Equal("native-state-identity-mismatch", Code(State));
        Assert.Equal(before, (Hash(install.At(ExecutionDb)), Hash(install.At(StateDb))));

        File.Delete(install.At(ExecutionDb));
        File.Delete(install.At(StateDb));
        Assert.NotNull(Record.Exception(Ledger));
        Assert.NotNull(Record.Exception(State));
        Assert.False(File.Exists(install.At(ExecutionDb)) || File.Exists(install.At(StateDb)));
    }

    // ---------- what must still start ----------

    /// <summary>A killed writer leaves a journal. Reading the identity neither applies nor discards it.</summary>
    [Fact]
    public async Task AnInterruptedTransactionIsLeftToTheVerifiedWriter()
    {
        using var install = new Install();
        install.Provision();
        await install.Starts();
        foreach (var name in new[] { ExecutionDb, StateDb })
        {
            using var db = new SqliteConnection($"Data Source={install.At(name)};Pooling=False");
            db.Open();
            void Run(string sql) { using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
            Run("PRAGMA synchronous=FULL; PRAGMA cache_size=1; BEGIN IMMEDIATE");
            // Larger than the cache: written to the database before the commit that never comes.
            Run("CREATE TABLE interrupted(value BLOB); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<400) INSERT INTO interrupted SELECT randomblob(4000) FROM n");
            Copy(install.At(name), install.At(name) + ".crashed");
            Copy(install.At(name) + "-journal", install.At(name) + ".crashed-journal");
            Run("ROLLBACK");
        }
        foreach (var name in new[] { ExecutionDb, StateDb })
        {
            File.Move(install.At(name) + ".crashed", install.At(name), true);
            File.Move(install.At(name) + ".crashed-journal", install.At(name) + "-journal", true);
            Assert.True(new FileInfo(install.At(name)).Length > 1_000_000);
        }
        var before = install.Files();

        InstallationStorage.RequireEstablished(install.Configuration, install.Root);
        Assert.Equal(before, install.Files());

        await install.Starts();
        Assert.Empty(install.Rows(ExecutionDb, "SELECT name FROM sqlite_master WHERE name='interrupted'"));
        Assert.Empty(install.Rows(StateDb, "SELECT name FROM sqlite_master WHERE name='interrupted'"));

        static void Copy(string from, string to)
        {
            using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = new FileStream(to, FileMode.CreateNew);
            // Not the pages SQLite holds locked on Windows: those lie beyond 1 GiB.
            source.CopyTo(target);
        }
    }

    [Fact]
    public async Task AnOlderSchemaIsMigratedOnlyOnceItsIdentityIsVerified()
    {
        using var install = new Install();
        install.Provision();
        await install.Starts();
        // The state store as schema version 11 left it.
        install.Sql(StateDb, "DROP TABLE native_shared_history; DROP TABLE native_shared_seen; DROP TABLE native_shared_failure; UPDATE native_schema_meta SET version=11");
        var identity = File.ReadAllText(install.Identity);
        install.DeleteIdentity();
        install.Refused("identity-missing");

        // Adoption does not migrate either.
        install.Adopt();
        Assert.Equal(identity, File.ReadAllText(install.Identity));
        Assert.Equal(["11"], install.Rows(StateDb, "SELECT version FROM native_schema_meta"));

        await install.Starts();
        Assert.Equal([NativeStateSchema.CurrentVersion.ToString()], install.Rows(StateDb, "SELECT version FROM native_schema_meta"));
        Assert.Equal(["3"], install.Rows(StateDb, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE 'native_shared_%'"));
    }

    // ---------- interruption and competition ----------

    /// <summary>Provisioning in a process of its own, killed at one point.</summary>
    internal static int Crash(string root, string point)
    {
        InstallationStorage.Provision(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FLEXGET_AUTH_DB"] = Path.Combine(root, "storage", AuthDb),
            [InstallationStorage.Setting] = Path.Combine(root, "installation", "installation.json")
        }).Build(), root, reached => { if (reached == point) { Console.WriteLine("reached"); Console.Out.Flush(); Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite); } });
        return 3;
    }

    private static async Task KillProvisioning(Install install, string point)
    {
        var (_, output, _) = await Finish(Start(new Dictionary<string, string?>(), ["--provision-crash", install.Root, point]));
        Assert.Equal("reached", output.Trim());
        Assert.False(File.Exists(install.Identity));
    }

    [Theory]
    [InlineData("claimed", "execution-database-empty")]
    [InlineData("stores-created", "execution-database-unidentified")]
    [InlineData("pairing-begun", "native-state-database-unidentified")]
    [InlineData("pairing-state-written", "pairing-incomplete")]
    public async Task ProvisioningKilledBeforePairingCompletesIsNeitherStartedNorRepeatedNorAdopted(string point, string expected)
    {
        using var install = new Install();
        await KillProvisioning(install, point);
        var before = install.Files();

        install.Refused("identity-missing");
        Assert.Equal("storage-not-empty", Code(() => install.Provision()));
        Assert.Equal(before, install.Files());
        before = install.FilesButLock();
        Assert.Equal(expected, Code(() => install.Adopt()));
        Assert.Equal(before, install.FilesButLock());

        // The documented recovery: the half-made files are set aside, and new storage is provisioned.
        Directory.Move(install.Storage, install.Storage + ".set-aside");
        Directory.CreateDirectory(install.Storage);
        install.Provision();
        await install.Starts();
    }

    [Fact]
    public async Task ProvisioningKilledBeforePublicationIsCompletedByVerifiedAdoption()
    {
        using var install = new Install();
        await KillProvisioning(install, "paired");
        install.Refused("identity-missing");
        Assert.Equal("storage-not-empty", Code(() => install.Provision()));

        var identity = install.Adopt();

        Assert.Equal([$"{identity.InstallationId}|{identity.LedgerId}|{identity.StateId}|paired"],
            install.Rows(ExecutionDb, "SELECT installation,ledger_id,state_id,phase FROM installation_pairing"));
        await install.Starts();
    }

    [Fact]
    public async Task OnlyOneOfTwoProvisioningAttemptsCanHaveTheStorage()
    {
        for (var round = 0; round < 5; round++)
        {
            using var install = new Install();
            // Two operators, two identity files, one volume.
            var second = Path.Combine(install.Root, "second", "installation.json");
            Directory.CreateDirectory(Path.GetDirectoryName(second)!);
            using var start = new Barrier(2);
            var attempts = await Task.WhenAll(new[] { install.Identity, second }.Select(path => Task.Run(() =>
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(install.Settings)
                    .AddInMemoryCollection(new Dictionary<string, string?> { [InstallationStorage.Setting] = path }).Build();
                start.SignalAndWait();
                return Record.Exception(() => { InstallationStorage.Provision(configuration, install.Root); });
            })));

            var refused = Assert.Single(attempts, error => error is not null);
            Assert.Equal("storage-not-empty", Refusal(refused).Code);
            Assert.True(File.Exists(install.Identity) ^ File.Exists(second));
            if (File.Exists(second)) install.Settings[InstallationStorage.Setting] = second;
            await install.Starts();
        }
    }

    [Fact]
    public async Task ARunningInstallationKeepsItsStorageToItself()
    {
        using var install = new Install();
        install.Provision();
        using var running = install.Factory();
        using var client = await SeriesEndpointTests.Login(running);

        using (var competing = install.Factory())
            Assert.Equal("execution-ledger-ownership-unavailable", Assert.IsType<ExecutionProblem>(Record.Exception(() => competing.Services)).Message);
        install.DeleteIdentity();
        Assert.Equal("storage-in-use", Code(() => install.Adopt()));
        Assert.Equal("storage-not-empty", Code(() => install.Provision()));

        Assert.False(File.Exists(install.Identity));
        using var me = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    // ---------- the real process ----------

    [Fact]
    public async Task TheCommandsRunOfflineAndAnOrdinaryProcessStartIsRefusedWithoutThem()
    {
        using var install = new Install();
        using var remote = new TcpListener(IPAddress.Loopback, 0);
        remote.Start();
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        install.Settings["ASPNETCORE_URLS"] = "http://127.0.0.1:" + port;
        install.Settings["FLEXGET_TRANSMISSION_ENABLED"] = "true";
        install.Settings["FLEXGET_TRANSMISSION_RPC_URL"] = $"http://127.0.0.1:{((IPEndPoint)remote.LocalEndpoint).Port}/transmission/rpc";

        await RefusedProcess(install, "installation-storage-refused: identity-missing");

        var provisioned = await Api(install, InstallationStorage.ProvisionCommand);
        Assert.True(provisioned.Exit == 0, provisioned.Output);
        Assert.Contains("Provisioned installation IN", provisioned.Output);
        // It did not become the application: no account, no key, no log, no server.
        Assert.Empty(install.Rows(AuthDb, "SELECT Id FROM AspNetUsers"));
        Assert.False(Directory.Exists(install.At("keys")) || Directory.Exists(install.At("logs")));

        var repeated = await Api(install, InstallationStorage.ProvisionCommand);
        Assert.Equal(1, repeated.Exit);
        Assert.Contains("installation-storage-refused: identity-already-exists", repeated.Output);

        var identity = File.ReadAllText(install.Identity);
        install.DeleteIdentity();
        var adopted = await Api(install, InstallationStorage.AdoptCommand);
        Assert.True(adopted.Exit == 0, adopted.Output);
        Assert.Equal(identity, File.ReadAllText(install.Identity));

        // The wrong, empty volume under an established identity.
        Directory.Move(install.Storage, install.Storage + ".elsewhere");
        Directory.CreateDirectory(install.Storage);
        await RefusedProcess(install, "installation-storage-refused: execution-database-missing");

        Directory.Delete(install.Storage);
        Directory.Move(install.Storage + ".elsewhere", install.Storage);
        await Serves(install, port);
        Assert.Single(install.Rows(AuthDb, "SELECT Id FROM AspNetUsers"));
        Assert.Equal(identity, File.ReadAllText(install.Identity));
        Assert.False(remote.Pending());
    }

    [Fact]
    public async Task AnOrdinaryProcessStartIsRefusedForDamagedManagedSourceStorage()
    {
        using var install = new Install();
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        install.Settings["ASPNETCORE_URLS"] = "http://127.0.0.1:" + port;
        // Managed source storage, as in the container.
        install.Settings["DOTNET_RUNNING_IN_CONTAINER"] = "true";
        install.Settings["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(install.Root, "sources");
        install.Settings["FLEXGET_CONFIG_PATH"] = Path.Combine(install.Root, "config.yml");
        File.WriteAllText(install.Settings["FLEXGET_CONFIG_PATH"]!, "tasks: {}\n");
        var identity = install.Provision();
        Assert.Equal(1, new ImportedSources(install.Configuration, identity).SaveConfiguration("tasks: {process_task: {seen: false}}", default, true));
        var pointer = Path.Combine(install.Settings["FLEXGET_SOURCE_UPLOAD_DIR"]!, "active");
        var generation = File.ReadAllText(pointer);

        File.Delete(pointer);
        await RefusedProcess(install, "managed-source-storage-refused: source-pointer-missing");

        File.WriteAllText(pointer, generation);
        await Serves(install, port);
    }

    /// <summary>The application's own process starts on this installation and answers its health check.</summary>
    private static async Task Serves(Install install, int port)
    {
        using var process = Launch(install, []);
        // Read, or the process would stop at a full pipe.
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port), Timeout = TimeSpan.FromSeconds(5) };
            var waiting = Stopwatch.StartNew();
            while (true)
            {
                Assert.False(process.HasExited, "The verified installation did not start.");
                try { using var ready = await client.GetAsync("/healthz"); if (ready.IsSuccessStatusCode) break; }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
                Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(30));
                await Task.Delay(50);
            }
        }
        finally { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
    }

    private static Task<(int Exit, string Output, string Error)> Api(Install install, params string[] arguments) => Finish(Launch(install, arguments));

    /// <summary>
    /// The application's own process, <c>dotnet FlexGet.Api.dll</c>, as the image starts it: no harness
    /// stands between Program and the exit code the tests observe.
    /// </summary>
    private static Process Launch(Install install, string[] arguments) => Start(install.Settings, arguments, install.Root, typeof(Program).Assembly.Location);

    /// <summary>A refused ordinary start: exit 1, the one line with the code on standard error, no stack trace, nothing written.</summary>
    private static async Task RefusedProcess(Install install, string refusal)
    {
        var before = install.Files();
        var (exit, output, error) = await Api(install);
        Assert.True(exit == 1, $"exit {exit}: {output}");
        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith(refusal + ". ", Assert.Single(lines));
        Assert.Equal(error, output); // Standard output stays empty.
        Assert.DoesNotContain("Unhandled exception", output);
        Assert.DoesNotContain(install.Root, output);
        Assert.DoesNotContain(ApiFixture.Password, output);
        Assert.Equal(before, install.Files());
    }

    private static Process Start(Dictionary<string, string?> settings, string[] arguments, string? directory = null, string? assembly = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = directory ?? Path.GetTempPath()
        };
        start.ArgumentList.Add(assembly ?? typeof(InstallationStorageTests).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // Nothing of the caller's own configuration reaches a child.
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("FLEXGET_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
        start.Environment["DOTNET_ENVIRONMENT"] = start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        foreach (var (name, value) in settings) start.Environment[name] = value;
        return Process.Start(start)!;
    }

    /// <summary>The exit code, standard output and standard error together, and standard error alone.</summary>
    private static async Task<(int Exit, string Output, string Error)> Finish(Process process)
    {
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            var standardError = await error;
            return (process.ExitCode, await output + standardError, standardError);
        }
    }
}
