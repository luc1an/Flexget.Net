using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.AppHost;
using FlexGet.Development;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

[Collection(ChildApiProcessCollection.Name)]
public sealed class AspireProcessTests : IDisposable
{
    private readonly string repository = Path.Combine(Path.GetTempPath(), "flexget-aspire-process-" + Guid.NewGuid().ToString("N"));

    private DevelopmentEnvironment Create(string instance = "process", int? port = null, bool provision = true)
    {
        var development = DevelopmentEnvironment.Create(Path.Combine(repository, "tools", "FlexGet.AppHost"), new Dictionary<string, string?>
        {
            ["FLEXGET_ASPIRE_INSTANCE"] = instance,
            ["FLEXGET_ASPIRE_API_PORT"] = (port ?? FreePort()).ToString(),
            ["FLEXGET_ASPIRE_WEB_PORT"] = FreePort().ToString()
        });
        if (provision) Provision(development);
        return development;
    }

    /// <summary>What AppHost runs before the API of a new instance.</summary>
    internal static void Provision(DevelopmentEnvironment development)
    {
        if (!development.IsNew) return;
        DevelopmentStorage.RestrictProcessFileCreation();
        InstallationStorage.Provision(new ConfigurationBuilder().AddInMemoryCollection(
            development.ApiEnvironment.Select(item => KeyValuePair.Create(item.Key, (string?)item.Value))).Build(), development.Root);
        Assert.False(development.IsNew);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class Child : IAsyncDisposable
    {
        internal Process Process { get; }
        private readonly Task<string> output, error;
        private readonly string cookiePrefix;
        internal Child(DevelopmentEnvironment development, params (string Key, string? Value)[] overrides)
            : this(development.Root, development.ApiEnvironment, overrides) { }

        internal Child(string root, IReadOnlyDictionary<string, string> environment, params (string Key, string? Value)[] overrides)
            : this(root, environment, [], overrides) { }

        internal Child(string root, IReadOnlyDictionary<string, string> environment, string[] arguments, params (string Key, string? Value)[] overrides)
        {
            cookiePrefix = environment.GetValueOrDefault("FLEXGET_ASPIRE_ISOLATED") == "1"
                ? "FlexGet.Aspire." + environment.GetValueOrDefault("FLEXGET_ASPIRE_INSTANCE") : "FlexGet";
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            start.ArgumentList.Add(typeof(AspireProcessTests).Assembly.Location);
            start.ArgumentList.Add("--aspire-api");
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            // Tests do not depend on the caller's credentials or runtime hooks.
            foreach (var key in start.Environment.Keys.ToArray())
            {
                bool reject;
                try { DevelopmentConfiguration.RejectInherited(key, start.Environment[key]); reject = false; }
                catch (InvalidOperationException) { reject = true; }
                if (reject || key.StartsWith("FLEXGET_", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(key);
            }
            foreach (var (key, value) in environment) start.Environment[key] = value;
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            foreach (var (key, value) in overrides)
                if (value is null) start.Environment.Remove(key); else start.Environment[key] = value;
            Process = Process.Start(start)!;
            output = Process.StandardOutput.ReadToEndAsync();
            error = Process.StandardError.ReadToEndAsync();
        }
        internal async Task Ready(HttpClient client)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                if (Process.HasExited) throw new InvalidOperationException(await Logs());
                try
                {
                    using var response = await client.GetAsync("/healthz");
                    if (response.IsSuccessStatusCode) { await VerifyInstance(client, cookiePrefix); return; }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { } // A health request may time out while the full suite saturates the machine.
                await Task.Delay(50);
            }
            await Stop();
            throw new TimeoutException("Development API did not become ready. " + await Logs());
        }
        internal static async Task VerifyInstance(HttpClient client, string expectedPrefix)
        {
            // Health alone can belong to another child that won the released port.
            // Probe without inherited cookies, including after a persistence restart.
            using var probe = new HttpClient(new HttpClientHandler { UseCookies = false }) { Timeout = client.Timeout };
            using var response = await probe.GetAsync(new Uri(client.BaseAddress!, "/api/auth/csrf"));
            if (!response.IsSuccessStatusCode || !response.Headers.TryGetValues("Set-Cookie", out var cookies) ||
                !cookies.Any(cookie => cookie.StartsWith(expectedPrefix + ".Csrf=", StringComparison.Ordinal)))
                throw new InvalidOperationException("development-response-instance-mismatch");
        }
        internal async Task<string> Logs() => await output + await error;
        internal async Task Stop()
        {
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        public async ValueTask DisposeAsync() { await Stop(); Process.Dispose(); }
    }

    [Theory]
    [InlineData("Production", "Production")]
    [InlineData("Staging", "Staging")]
    [InlineData("Custom", "Custom")]
    [InlineData("Production", "Development")]
    [InlineData("Development", "Production")]
    [InlineData(null, "Production")]
    [InlineData("Production", null)]
    [InlineData(null, null)]
    public async Task NonDevelopmentOrConflictingEnvironmentsRejectIsolationBeforeCreatingAnyState(string? dotnet, string? aspnet)
    {
        Directory.CreateDirectory(repository);
        await using var child = new Child(repository, new Dictionary<string, string>
        {
            ["FLEXGET_ASPIRE_ISOLATED"] = "1",
            ["FLEXGET_ASPIRE_ROOT"] = Path.Combine(repository, ".artifacts", "aspire-dev", "guard"),
            ["FLEXGET_ASPIRE_INSTANCE"] = "guard",
            ["FLEXGET_ASPIRE_API_PORT"] = FreePort().ToString()
        }, ("DOTNET_ENVIRONMENT", dotnet), ("ASPNETCORE_ENVIRONMENT", aspnet));
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, child.Process.ExitCode);
        Assert.Contains("development-isolation-requires-development", await child.Logs());
        Assert.Empty(Directory.EnumerateFileSystemEntries(repository));
    }

    [Theory]
    [InlineData("aspnetcore_environment")]
    [InlineData("dotnet_environment")]
    public async Task AlternateEnvironmentVariableCasingCannotHideProduction(string variable)
    {
        Directory.CreateDirectory(repository);
        await using var child = new Child(repository, new Dictionary<string, string> { ["FLEXGET_ASPIRE_ISOLATED"] = "1" },
            (variable, "Production"));
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, child.Process.ExitCode);
        Assert.Contains("development-isolation-requires-development", await child.Logs());
        Assert.Empty(Directory.EnumerateFileSystemEntries(repository));
    }

    [Theory]
    [InlineData("Production", "--environment", "Development", "development-isolation-requires-development")]
    [InlineData("Development", "--environment", "Production", "development-isolation-requires-development")]
    [InlineData("Development", "--FLEXGET_AUTH_DB", "external.sqlite", "development-api-arguments-rejected")]
    public async Task CommandLineCannotBypassTheEnvironmentOrApplicationConfigurationBoundary(string environment, string argument, string value, string code)
    {
        Directory.CreateDirectory(repository);
        await using var child = new Child(repository, new Dictionary<string, string> { ["FLEXGET_ASPIRE_ISOLATED"] = "1" },
            [argument, value], ("DOTNET_ENVIRONMENT", environment), ("ASPNETCORE_ENVIRONMENT", environment));
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, child.Process.ExitCode);
        Assert.Contains(code, await child.Logs());
        Assert.Empty(Directory.EnumerateFileSystemEntries(repository));
    }

    [Fact]
    public async Task ProductionWithoutMarkerStillRejectsMalformedApplicationConfiguration()
    {
        Directory.CreateDirectory(repository);
        File.WriteAllText(Path.Combine(repository, "appsettings.Production.json"), "{ malformed production fixture");
        await using var child = new Child(repository, new Dictionary<string, string>(),
            ("DOTNET_ENVIRONMENT", "Production"), ("ASPNETCORE_ENVIRONMENT", "Production"));
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, child.Process.ExitCode);
        Assert.Contains("Failed to load configuration from file", await child.Logs());
        Assert.Single(Directory.EnumerateFileSystemEntries(repository));
    }

    [Theory]
    [InlineData("Development", "Development")]
    [InlineData("Development", null)]
    [InlineData(null, "Development")]
    public async Task OnlyExplicitUnconflictedDevelopmentCanActivateIsolation(string? dotnet, string? aspnet)
    {
        var development = Create();
        using var client = new HttpClient { BaseAddress = new Uri("http://localhost:" + development.ApiPort) };
        await using var child = new Child(development, ("DOTNET_ENVIRONMENT", dotnet), ("ASPNETCORE_ENVIRONMENT", aspnet));
        await child.Ready(client);
    }

    [Fact]
    public async Task ChildReadinessRejectsAHealthyDifferentInstance()
    {
        var development = Create("foreign");
        using var client = new HttpClient { BaseAddress = new Uri("http://localhost:" + development.ApiPort) };
        await using var child = new Child(development);
        await child.Ready(client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Child.VerifyInstance(client, "FlexGet.Aspire.process"));
        Assert.Equal("development-response-instance-mismatch", error.Message);
        await Child.VerifyInstance(client, "FlexGet.Aspire.foreign");
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Development.json")]
    public async Task MalformedDefaultApplicationFilesAreNeverLoadedInIsolation(string name)
    {
        var development = Create();
        var path = Path.Combine(development.Root, name);
        File.WriteAllText(path, "{ invalid JSON must never be parsed");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var client = new HttpClient { BaseAddress = new Uri("http://localhost:" + development.ApiPort) };
        await using var child = new Child(development);
        await child.Ready(client);
        Assert.Equal("{ invalid JSON must never be parsed", File.ReadAllText(path));
    }

    [Fact]
    public async Task ProductionWithoutMarkerRetainsNormalConfigurationAndAuthentication()
    {
        Directory.CreateDirectory(Path.Combine(repository, "storage"));
        Directory.CreateDirectory(Path.Combine(repository, "installation"));
        var port = FreePort();
        var auth = Path.Combine(repository, "storage", "production-fixture.sqlite");
        File.WriteAllText(Path.Combine(repository, "appsettings.Production.json"), JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://localhost:" + port,
            ["FLEXGET_AUTH_DB"] = auth,
            ["FLEXGET_EXECUTION_DB"] = Path.Combine(repository, "storage", "production-ledger-fixture.sqlite"),
            ["FLEXGET_INSTALLATION_IDENTITY"] = Path.Combine(repository, "installation", "installation.json"),
            ["FLEXGET_DATA_PROTECTION_KEYS_DIR"] = Path.Combine(repository, "production-key-fixture"),
            ["FLEXGET_BOOTSTRAP_ADMIN_USERNAME"] = "production-fixture",
            ["FLEXGET_BOOTSTRAP_ADMIN_PASSWORD"] = ApiFixture.Password,
            ["FLEXGET_TRANSMISSION_ENABLED"] = "false",
            ["Serilog:Using:0"] = "Serilog.Sinks.Console",
            ["Serilog:WriteTo:0:Name"] = "Console"
        }));
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() })
        { BaseAddress = new Uri("http://localhost:" + port) };
        (string, string?)[] production = [("DOTNET_ENVIRONMENT", "Production"), ("ASPNETCORE_ENVIRONMENT", "Development"),
            ("ASPNETCORE_URLS", "http://localhost:" + port), ("DOTNET_RUNNING_IN_CONTAINER", "false")];
        await using (var provisioning = new Child(repository, new Dictionary<string, string>(), ["--provision-installation"], production))
        {
            await provisioning.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(provisioning.Process.ExitCode == 0, await provisioning.Logs());
        }
        await using var child = new Child(repository, new Dictionary<string, string>(), production);
        await child.Ready(client); // DOTNET_ENVIRONMENT wins on the unchanged normal path.
        Assert.True(File.Exists(auth));
        Assert.False(Directory.Exists(Path.Combine(repository, ".artifacts")));
        using var csrf = await client.GetAsync("/api/auth/csrf");
        Assert.StartsWith("FlexGet.Csrf=", Assert.Single(csrf.Headers.GetValues("Set-Cookie")));
        var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "production-fixture", password = ApiFixture.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.StartsWith("FlexGet.Auth=", Assert.Single(login.Headers.GetValues("Set-Cookie")));
        await child.Stop();
        Assert.Contains("Hosting environment: Production", await child.Logs());
    }

    [Theory]
    [InlineData("Kestrel:Endpoints:Live:Url")]
    [InlineData("Kestrel__Endpoints__Live__Url")]
    [InlineData("Serilog:WriteTo:0:Name")]
    [InlineData("Serilog__WriteTo__0__Name")]
    [InlineData("ASPNETCORE_CONTENTROOT")]
    [InlineData("DOTNET_CONTENTROOT")]
    public async Task ActualChildRejectsInheritedConfigurationBeforeOpeningIdentity(string key)
    {
        var development = Create(provision: false);
        await using var child = new Child(development, (key, "sensitive-test-value"));
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, child.Process.ExitCode);
        var logs = await child.Logs();
        Assert.Contains("development-inherited-setting-rejected: " + key, logs);
        Assert.DoesNotContain("sensitive-test-value", logs);
        Assert.False(File.Exists(development.ApiEnvironment["FLEXGET_AUTH_DB"]));
    }

    [Fact]
    public async Task EffectiveChildConfigurationCookiesCsrfAndPersistenceAreIsolated()
    {
        var development = Create();
        var unexpectedPort = FreePort();
        var sink = Path.Combine(repository, "unexpected-log.txt");
        // The isolated builder must never install this application provider.
        var injected = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Kestrel"] = new { Endpoints = new { Live = new { Url = "http://0.0.0.0:" + unexpectedPort } } },
            ["Serilog"] = new { WriteTo = new[] { new { Name = "File", Args = new { path = sink } } } },
            ["FLEXGET_AUTH_DB"] = Path.Combine(repository, "wrong-auth.sqlite"),
            ["FLEXGET_TRANSMISSION_ENABLED"] = "true"
        });
        File.WriteAllText(Path.Combine(development.Root, "appsettings.Development.json"), injected);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(development.Root, "appsettings.Development.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:" + development.ApiPort), Timeout = TimeSpan.FromSeconds(15) };
        string cookie;
        var password = File.ReadAllText(development.PasswordFile);
        await using (var child = new Child(development,
            ("LOGGING__CONSOLE__FORMATTERNAME", "simple"),
            ("LOGGING__CONSOLE__FORMATTEROPTIONS__INCLUDESCOPES", "true"),
            ("ASPNETCORE_URLS", "http://0.0.0.0:" + unexpectedPort),
            ("FLEXGET_AUTH_DB", Path.Combine(repository, "inherited-auth.sqlite")),
            ("FLEXGET_TRANSMISSION_ENABLED", "true"), ("SMTP_PASSWORD", "never-consume")))
        {
            await child.Ready(client);
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(endpoint => endpoint.Port == development.ApiPort).ToArray();
            Assert.NotEmpty(listeners);
            Assert.All(listeners, endpoint => Assert.True(IPAddress.IsLoopback(endpoint.Address), "Unexpected non-loopback listener: " + endpoint));
            Assert.Contains(listeners, endpoint => endpoint.Address.Equals(IPAddress.Loopback));
            if (Socket.OSSupportsIPv6) Assert.Contains(listeners, endpoint => endpoint.Address.Equals(IPAddress.IPv6Loopback));
            using var missing = await client.PostAsJsonAsync("/api/auth/login", new { username = "aspire-admin", password });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            using var csrf = await client.GetAsync("/api/auth/csrf");
            var csrfCookie = Assert.Single(csrf.Headers.GetValues("Set-Cookie"));
            Assert.StartsWith("FlexGet.Aspire.process.Csrf=", csrfCookie);
            Assert.Contains("httponly", csrfCookie); Assert.Contains("samesite=strict", csrfCookie);
            var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
            using var invalid = await client.PostAsJsonAsync("/api/auth/login", new { username = "aspire-admin", password });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "aspire-admin", password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
            Assert.StartsWith("FlexGet.Aspire.process.Auth=", cookie);
            Assert.Contains("httponly", cookie); Assert.Contains("samesite=strict", cookie);
            using var health = await client.GetAsync("/api/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            using var socket = new TcpClient();
            await Assert.ThrowsAsync<SocketException>(() => socket.ConnectAsync(IPAddress.Loopback, unexpectedPort));
            await child.Stop();
            var logs = await child.Logs();
            Assert.DoesNotContain(password, logs);
            Assert.DoesNotContain("never-consume", logs);
        }
        Assert.False(File.Exists(sink));
        Assert.False(File.Exists(Path.Combine(repository, "wrong-auth.sqlite")));
        Assert.False(File.Exists(Path.Combine(repository, "inherited-auth.sqlite")));
        var restarted = Create(port: development.ApiPort);
        Assert.Equal(password, File.ReadAllText(restarted.PasswordFile));
        await using (var child = new Child(restarted))
        {
            await child.Ready(client);
            using var me = await client.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode); // Cookie and DP keys survived a real process restart.
            await child.Stop();
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = development.ApiEnvironment["FLEXGET_EXECUTION_DB"], Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var tables = db.CreateCommand();
        tables.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name != 'execution_meta' AND (name LIKE '%grant%' OR name LIKE '%execution%' OR name LIKE '%notification%')";
        var names = new List<string>();
        using (var rows = tables.ExecuteReader()) while (rows.Read()) names.Add(rows.GetString(0));
        Assert.NotEmpty(names);
        foreach (var name in names)
        {
            using var count = db.CreateCommand(); count.CommandText = "SELECT COUNT(*) FROM \"" + name.Replace("\"", "\"\"") + "\"";
            Assert.Equal(0L, (long)count.ExecuteScalar()!);
        }
    }

    [Fact]
    public async Task TwoInstancesKeepIndependentSessionsInTheSameBrowserCookieJar()
    {
        var one = Create("one");
        var two = Create("two");
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
        using var first = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost:" + one.ApiPort) };
        using var second = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost:" + two.ApiPort) };
        handler.CookieContainer.Add(first.BaseAddress, new Cookie("FlexGet.Auth", "compose-session", "/"));
        handler.CookieContainer.Add(first.BaseAddress, new Cookie("FlexGet.Csrf", "compose-csrf", "/"));
        await using var childOne = new Child(one);
        await using var childTwo = new Child(two);
        await childOne.Ready(first); await childTwo.Ready(second);
        foreach (var (client, development) in new[] { (first, one), (second, two) })
        {
            var token = (await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf")).GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "aspire-admin", password = File.ReadAllText(development.PasswordFile) });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
        using var meOne = await first.GetAsync("/api/auth/me");
        using var meTwo = await second.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, meOne.StatusCode); Assert.Equal(HttpStatusCode.OK, meTwo.StatusCode);
        Assert.Equal("compose-session", handler.CookieContainer.GetCookies(first.BaseAddress)["FlexGet.Auth"]!.Value);
        Assert.Equal("compose-csrf", handler.CookieContainer.GetCookies(first.BaseAddress)["FlexGet.Csrf"]!.Value);
    }

    [Fact]
    public async Task OccupiedApiPortFailsWithoutChangingExistingInstanceCredentials()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var development = Create(port: ((IPEndPoint)occupied.LocalEndpoint).Port);
        var password = File.ReadAllText(development.PasswordFile);
        await using var child = new Child(development);
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, child.Process.ExitCode);
        Assert.Contains("address already in use", (await child.Logs()).ToLowerInvariant());
        Assert.Equal(password, File.ReadAllText(Create(port: development.ApiPort).PasswordFile));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(repository)) Directory.Delete(repository, recursive: true);
    }
}
