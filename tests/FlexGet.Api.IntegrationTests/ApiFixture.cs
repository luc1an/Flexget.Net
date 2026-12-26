using FlexGet.Api.Authority;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ApiFixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "flexget-api-test-" + Guid.NewGuid().ToString("N"));

        /// <summary>The files of another fixture, as a second process finds them. Nothing is written.</summary>
        internal ApiFixture(string existing) => DirectoryPath = existing;
        public string DatabasePath => Path.Combine(DirectoryPath, "legacy.sqlite");
        public string YamlPath => Path.Combine(DirectoryPath, "sanitized.yml");
        // Synthetic test credentials, never loaded from a user's environment.
        public const string Password = "Fixture-Only-Password9!";

        public ApiFixture()
        {
            Directory.CreateDirectory(DirectoryPath);
            var seed = Path.Combine(DirectoryPath, "seed.sqlite");
            using (var db = new SqliteConnection($"Data Source={seed};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE series (id INTEGER PRIMARY KEY, name TEXT, name_lower TEXT);
                    CREATE TABLE series_tasks (series_id INTEGER, name TEXT);
                    CREATE TABLE series_alternate_names (series_id INTEGER, alt_name TEXT);
                    INSERT INTO series VALUES (1, 'Fixture Show', 'fixture show');
                    INSERT INTO series_tasks VALUES (1, 'fixture_task');
                    INSERT INTO series_alternate_names VALUES (1, 'Fixture Alias');
                    """;
                command.ExecuteNonQuery();
            }
            File.Copy(seed, DatabasePath);
            File.WriteAllText(YamlPath, """
                tasks:
                  fixture_task:
                    mock_plugin:
                      password: fixture-secret-marker
                  _hidden_task:
                    mock_plugin: true
                """);
        }

        /// <summary>Beside the disposable storage, never inside it, as a deployment keeps it.</summary>
        public string IdentityPath => Path.Combine(DirectoryPath + "-installation", "installation.json");
        private readonly object provisioning = new();

        /// <summary>
        /// The explicit provisioning of this disposable installation, once. A host without a fixture
        /// has no identity and cannot start, so no test can open or create other storage.
        /// </summary>
        internal void Provision(params (string Name, string Value)[] settings)
        {
            lock (provisioning)
            {
                if (File.Exists(IdentityPath)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(IdentityPath)!);
                InstallationStorage.Provision(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["FLEXGET_AUTH_DB"] = Path.Combine(DirectoryPath, "auth.sqlite"),
                    [InstallationStorage.Setting] = IdentityPath,
                    ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
                    ["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(DirectoryPath, "imports")
                }).AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Name, (string?)s.Value))).Build(), DirectoryPath);
            }
        }

        internal InstallationIdentity SourceIdentity => InstallationStorage.RequireEstablished(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["FLEXGET_AUTH_DB"] = Path.Combine(DirectoryPath, "auth.sqlite"), [InstallationStorage.Setting] = IdentityPath }).Build(), DirectoryPath);

        internal FlexGet.Api.Configuration.ImportedSources ManagedSources(IConfiguration settings)
        {
            Provision(("DOTNET_RUNNING_IN_CONTAINER", settings["DOTNET_RUNNING_IN_CONTAINER"] ?? ""),
                ("FLEXGET_SOURCE_UPLOAD_DIR", settings["FLEXGET_SOURCE_UPLOAD_DIR"] ?? ""));
            return new(settings, SourceIdentity);
        }

        public ApiFactory CreateFactory(string? password = Password, bool provision = true) => new(this, password, provision: provision);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Path.GetDirectoryName(IdentityPath) is { } installation && Directory.Exists(installation)) Directory.Delete(installation, recursive: true);
            // A file written as the host stops can be held for a moment by the operating system
            // (on Windows, by a scanner): retried briefly, then the failure is reported.
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(DirectoryPath, recursive: true); return; }
                catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
            }
        }
    }

    public sealed class ApiFactory(ApiFixture fixture, string? password, bool uploads = false, bool provision = true) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (provision) fixture.Provision();
            builder.UseEnvironment("Production");
            builder.UseSetting(InstallationStorage.Setting, fixture.IdentityPath);
            builder.UseSetting("DOTNET_RUNNING_IN_CONTAINER", uploads ? "true" : "false");
            if (uploads) builder.UseSetting("FLEXGET_SOURCE_UPLOAD_DIR", Path.Combine(fixture.DirectoryPath, "imports"));
            builder.UseSetting("FLEXGET_AUTH_DB", Path.Combine(fixture.DirectoryPath, "auth.sqlite"));
            builder.UseSetting("FLEXGET_DATA_PROTECTION_KEYS_DIR", Path.Combine(fixture.DirectoryPath, "keys"));
            builder.UseSetting("FLEXGET_CONFIG_PATH", fixture.YamlPath);
            builder.UseSetting("FLEXGET_LEGACY_DB", fixture.DatabasePath);
            builder.UseSetting("FLEXGET_BOOTSTRAP_ADMIN_USERNAME", "fixture-admin");
            builder.UseSetting("FLEXGET_BOOTSTRAP_ADMIN_PASSWORD", password ?? "");
            builder.UseSetting("FLEXGET_TRUSTED_PROXY_NETWORK", "10.42.0.0/24");
        }

        public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }
}
