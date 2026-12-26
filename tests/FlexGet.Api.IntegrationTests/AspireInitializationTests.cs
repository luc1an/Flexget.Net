using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using FlexGet.AppHost;
using FlexGet.Development;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class AspireInitializationTests : IDisposable
{
    private readonly string repository = Path.Combine(Path.GetTempPath(), "flexget-aspire-init-" + Guid.NewGuid().ToString("N"));
    private string AppHostDirectory => Path.Combine(repository, "tools", "FlexGet.AppHost");
    private string Root => Path.Combine(repository, ".artifacts", "aspire-dev", "default");
    private DevelopmentEnvironment Create() => DevelopmentEnvironment.Create(AppHostDirectory, new Dictionary<string, string?>());

    // Test-only subprocess checkpoints. No environment-triggered hooks exist in
    // the launcher. The process is killed while holding the real instance mutex.
    internal static int Run(string appHostDirectory, string stopAt)
    {
        try
        {
            DevelopmentEnvironment.Create(appHostDirectory, new Dictionary<string, string?>(), checkpoint =>
            {
                if (checkpoint != stopAt) return;
                Console.WriteLine("checkpoint:" + checkpoint);
                Console.Out.Flush();
                Console.ReadLine();
            });
            Console.WriteLine("initialized");
            return 0;
        }
        catch (Exception error) { Console.WriteLine("error:" + error.Message); return 1; }
    }

    private sealed class Child : IAsyncDisposable
    {
        internal Process Process { get; }
        internal Child(string appHostDirectory, string checkpoint)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(AspireInitializationTests).Assembly.Location);
            start.ArgumentList.Add("--aspire-initialize"); start.ArgumentList.Add(appHostDirectory); start.ArgumentList.Add(checkpoint);
            Process = Process.Start(start)!;
        }
        internal async Task<string?> Read() => await Process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        internal async Task Kill()
        {
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        public async ValueTask DisposeAsync() { await Kill(); Process.Dispose(); }
    }

    [Theory]
    [InlineData("before-claim")]
    [InlineData("before-temporary-file")]
    [InlineData("after-temporary-file")]
    [InlineData("before-marker-publication")]
    [InlineData("after-marker-publication")]
    public async Task ForcedTerminationAtEachPublicationBoundaryRecoversWithoutAdoptingForeignState(string checkpoint)
    {
        await using (var child = new Child(AppHostDirectory, checkpoint))
        {
            Assert.Equal("checkpoint:" + checkpoint, await child.Read());
            await child.Kill();
        }
        var recovered = Create();
        var password = File.ReadAllText(recovered.PasswordFile);
        Assert.Equal(DevelopmentSettings.Marker, File.ReadAllText(Path.Combine(Root, ".development-instance")));
        Assert.False(File.Exists(Path.Combine(Root, ".development-initializing-v1")));
        Assert.Empty(Directory.EnumerateFiles(Root, ".development-instance.pending-*"));
        Assert.Equal(password, File.ReadAllText(Create().PasswordFile));
        DevelopmentStorage.ValidateTree(Root);
    }

    [Fact]
    public async Task ConcurrentFreshProcessesCannotBothInitializeAndCrashReleasesOwnership()
    {
        await using var owner = new Child(AppHostDirectory, "before-temporary-file");
        Assert.Equal("checkpoint:before-temporary-file", await owner.Read());
        await using (var contender = new Child(AppHostDirectory, "none"))
        {
            Assert.Equal("error:development-initialization-in-progress", await contender.Read());
            await contender.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, contender.Process.ExitCode);
        }
        Assert.False(File.Exists(Path.Combine(Root, "bootstrap-password.txt")));
        await owner.Kill();
        await using var recovery = new Child(AppHostDirectory, "none");
        Assert.Equal("initialized", await recovery.Read());
        await recovery.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, recovery.Process.ExitCode);
        var password = File.ReadAllText(Path.Combine(Root, "bootstrap-password.txt"));
        Assert.Equal(password, File.ReadAllText(Create().PasswordFile));
    }

    [Fact]
    public async Task AnOwnedInterruptedDirectoryStillRejectsUnknownArtifactsWithoutDeletingAnything()
    {
        await using (var owner = new Child(AppHostDirectory, "before-marker-publication"))
        {
            Assert.Equal("checkpoint:before-marker-publication", await owner.Read());
            await owner.Kill();
        }
        var pending = Assert.Single(Directory.EnumerateFiles(Root, ".development-instance.pending-*"));
        var foreign = Path.Combine(Root, "arbitrary.txt");
        File.WriteAllText(foreign, "must remain");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(foreign, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal("development-initialization-artifacts-invalid", Assert.Throws<InvalidOperationException>(() => Create()).Message);
        Assert.Equal("must remain", File.ReadAllText(foreign));
        Assert.True(File.Exists(pending)); // Validate everything before cleaning.
        Assert.False(File.Exists(Path.Combine(Root, ".development-instance")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public async Task APartiallyFlushedRecognizedMarkerCanBeRecovered(int prefixLength)
    {
        await using (var owner = new Child(AppHostDirectory, "before-marker-publication"))
        {
            Assert.Equal("checkpoint:before-marker-publication", await owner.Read());
            await owner.Kill();
        }
        var pending = Assert.Single(Directory.EnumerateFiles(Root, ".development-instance.pending-*"));
        File.WriteAllText(pending, DevelopmentSettings.Marker[..prefixLength]);
        var recovered = Create();
        Assert.True(File.Exists(recovered.PasswordFile));
        Assert.False(File.Exists(pending));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidJournalOrPartialMarkerFailsClosed(bool corruptJournal)
    {
        await using (var owner = new Child(AppHostDirectory, "before-marker-publication"))
        {
            Assert.Equal("checkpoint:before-marker-publication", await owner.Read());
            await owner.Kill();
        }
        var path = corruptJournal ? Path.Combine(Root, ".development-initializing-v1") : Assert.Single(Directory.EnumerateFiles(Root, ".development-instance.pending-*"));
        File.WriteAllText(path, "not ours");
        Assert.Equal(corruptJournal ? "development-initialization-journal-invalid" : "development-initialization-artifacts-invalid",
            Assert.Throws<InvalidOperationException>(() => Create()).Message);
        Assert.Equal("not ours", File.ReadAllText(path));
    }

    [Fact]
    public void AnOrphanTemporaryFileWithoutAnOwnershipClaimIsNeverAdopted()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Root)!);
        DevelopmentStorage.CreatePrivateDirectory(Root);
        var pending = Path.Combine(Root, ".development-instance.pending-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(pending, DevelopmentSettings.Marker);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(pending, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal("development-storage-unowned", Assert.Throws<InvalidOperationException>(() => Create()).Message);
        Assert.True(File.Exists(pending));
    }

    [Fact]
    public async Task RecoveryDoesNotWeakenHardLinkChecksOnTheOwnershipJournal()
    {
        await using (var owner = new Child(AppHostDirectory, "before-marker-publication"))
        {
            Assert.Equal("checkpoint:before-marker-publication", await owner.Read());
            await owner.Kill();
        }
        var external = Path.Combine(repository, "external");
        DevelopmentStorage.CreatePrivateDirectory(external);
        var target = Path.Combine(external, "empty-journal-target");
        File.WriteAllText(target, "");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var journal = Path.Combine(Root, ".development-initializing-v1");
        File.Delete(journal);
        if (OperatingSystem.IsWindows()) Assert.True(CreateHardLink(journal, target, IntPtr.Zero));
        else Assert.Equal(0, Link(target, journal));
        Assert.Equal("development-storage-hardlink-rejected", Assert.Throws<InvalidOperationException>(() => Create()).Message);
        Assert.Equal(0, new FileInfo(target).Length);
    }

    [Fact]
    public void NewWindowsStorageHasTheCurrentOwnerAndAProtectedInheritableOwnerOnlyAcl()
    {
        if (!OperatingSystem.IsWindows()) return;
        var development = Create();
        var owner = WindowsIdentity.GetCurrent().User!;
        var security = new DirectoryInfo(development.Root).GetAccessControl();
        Assert.Equal(owner, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
        var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
        Assert.False(rule.IsInherited);
        Assert.Equal(owner, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
        var password = new FileInfo(development.PasswordFile).GetAccessControl();
        Assert.Equal(owner, password.GetOwner(typeof(SecurityIdentifier)));
        var inherited = Assert.Single(password.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
        Assert.True(inherited.IsInherited);
        Assert.Equal(owner, inherited.IdentityReference);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string target, IntPtr security);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string target, string path);

    public void Dispose() { if (Directory.Exists(repository)) Directory.Delete(repository, recursive: true); }
}
