using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

[Collection(ChildApiProcessCollection.Name)]
public sealed class SourceStorageProtectionTests
{
    private const string Yaml = "tasks: {protected_task: {seen: false}}";
    private sealed class Install : IDisposable
    {
        internal readonly ApiFixture Fixture;
        internal Install() : this(new ApiFixture()) { }
        internal Install(ApiFixture fixture) => Fixture = fixture;
        internal string Root => Path.Combine(Fixture.DirectoryPath, "imports");
        internal string Pointer => Path.Combine(Root, "active");
        internal string Marker => Path.Combine(Root, ".flexget-sources");
        internal IConfiguration Settings => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FLEXGET_AUTH_DB"] = Path.Combine(Fixture.DirectoryPath, "auth.sqlite"),
            [InstallationStorage.Setting] = Fixture.IdentityPath,
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true", ["FLEXGET_SOURCE_UPLOAD_DIR"] = Root,
            ["FLEXGET_CONFIG_PATH"] = Fixture.YamlPath, ["FLEXGET_LEGACY_DB"] = Fixture.DatabasePath
        }).Build();
        internal void Provision() => Fixture.Provision();
        internal ImportedSources Sources() => new(Settings, Fixture.SourceIdentity);
        internal InstallationIdentity Adopt(string? generation = null) => InstallationStorage.Adopt(Settings, Fixture.DirectoryPath, generation);
        internal string Id => File.ReadAllText(Pointer);
        internal string Generation => Path.Combine(Root, Id);
        internal void Save(bool configurationOnly = false) => Assert.Equal(1, Sources().SaveConfiguration(Yaml, default, configurationOnly));
        internal void Refused(string code)
        {
            var before = Files(Fixture.DirectoryPath);
            using var host = new ApiFactory(Fixture, ApiFixture.Password, uploads: true, provision: false);
            var error = Record.Exception(() => host.Services);
            while (error is not null && error is not SourceStorageException) error = error.InnerException;
            Assert.Equal(code, Assert.IsType<SourceStorageException>(error).Code);
            Assert.Equal(before, Files(Fixture.DirectoryPath));
        }
        internal void Starts(string expected)
        {
            using var host = new ApiFactory(Fixture, ApiFixture.Password, uploads: true, provision: false);
            Assert.Equal(expected, host.Services.GetRequiredService<ImportedSources>().ActiveSource);
            host.Dispose(); SqliteConnection.ClearAllPools();
        }
        public void Dispose() => Fixture.Dispose();
    }

    private static string[] Files(string root) => !Directory.Exists(root) ? [] : Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(root, p) + "|" +
            (Directory.Exists(p) ? "directory" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))))).ToArray();

    private static string CopyGeneration(string root, string source)
    {
        var target = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) new DirectoryInfo(target).Create(new DirectoryInfo(source).GetAccessControl());
        else Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        return Path.GetFileName(target);
    }

    [Fact]
    public void FreshProvisioningAssociatesAnUnusedRootAndStartupDoesNotInitializeIt()
    {
        using var i = new Install(); i.Provision();
        var identity = File.ReadAllBytes(i.Fixture.IdentityPath);
        Assert.Equal("FlexGet.NET copied sources v2\n" + i.Fixture.SourceIdentity.InstallationId + "\nunused\n", File.ReadAllText(i.Marker));
        Assert.Empty(Directory.GetDirectories(i.Root)); Assert.Equal("mounted", i.Sources().ActiveSource);
        i.Starts("mounted"); Assert.Equal(identity, File.ReadAllBytes(i.Fixture.IdentityPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidPairAndConfigurationOnlyGenerationsStartAndRestore(bool configurationOnly)
    {
        using var i = new Install(); i.Provision();
        var sources = i.Sources();
        if (configurationOnly) Assert.Equal(1, sources.SaveConfiguration(Yaml, default, true));
        else
        {
            using var yaml = new MemoryStream(Encoding.UTF8.GetBytes(Yaml)); using var db = File.OpenRead(i.Fixture.DatabasePath);
            Assert.Equal(1, await sources.Import(new FormFile(yaml, 0, yaml.Length, "configuration", "ignored"), new FormFile(db, 0, db.Length, "database", "ignored"), default));
        }
        var bytes = Files(i.Root); i.Starts("uploaded"); Assert.Equal(bytes, Files(i.Root));
        Assert.Equal(configurationOnly, File.Exists(Path.Combine(i.Generation, "configuration-only")));
        // A stopped coordinated copy of the complete source root, including its association.
        var backup = i.Root + ".backup";
        if (OperatingSystem.IsWindows()) new DirectoryInfo(backup).Create(new DirectoryInfo(i.Root).GetAccessControl());
        else Directory.CreateDirectory(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var file in Directory.EnumerateFiles(i.Root)) File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));
        var copied = CopyGeneration(backup, i.Generation); Directory.Move(Path.Combine(backup, copied), Path.Combine(backup, i.Id));
        Directory.Move(i.Root, i.Root + ".lost"); Directory.Move(backup, i.Root);
        i.Starts("uploaded"); Assert.Equal(bytes, Files(i.Root));
    }

    [Theory]
    [InlineData("missing-pointer", "source-pointer-missing")]
    [InlineData("multiple-generations", "source-pointer-missing")]
    [InlineData("all-activation-evidence-missing", "source-pointer-missing")]
    [InlineData("malformed-pointer", "source-pointer-invalid")]
    [InlineData("missing-generation", "source-generation-missing")]
    [InlineData("invalid-generation", "source-generation-invalid")]
    [InlineData("missing-database", "source-generation-invalid")]
    [InlineData("missing-root", "source-root-missing")]
    [InlineData("empty-replacement", "source-association-missing")]
    [InlineData("missing-association", "source-association-missing")]
    [InlineData("malformed-association", "source-association-invalid")]
    [InlineData("legacy-association", "source-association-upgrade-required")]
    [InlineData("foreign-association", "source-installation-mismatch")]
    public void RefusedStartupPreservesAllRecoverableBytes(string change, string code)
    {
        using var i = new Install(); i.Provision(); i.Save();
        switch (change)
        {
            case "multiple-generations": CopyGeneration(i.Root, i.Generation); File.Delete(i.Pointer); break;
            case "missing-pointer": File.Delete(i.Pointer); break;
            case "all-activation-evidence-missing":
                Directory.Move(i.Generation, Path.Combine(i.Fixture.DirectoryPath, "generation.saved")); File.Delete(i.Pointer); break;
            case "malformed-pointer": File.WriteAllText(i.Pointer, "../private"); break;
            case "missing-generation": File.WriteAllText(i.Pointer, new string('a', 32)); break;
            case "invalid-generation": File.WriteAllText(Path.Combine(i.Generation, "config.yml"), "tasks: [invalid"); break;
            case "missing-database": File.Delete(Path.Combine(i.Generation, "db-config.sqlite")); break;
            case "missing-root": Directory.Move(i.Root, i.Root + ".saved"); break;
            case "empty-replacement":
                Directory.Move(i.Root, i.Root + ".saved");
                if (OperatingSystem.IsWindows()) new DirectoryInfo(i.Root).Create(new DirectoryInfo(i.Root + ".saved").GetAccessControl());
                else Directory.CreateDirectory(i.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                break;
            case "missing-association": File.Delete(i.Marker); break;
            case "malformed-association": File.WriteAllText(i.Marker, "malformed"); break;
            case "legacy-association": File.WriteAllText(i.Marker, "FlexGet.NET copied sources v1"); break;
            case "foreign-association":
                using (var other = new Install()) { other.Provision(); File.WriteAllText(i.Marker, File.ReadAllText(other.Marker)); }
                break;
        }
        i.Refused(code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitUpgradeKeepsIdentityPointersAndGenerationContents(bool configurationOnly)
    {
        using var i = new Install(); i.Provision(); i.Save(configurationOnly);
        var identity = File.ReadAllBytes(i.Fixture.IdentityPath); var identityTime = File.GetLastWriteTimeUtc(i.Fixture.IdentityPath);
        var pointer = File.ReadAllBytes(i.Pointer); var generation = Files(i.Generation);
        File.WriteAllText(i.Marker, "FlexGet.NET copied sources v1"); i.Refused("source-association-upgrade-required");
        i.Adopt();
        Assert.Equal(identity, File.ReadAllBytes(i.Fixture.IdentityPath)); Assert.Equal(identityTime, File.GetLastWriteTimeUtc(i.Fixture.IdentityPath));
        Assert.Equal(pointer, File.ReadAllBytes(i.Pointer)); Assert.Equal(generation, Files(i.Generation));
        i.Starts("uploaded");
    }

    [Fact]
    public void AdoptionNeverGuessesButExplicitValidatedRecoveryRestoresOnlyThePointer()
    {
        using var i = new Install(); i.Provision(); i.Save(true);
        var selected = i.Id; CopyGeneration(i.Root, i.Generation); File.Delete(i.Pointer);
        var before = Files(i.Root); var identity = File.ReadAllBytes(i.Fixture.IdentityPath);
        Assert.Equal("source-pointer-missing", Assert.Throws<SourceStorageException>(() => i.Adopt()).Code);
        Assert.Equal(before, Files(i.Root));
        Assert.Equal("source-generation-missing", Assert.Throws<SourceStorageException>(() => i.Adopt(new string('f', 32))).Code);
        Assert.Equal(before, Files(i.Root));
        i.Adopt(selected); Assert.Equal(selected, i.Id); Assert.Equal(identity, File.ReadAllBytes(i.Fixture.IdentityPath));
        Assert.Equal(before, Files(i.Root).Where(s => !s.StartsWith("active|", StringComparison.Ordinal)).ToArray());
        Assert.Equal(2, Directory.GetDirectories(i.Root).Length); // Recovery itself cleans nothing.
        i.Starts("uploaded"); Assert.Single(Directory.GetDirectories(i.Root));
    }

    [Fact]
    public void AmbiguousLegacyAdoptionAndForeignAssociationPreserveEvidence()
    {
        using var i = new Install(); i.Provision(); i.Save(); File.WriteAllText(i.Marker, "FlexGet.NET copied sources v1"); File.Delete(i.Pointer);
        var before = Files(i.Root); Assert.Throws<SourceStorageException>(() => i.Adopt()); Assert.Equal(before, Files(i.Root));
        using var other = new Install(); other.Provision(); File.WriteAllText(i.Marker, File.ReadAllText(other.Marker));
        before = Files(i.Root); Assert.Equal("source-installation-mismatch", Assert.Throws<SourceStorageException>(() => i.Adopt()).Code); Assert.Equal(before, Files(i.Root));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("malformed")]
    [InlineData("invalid-generation")]
    [InlineData("association")]
    public void CleanupRequiresTheDurableVerifiedPointerNotOnlyMemory(string damage)
    {
        using var i = new Install(); i.Provision(); i.Save(true); var sources = i.Sources();
        var obsolete = CopyGeneration(i.Root, i.Generation);
        switch (damage)
        {
            case "missing": File.Delete(i.Pointer); break;
            case "changed": File.WriteAllText(i.Pointer, obsolete); break;
            case "malformed": File.WriteAllText(i.Pointer, "bad"); break;
            case "invalid-generation": File.Delete(Path.Combine(i.Generation, "configuration-only")); break;
            case "association": File.Delete(i.Marker); break;
        }
        var before = Files(i.Root);
        typeof(ImportedSources).GetMethod("Cleanup", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(sources, null);
        Assert.Equal(before, Files(i.Root));
    }

    [Theory]
    [InlineData(false, "staged")]
    [InlineData(false, "fenced")]
    [InlineData(false, "pointer-staged")]
    [InlineData(true, "staged")]
    [InlineData(true, "fenced")]
    [InlineData(true, "pointer-staged")]
    public void CancellationAtEachPublicationBoundaryPreservesTheCommittedGeneration(bool replacement, string point)
    {
        using var i = new Install(); i.Provision(); if (replacement) i.Save(true);
        var before = Files(i.Root); var sources = i.Sources(); using var cancellation = new CancellationTokenSource();
        sources.Observe = at => { if (at == point) cancellation.Cancel(); };
        Assert.ThrowsAny<OperationCanceledException>(() => sources.SaveConfiguration(Yaml, cancellation.Token, true));
        Assert.Equal(before, Files(i.Root)); i.Starts(replacement ? "uploaded" : "mounted");
    }

    internal static int Crash(string directory, string ignored, string point)
    {
        var i = new Install(new ApiFixture(directory)); var sources = i.Sources();
        sources.Observe = at => { if (at == point) { Console.WriteLine("reached"); Console.Out.Flush(); Thread.Sleep(Timeout.Infinite); } };
        sources.SaveConfiguration("tasks: {interrupted: {seen: false}}", default, true); return 2;
    }

    [Theory]
    [InlineData(false, "staged")]
    [InlineData(false, "pointer-staged")]
    [InlineData(false, "activation-marked")]
    [InlineData(true, "staged")]
    [InlineData(true, "pointer-staged")]
    public async Task KilledUploadsPreserveRecoverableFirstAndReplacementGenerations(bool replacement, string point)
    {
        using var i = new Install(); i.Provision(); if (replacement) i.Save(true);
        var committed = replacement ? Files(i.Generation) : null;
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(SourceStorageProtectionTests).Assembly.Location, "--source-crash", i.Fixture.DirectoryPath, "unused", point }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        try { Assert.Equal("reached", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))); }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
        if (replacement)
        {
            Assert.Equal(committed, Files(i.Generation)); i.Starts("uploaded"); Assert.Single(Directory.GetDirectories(i.Root));
        }
        else
        {
            Assert.NotEmpty(Directory.GetDirectories(i.Root)); i.Refused("source-pointer-missing");
        }
    }

    [Fact]
    public void MountedOnlyModeRemainsDeliberatelyDisabled()
    {
        using var i = new Install(); i.Provision(); Directory.Move(i.Root, i.Root + ".saved");
        var settings = i.Settings; settings["DOTNET_RUNNING_IN_CONTAINER"] = "false";
        var sources = new ImportedSources(settings); Assert.False(sources.Enabled); Assert.Equal("mounted", sources.ActiveSource);
        using var host = i.Fixture.CreateFactory(provision: false);
        Assert.False(host.Services.GetRequiredService<ImportedSources>().Enabled);
    }
}
