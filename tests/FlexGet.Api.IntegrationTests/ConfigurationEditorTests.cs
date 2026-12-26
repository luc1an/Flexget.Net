using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using FlexGet.Api.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class ConfigurationEditorTests
{
    private const string Route = "/api/management/configuration";
    private const string Edited = "# credentials stay private\r\ntasks:\r\n  edited_task:  # keep this comment\r\n    rss: 'https://example.invalid/feed?key=EDITOR_SECRET'\r\n    seen: false\r\n";
    private static StringContent Yaml(string value) => new(value, Encoding.UTF8, "text/plain");
    private static async Task Csrf(HttpClient client)
    {
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        var response = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", response.GetProperty("token").GetString());
    }

    [Fact]
    public async Task ReadIsAdministratorOnlyNoStoreAndDiscoveryStillWithholdsRawValues()
    {
        await using var host = await Host.Start();
        using var anonymous = host.Factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsync(Route, Yaml(Edited))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(Route + "/validate", Yaml(Edited))).StatusCode);
        File.WriteAllText(host.Fixture.YamlPath, Edited);
        using var read = await host.Client.GetAsync(Route);
        Assert.True(read.Headers.CacheControl?.NoStore);
        Assert.Equal(Edited, (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("yaml").GetString());
        Assert.DoesNotContain("EDITOR_SECRET", await host.Client.GetStringAsync("/api/tasks"));
        Assert.DoesNotContain("EDITOR_SECRET", await host.Client.GetStringAsync("/api/tasks/edited_task"));
        Assert.Equal(HttpStatusCode.NotImplemented, (await host.Client.GetAsync("/api/tasks?include_config=true")).StatusCode);
    }

    [Theory]
    [InlineData("/api/management/configuration")]
    [InlineData("/API/Management/Configuration/")]
    public async Task MutatingEndpointsRequireHeaderCsrf(string route)
    {
        await using var host = await Host.Start();
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsync(route, Yaml(Edited))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsync(route.TrimEnd('/') + "/validate", Yaml(Edited))).StatusCode);
        Assert.Equal("mounted", host.Sources.ActiveSource);
    }

    [Fact]
    public async Task ValidationHasNoStorageStateOrNetworkSideEffectsAndMarksCompatibilityLimits()
    {
        await using var host = await Host.Start(); await Csrf(host.Client);
        var before = Directory.GetFileSystemEntries(Path.Combine(host.Fixture.DirectoryPath, "imports"));
        var yaml = "variables: {secret: 'VARIABLE_SECRET'}\ntasks: {edited: {rss: '{? secret ?}', custom_plugin: true}}\n";
        using var response = await host.Client.PostAsync(Route + "/validate", Yaml(yaml));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var report = await response.Content.ReadAsStringAsync();
        Assert.Contains("variables-unresolved", report); Assert.Contains("unsupported-functionality", report);
        Assert.DoesNotContain("VARIABLE_SECRET", report);
        Assert.Equal(before, Directory.GetFileSystemEntries(Path.Combine(host.Fixture.DirectoryPath, "imports")));
        Assert.Equal("mounted", host.Sources.ActiveSource);
        Assert.Equal(new[] { "fixture_task" }, await host.Client.GetFromJsonAsync<string[]>("/api/tasks"));
    }

    [Fact]
    public async Task SavePreservesFormattingActiveSqliteMountedFilesAndRestart()
    {
        using var fixture = new ApiFixture();
        var mountedYaml = File.ReadAllBytes(fixture.YamlPath); var mountedDb = File.ReadAllBytes(fixture.DatabasePath);
        await using (var host = await Host.Start(fixture))
        {
            await Csrf(host.Client);
            Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsync(Route, Yaml("\uFEFF" + Edited))).StatusCode);
            Assert.Equal(new[] { "edited_task" }, await host.Client.GetFromJsonAsync<string[]>("/api/tasks"));
            Assert.Equal("\uFEFF" + Edited, (await host.Client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("yaml").GetString());
            using (var lease = host.Sources.Acquire()) Assert.Equal(mountedDb, File.ReadAllBytes(lease.DatabasePath!));
            // A second edit must preserve the currently active snapshot, not reread the mount.
            File.WriteAllBytes(fixture.DatabasePath, new byte[100]);
            Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsync(Route, Yaml(Edited.Replace("edited_task", "second_task")))).StatusCode);
            using (var lease = host.Sources.Acquire()) Assert.Equal(mountedDb, File.ReadAllBytes(lease.DatabasePath!));
            File.WriteAllBytes(fixture.DatabasePath, mountedDb);
            Assert.Single(Directory.GetDirectories(Path.Combine(fixture.DirectoryPath, "imports")));
            var response = await host.Client.GetStringAsync("/api/management/status");
            Assert.Contains("requiresStandingAuthorization", response);
            Assert.Contains("\"executionEnabled\":false", response);
        }
        await using (var restarted = await Host.Start(fixture))
        {
            Assert.Equal(new[] { "second_task" }, await restarted.Client.GetFromJsonAsync<string[]>("/api/tasks"));
            using var lease = restarted.Sources.Acquire(); Assert.Equal(mountedDb, File.ReadAllBytes(lease.DatabasePath!));
        }
        Assert.Equal(mountedYaml, File.ReadAllBytes(fixture.YamlPath)); Assert.Equal(mountedDb, File.ReadAllBytes(fixture.DatabasePath));
    }

    [Theory]
    [InlineData("tasks:\n  edited: [SYNTAX_SECRET\n", "yaml-syntax")]
    [InlineData("tasks: [STRUCTURE_SECRET]", "configuration-structure")]
    [InlineData("tasks: {same: {}, same: {}}", "yaml-syntax")]
    [InlineData("tasks: {bad: {template: absent}}", "task-template-invalid")]
    [InlineData("tasks: &loop {bad: *loop}", "configuration-structure")]
    [InlineData("tasks: {bad: {rss: !unsafe TAG_SECRET}}", "configuration-structure")]
    public async Task InvalidSubmissionHasSafeErrorsAndDoesNotActivate(string yaml, string code)
    {
        await using var host = await Host.Start(); await Csrf(host.Client);
        foreach (bool save in new[] { false, true })
        {
            using var response = save ? await host.Client.PutAsync(Route, Yaml(yaml)) : await host.Client.PostAsync(Route + "/validate", Yaml(yaml));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(); Assert.Contains(code, body);
            Assert.DoesNotContain("SECRET", body); Assert.DoesNotContain(host.Fixture.DirectoryPath, body);
            if (code == "yaml-syntax")
            {
                var error = JsonDocument.Parse(body).RootElement.GetProperty("errors")[0];
                Assert.True(error.GetProperty("line").GetInt64() >= 1); Assert.True(error.GetProperty("column").GetInt64() >= 1);
            }
        }
        Assert.Equal("mounted", host.Sources.ActiveSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SizeIsBoundedForKnownAndUnknownLengthBodies(bool unknownLength)
    {
        await using var host = await Host.Start(); await Csrf(host.Client);
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            using var content = unknownLength ? (HttpContent)new StreamContent(new NonSeekable(Encoding.UTF8.GetBytes(new string('x', 1048577)))) : Yaml(new string('é', 524289));
            content.Headers.ContentType = new("text/plain");
            using var request = new HttpRequestMessage(method, method == HttpMethod.Put ? Route : Route + "/validate") { Content = content };
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await host.Client.SendAsync(request)).StatusCode);
        }
        Assert.Equal("mounted", host.Sources.ActiveSource);
    }

    [Fact]
    public async Task InvalidEncodingAndWrongMediaTypesAreRejected()
    {
        await using var host = await Host.Start(); await Csrf(host.Client);
        using var content = new ByteArrayContent([0xff, 0xfe, 0x80]); content.Headers.ContentType = new("text/plain");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Client.PutAsync(Route, content)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await host.Client.PutAsJsonAsync(Route, new { yaml = Edited })).StatusCode);
    }

    [Fact]
    public async Task HostModeAllowsReadAndValidationButNeverWritesTheMount()
    {
        await using var host = await Host.Start(uploads: false); await Csrf(host.Client);
        Assert.False((await host.Client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("saveEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PostAsync(Route + "/validate", Yaml(Edited))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.PutAsync(Route, Yaml(Edited))).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrOversizedActiveTextHasASafeReadFailure(bool oversized)
    {
        await using var host = await Host.Start();
        if (oversized) File.WriteAllText(host.Fixture.YamlPath, new string('x', 1048577));
        else File.Delete(host.Fixture.YamlPath);
        using var response = await host.Client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(host.Fixture.DirectoryPath, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task FailedPointerPublicationPreservesPreviousConfigurationOnDiskAndInMemory()
    {
        await using var host = await Host.Start(); await Csrf(host.Client);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsync(Route, Yaml(Edited))).StatusCode);
        var pointer = Path.Combine(host.Fixture.DirectoryPath, "imports", "active");
        var before = File.ReadAllBytes(pointer);
        // A directory at the fixed staging-pointer name prevents publication on
        // every platform, after candidate validation has succeeded.
        var blockedPointer = Path.Combine(host.Fixture.DirectoryPath, "imports", "next");
        Directory.CreateDirectory(blockedPointer);
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.PutAsync(Route, Yaml("tasks: {replacement: {seen: false}}"))).StatusCode);
        }
        finally { Directory.Delete(blockedPointer); }
        Assert.Equal(before, File.ReadAllBytes(pointer));
        Assert.Equal(new[] { "edited_task" }, await host.Client.GetFromJsonAsync<string[]>("/api/tasks"));
        Assert.Equal(Edited, host.Sources.ReadRawConfiguration());
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsync(Route, Yaml("tasks: {recovered: {seen: false}}"))).StatusCode);
    }

    [Fact]
    public async Task UploadReceptionRejectsSaveAndSecondSaveBeforeReadingTheirBodies()
    {
        await using var host = await Host.Start(); await Csrf(host.Client);
        using (host.Sources.TryReceive())
        {
            Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsync(Route, Yaml(Edited))).StatusCode);
            using var pair = Pair(host.Fixture);
            Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsync("/api/management/sources", pair)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsync(Route, Yaml(Edited))).StatusCode);
    }

    [Fact]
    public async Task SaveWaitsForExistingReadLeaseAndCompetingMutationsAreRejected()
    {
        using var fixture = new ApiFixture();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true", ["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(fixture.DirectoryPath, "imports"),
            ["FLEXGET_CONFIG_PATH"] = fixture.YamlPath, ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath
        }).Build();
        var sources = fixture.ManagedSources(settings);
        Task<int?> saving;
        Task<int?> competing;
        using (var lease = sources.Acquire())
        {
            saving = Task.Run(() => sources.SaveConfiguration(Edited, default));
            Assert.True(SpinWait.SpinUntil(() => Directory.GetDirectories(Path.Combine(fixture.DirectoryPath, "imports")).Length > 0, 5000));
            Assert.Null(sources.SaveConfiguration(Edited, default));
            using var yaml = new MemoryStream(Encoding.UTF8.GetBytes("tasks: {}")); using var db = File.OpenRead(fixture.DatabasePath);
            competing = sources.Import(new FormFile(yaml, 0, yaml.Length, "configuration", "config"), new FormFile(db, 0, db.Length, "database", "db"), default);
            Assert.True(competing.IsCompletedSuccessfully);
            Assert.False(saving.IsCompleted);
            Assert.Equal(fixture.YamlPath, lease.ConfigurationPath);
        }
        Assert.Null(await competing);
        Assert.Equal(1, await saving); Assert.Equal(Edited, sources.ReadRawConfiguration());
    }

    [Fact]
    public async Task CancellationWhileActivationWaitsLeavesThePersistedConfigurationUnchanged()
    {
        using var fixture = new ApiFixture();
        var root = Path.Combine(fixture.DirectoryPath, "imports");
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true", ["FLEXGET_SOURCE_UPLOAD_DIR"] = root,
            ["FLEXGET_CONFIG_PATH"] = fixture.YamlPath, ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath
        }).Build();
        var sources = fixture.ManagedSources(settings);
        Assert.Equal(1, sources.SaveConfiguration(Edited, default));
        var pointer = File.ReadAllBytes(Path.Combine(root, "active"));
        byte[] database;
        using (var held = sources.Acquire()) database = File.ReadAllBytes(held.DatabasePath!);
        using var cancellation = new CancellationTokenSource();
        Task<int?> saving;
        // Inspect the actual lock queue so cancellation cannot accidentally occur
        // during validation/copying instead of the activation wait under test.
        var gate = (ReaderWriterLockSlim)typeof(ImportedSources).GetField("gate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(sources)!;
        using (var held = sources.Acquire())
        {
            saving = Task.Run(() => sources.SaveConfiguration("tasks: {cancelled: {seen: false}}", cancellation.Token));
            try
            {
                Assert.True(SpinWait.SpinUntil(() => gate.WaitingWriteCount > 0, TimeSpan.FromSeconds(10)));
                cancellation.Cancel();
                Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(5)),
                    "Cancellation must release the save without waiting for the reader.");
                Assert.Equal(pointer, File.ReadAllBytes(Path.Combine(root, "active")));
            }
            finally { cancellation.Cancel(); }
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await saving);
        Assert.Single(Directory.GetDirectories(root)); // Cancelled staging was removed.
        Assert.False(File.Exists(Path.Combine(root, "next")));
        Assert.Equal(Edited, sources.ReadRawConfiguration());
        var reopened = fixture.ManagedSources(settings);
        Assert.Equal(Edited, reopened.ReadRawConfiguration());
        using (var held = reopened.Acquire()) Assert.Equal(database, File.ReadAllBytes(held.DatabasePath!));
        // Cancellation released the mutation lock; the store remains writable.
        Assert.Equal(1, sources.SaveConfiguration(Edited, default));
    }

    [Fact]
    public void WindowsManagedStorageDoesNotInheritTheParentsPublicReadAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ApiFixture();
        var parent = new DirectoryInfo(fixture.DirectoryPath);
        var parentSecurity = parent.GetAccessControl();
        parentSecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        parent.SetAccessControl(parentSecurity);
        var root = Path.Combine(fixture.DirectoryPath, "imports");
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true", ["FLEXGET_SOURCE_UPLOAD_DIR"] = root,
            ["FLEXGET_CONFIG_PATH"] = fixture.YamlPath, ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath
        }).Build();
        var sources = fixture.ManagedSources(settings);
        Assert.Equal(1, sources.SaveConfiguration(Edited, default));
        var owner = WindowsIdentity.GetCurrent().User!;
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root))
        {
            bool directory = Directory.Exists(path);
            FileSystemSecurity security = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            Assert.Equal(owner, security.GetOwner(typeof(SecurityIdentifier)));
            Assert.NotNull(new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl);
            if (directory) Assert.True(security.AreAccessRulesProtected);
            var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(owner, rule.IdentityReference);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
            if (directory) Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
            else Assert.True(rule.IsInherited);
        }
        Assert.Equal(Edited, fixture.ManagedSources(settings).ReadRawConfiguration());
    }

    [Theory]
    [InlineData("root")]
    [InlineData("generation")]
    [InlineData("yaml")]
    public void WindowsExistingUnsafeManagedStorageIsRejectedWithoutChangingPermissions(string target)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ApiFixture();
        var root = Path.Combine(fixture.DirectoryPath, "imports");
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true", ["FLEXGET_SOURCE_UPLOAD_DIR"] = root,
            ["FLEXGET_CONFIG_PATH"] = fixture.YamlPath, ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath
        }).Build();
        var sources = fixture.ManagedSources(settings);
        Assert.Equal(1, sources.SaveConfiguration(Edited, default));
        var generation = Assert.Single(Directory.GetDirectories(root));
        var path = target == "root" ? root : target == "generation" ? generation : Path.Combine(generation, "config.yml");
        bool directory = Directory.Exists(path);
        FileSystemSecurity security = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        if (security is DirectorySecurity directorySecurity) new DirectoryInfo(path).SetAccessControl(directorySecurity);
        else new FileInfo(path).SetAccessControl((FileSecurity)security);
        // Windows normalizes inheritance flags when persisting the DACL.
        FileSystemSecurity persisted = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        var unsafeAcl = persisted.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var pointer = File.ReadAllBytes(Path.Combine(root, "active"));
        Assert.ThrowsAny<InvalidOperationException>(() => fixture.ManagedSources(settings));
        Assert.Throws<IOException>(() => sources.SaveConfiguration(Edited, default));
        FileSystemSecurity unchanged = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        Assert.Equal(unsafeAcl, unchanged.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Equal(pointer, File.ReadAllBytes(Path.Combine(root, "active")));
        Assert.Equal(Edited, File.ReadAllText(Path.Combine(generation, "config.yml")));
    }

    private static MultipartFormDataContent Pair(ApiFixture fixture)
    {
        var pair = new MultipartFormDataContent(); pair.Add(Yaml(Edited), "configuration", "config.yml");
        pair.Add(new ByteArrayContent(File.ReadAllBytes(fixture.DatabasePath)), "database", "db.sqlite"); pair.Add(new StringContent("true"), "sanitized"); return pair;
    }

    private sealed class NonSeekable(byte[] bytes) : MemoryStream(bytes)
    { public override bool CanSeek => false; }

    private sealed class Host : IAsyncDisposable
    {
        internal ApiFixture Fixture = null!;
        internal ApiFactory Factory = null!;
        internal HttpClient Client = null!;
        internal ImportedSources Sources => Factory.Services.GetRequiredService<ImportedSources>();
        private bool ownsFixture;
        internal static async Task<Host> Start(ApiFixture? fixture = null, bool uploads = true)
        {
            var host = new Host { Fixture = fixture ?? new ApiFixture(), ownsFixture = fixture is null };
            host.Factory = new ApiFactory(host.Fixture, ApiFixture.Password, uploads);
            host.Client = await SeriesEndpointTests.Login(host.Factory);
            // Login helper has a CSRF header; tests explicitly opt in again.
            host.Client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            return host;
        }
        public async ValueTask DisposeAsync()
        {
            Client.Dispose(); await Factory.DisposeAsync();
            var deadline = Stopwatch.StartNew(); var path = Path.Combine(Fixture.DirectoryPath, "executions.sqlite.owner.lock");
            while (File.Exists(path))
            {
                try { using var lease = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
                catch (IOException) when (deadline.Elapsed < TimeSpan.FromSeconds(3)) { await Task.Delay(20); }
            }
            if (ownsFixture) Fixture.Dispose();
        }
    }
}
