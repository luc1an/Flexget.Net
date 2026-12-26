using FlexGet.AppHost;
using FlexGet.Development;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class AppHostEnvironmentTests : IDisposable
{
    private readonly string repository = Path.Combine(Path.GetTempPath(), "flexget-apphost-" + Guid.NewGuid().ToString("N"));
    private string AppHostDirectory => Path.Combine(repository, "tools", "FlexGet.AppHost");
    private DevelopmentEnvironment Create(params (string Key, string? Value)[] values) =>
        DevelopmentEnvironment.Create(AppHostDirectory, values.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void InstancesAreSeparateAndRestartPreservesIdentityMaterial()
    {
        var first = Create(("FLEXGET_ASPIRE_INSTANCE", "one"));
        var password = File.ReadAllText(first.PasswordFile);
        File.WriteAllText(first.ApiEnvironment["FLEXGET_AUTH_DB"], "persisted-test-marker");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(first.ApiEnvironment["FLEXGET_AUTH_DB"], UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var repeated = Create(("FLEXGET_ASPIRE_INSTANCE", "one"));
        var second = Create(("FLEXGET_ASPIRE_INSTANCE", "two"));
        Assert.Equal(password, File.ReadAllText(repeated.PasswordFile));
        Assert.Equal("persisted-test-marker", File.ReadAllText(repeated.ApiEnvironment["FLEXGET_AUTH_DB"]));
        Assert.NotEqual(first.Root, second.Root);
        Assert.All(new[] { "FLEXGET_AUTH_DB", "FLEXGET_EXECUTION_DB", "FLEXGET_STATE_DB", "FLEXGET_INSTALLATION_IDENTITY", "FLEXGET_DATA_PROTECTION_KEYS_DIR", "FLEXGET_CONFIG_PATH", "FLEXGET_LEGACY_DB" },
            key => Assert.StartsWith(first.Root + Path.DirectorySeparatorChar, first.ApiEnvironment[key]));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("C:/production")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("okay\n")]
    [InlineData("")]
    [InlineData("UPPER")]
    [InlineData("a/b")]
    public void UnsafeInstanceNamesAreRejected(string instance) =>
        Assert.Equal("development-instance-invalid", Assert.Throws<InvalidOperationException>(() => Create(("FLEXGET_ASPIRE_INSTANCE", instance))).Message);

    [Fact]
    public void InheritedExternalSettingsAreCleared()
    {
        var result = Create(("FLEXGET_TRANSMISSION_ENABLED", "true"), ("FLEXGET_TRANSMISSION_PASSWORD_FILE", "live-file"),
            ("FLEXGET_TMDB_READ_TOKEN", "secret"), ("SMTP_PASSWORD", "secret"), ("WEBHOOK_URL", "live-url"), ("DOTNET_RUNNING_IN_CONTAINER", "true"));
        Assert.Equal("false", result.ApiEnvironment["FLEXGET_TRANSMISSION_ENABLED"]);
        Assert.Equal("false", result.ApiEnvironment["DOTNET_RUNNING_IN_CONTAINER"]);
        Assert.Equal("", result.ApiEnvironment["FLEXGET_TRANSMISSION_PASSWORD_FILE"]);
        Assert.Equal("", result.ApiEnvironment["FLEXGET_TMDB_READ_TOKEN"]);
        Assert.Equal("", result.ApiEnvironment["SMTP_PASSWORD"]);
        Assert.Equal("", result.ApiEnvironment["WEBHOOK_URL"]);
        Assert.Equal("", result.ApiEnvironment["FLEXGET_SOURCE_UPLOAD_DIR"]);
        Assert.Contains("FLEXGET_TRANSMISSION_PASSWORD_FILE", result.ClearedEnvironment);
    }

    [Fact]
    public void ChangedTaskConfigurationIsNotUsed()
    {
        var first = Create();
        File.WriteAllText(first.ApiEnvironment["FLEXGET_CONFIG_PATH"], "tasks: {live: {transmission: true}}");
        Assert.Equal("development-yaml-changed", Assert.Throws<InvalidOperationException>(() => Create()).Message);
    }

    [Fact]
    public void UnownedStorageIsRejected()
    {
        var root = Path.Combine(repository, ".artifacts", "aspire-dev", "default");
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        DevelopmentStorage.CreatePrivateDirectory(root);
        File.WriteAllText(Path.Combine(root, "existing.txt"), "do not overwrite");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(root, "existing.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal("development-storage-unowned", Assert.Throws<InvalidOperationException>(() => Create()).Message);
    }

    [Fact]
    public void ViteDotenvIsRejectedIndependently()
    {
        Directory.CreateDirectory(Path.Combine(repository, "web"));
        File.WriteAllText(Path.Combine(repository, "web", ".env.local"), "FLEXGET_API_URL=live");
        Assert.Contains("web/.env.local", Assert.Throws<InvalidOperationException>(() => Create()).Message);
    }

    [Theory]
    [InlineData("FLEXGET_ASPIRE_API_PORT", "1")]
    [InlineData("FLEXGET_ASPIRE_WEB_PORT", "not-a-port")]
    [InlineData("Kestrel__Endpoints__Live__Url", "https://live")]
    [InlineData("Serilog__WriteTo__0__Name", "external")]
    public void UnsafeConfigurationIsRejected(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Create((key, value)));

    [Theory]
    [InlineData("Kestrel:Endpoints:Live:Url")]
    [InlineData("Kestrel__Endpoints__Live__Url")]
    [InlineData("ASPNETCORE_Kestrel__Endpoints__Live__Url")]
    [InlineData("Serilog:WriteTo:0:Name")]
    [InlineData("Serilog__WriteTo__0__Name")]
    [InlineData("DOTNET_Serilog__WriteTo__0__Name")]
    [InlineData("ASPNETCORE_CONTENTROOT")]
    [InlineData("DOTNET_CONTENTROOT")]
    [InlineData("contentRoot")]
    [InlineData("ASPNETCORE_WEBROOT")]
    [InlineData("ConnectionStrings:Production")]
    [InlineData("ConnectionStrings__Production")]
    [InlineData("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("CORECLR_ENABLE_PROFILING")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    [InlineData("ASPNETCORE_HTTP_PORTS")]
    [InlineData("ASPNETCORE_HTTPS_PORTS")]
    public void ConfigurationRepresentationsAndRedirectsFailClosed(string key)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Create((key, "sensitive-value")));
        Assert.Equal("development-inherited-setting-rejected: " + key, error.Message);
        Assert.DoesNotContain("sensitive-value", error.Message);
        Assert.False(Directory.Exists(Path.Combine(repository, ".artifacts")));
    }

    [Fact]
    public void OnlyAspiresKnownConsoleSettingsAreAcceptedByTheChild()
    {
        DevelopmentConfiguration.RejectInherited("LOGGING__CONSOLE__FORMATTERNAME", "json", allowAspireConsole: true);
        DevelopmentConfiguration.RejectInherited("LOGGING__CONSOLE__FORMATTERNAME", "simple", allowAspireConsole: true);
        DevelopmentConfiguration.RejectInherited("Logging:Console:FormatterOptions:IncludeScopes", "true", allowAspireConsole: true);
        Assert.Throws<InvalidOperationException>(() => DevelopmentConfiguration.RejectInherited("Logging:EventLog:LogName", "external", allowAspireConsole: true));
        Assert.Throws<InvalidOperationException>(() => DevelopmentConfiguration.RejectInherited("Logging:Console:FormatterName", "custom", allowAspireConsole: true));
        Assert.Throws<InvalidOperationException>(() => Create(("LOGGING__CONSOLE__FORMATTERNAME", "json")));
    }

    [Theory]
    [InlineData("data/auth.sqlite")]
    [InlineData("data/executions.sqlite")]
    [InlineData("data/executions.sqlite.owner.lock")]
    [InlineData("data/state.sqlite")]
    [InlineData("data/private-trackers.sqlite")]
    [InlineData("data/auth.sqlite-wal")]
    [InlineData("data/auth.sqlite-shm")]
    [InlineData("data/auth.sqlite-journal")]
    [InlineData("keys/key.xml")]
    [InlineData("sources/db-config.sqlite")]
    [InlineData("bootstrap-password.txt")]
    public void HardLinkedMutableFilesAreRejectedWithoutChangingTarget(string file)
    {
        var development = Create();
        var external = Path.Combine(repository, "external");
        DevelopmentStorage.CreatePrivateDirectory(external);
        var target = Path.Combine(external, "external-test-file");
        File.WriteAllText(target, "unchanged");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var link = Path.Combine(development.Root, file);
        File.Delete(link);
        if (OperatingSystem.IsWindows()) Assert.True(CreateHardLink(link, target, IntPtr.Zero));
        else Assert.Equal(0, Link(target, link));
        Assert.Equal("development-storage-hardlink-rejected", Assert.Throws<InvalidOperationException>(() => Create()).Message);
        Assert.Equal("unchanged", File.ReadAllText(target));
    }

    [Fact]
    public void DirectorySymbolicLinkIsRejected()
    {
        var development = Create();
        var path = Path.Combine(development.Root, "sources");
        Directory.Move(path, Path.Combine(development.Root, "original-sources"));
        if (OperatingSystem.IsWindows())
        {
            // Junction creation requires no symbolic-link privilege on Windows.
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                Arguments = $"/c mklink /J \"{path}\" \"{Path.Combine(development.Root, "original-sources")}\"",
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
            })!;
            process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(path, Path.Combine(development.Root, "original-sources"));
        try { Assert.Equal("development-storage-link-rejected", Assert.Throws<InvalidOperationException>(() => Create()).Message); }
        finally { Directory.Delete(path); }
    }

    [Fact]
    public void WindowsUnsafeDirectoryAndFilePermissionsAreRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        var development = Create();
        foreach (var path in new[] { development.Root, development.PasswordFile })
        {
            FileSystemSecurity original = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            FileSystemSecurity changed = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            changed.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
            SetSecurity(path, changed);
            try { Assert.Equal("development-storage-permissions-unsafe", Assert.Throws<InvalidOperationException>(() => Create()).Message); }
            finally { SetSecurity(path, original); }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetSecurity(string path, FileSystemSecurity security)
    {
        // Restore only the DACL; writing a SACL would require SeSecurityPrivilege.
        security.SetSecurityDescriptorBinaryForm(security.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        if (security is DirectorySecurity directory) new DirectoryInfo(path).SetAccessControl(directory);
        else new FileInfo(path).SetAccessControl((FileSecurity)security);
    }

    [Fact]
    public void LinuxPrivateModesAreCreatedAndUnsafeReusedModesAreRejected()
    {
        if (!OperatingSystem.IsLinux()) return;
        var development = Create();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(development.Root));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(development.PasswordFile));
        File.SetUnixFileMode(development.PasswordFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        try { Assert.Equal("development-storage-permissions-unsafe", Assert.Throws<InvalidOperationException>(() => Create()).Message); }
        finally { File.SetUnixFileMode(development.PasswordFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public void WindowsInaccessibleStorageFailsBeforeCredentialsAreUsed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var development = Create();
        var keys = new DirectoryInfo(Path.Combine(development.Root, "keys"));
        var original = keys.GetAccessControl();
        var changed = keys.GetAccessControl();
        changed.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
        keys.SetAccessControl(changed);
        try { Assert.Throws<UnauthorizedAccessException>(() => Create()); }
        finally { SetSecurity(keys.FullName, original); }
    }

    [Fact]
    public void ConcurrentInitializationFailsClearlyWithoutOverwritingState()
    {
        var development = Create();
        var password = File.ReadAllText(development.PasswordFile);
        using (new DevelopmentEnvironment.InitializationLease(development.Root))
        {
            Exception? error = null;
            var contender = new Thread(() => error = Record.Exception(() => Create()));
            contender.Start();
            Assert.True(contender.Join(TimeSpan.FromSeconds(10)));
            Assert.Equal("development-initialization-in-progress", Assert.IsType<InvalidOperationException>(error).Message);
        }
        Assert.Equal(password, File.ReadAllText(Create().PasswordFile));
    }

    [Fact]
    public void PartialInitializationCanResumeButTruncatedPasswordIsRejected()
    {
        var development = Create();
        File.Delete(development.PasswordFile);
        File.Delete(development.ApiEnvironment["FLEXGET_LEGACY_DB"]);
        var recovered = Create();
        Assert.True(File.Exists(recovered.ApiEnvironment["FLEXGET_LEGACY_DB"]));
        File.WriteAllText(recovered.PasswordFile, "Aspire9!");
        Assert.Equal("development-bootstrap-password-invalid", Assert.Throws<InvalidOperationException>(() => Create()).Message);
    }

    [Fact]
    public void MissingDirectoryIsCreatedButFileBlockingDirectoryFails()
    {
        var development = Create();
        Directory.Delete(Path.Combine(development.Root, "keys"));
        Assert.True(Directory.Exists(Path.Combine(Create().Root, "keys")));
        Directory.Delete(Path.Combine(development.Root, "keys"));
        File.WriteAllText(Path.Combine(development.Root, "keys"), "blocked");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(development.Root, "keys"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Throws<IOException>(() => Create());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string target, IntPtr security);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string target, string path);

    public void Dispose()
    {
        if (Directory.Exists(repository)) Directory.Delete(repository, true);
    }
}
