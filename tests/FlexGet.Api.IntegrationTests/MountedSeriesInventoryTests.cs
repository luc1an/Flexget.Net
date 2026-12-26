using System.Text.Json;
using FlexGet.Api.Simulation;
using FlexGet.Api.Configuration;
using FlexGet.TemplateCompiler;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Focused read-only inventory tests over temporary synthetic directories.</summary>
    public sealed class MountedSeriesInventoryTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "flexget-inventory-" + Guid.NewGuid().ToString("N"));

        public MountedSeriesInventoryTests() => Directory.CreateDirectory(root);

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static ConfigurationValue Expanded(bool recursive) =>
            ConfiguredTaskReader.Expand("tasks:\n  t1:\n    exists_series:\n      path: /configured/series\n" + (recursive ? "      recursive: true\n" : ""), "T1", default);

        private IConfiguration Settings(string mount) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_SERIES_MOUNTS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = mount })
            }).Build();

        private void Write(string relativePath, string name)
        {
            string folder = Path.Combine(root, relativePath);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), "fixture media contents are never read");
        }

        [Fact]
        public void NonRecursiveInventorySeesImmediateChildrenOnly()
        {
            Write("", "Show.S01E01.1080p.mkv");
            Write(Path.Combine("Show", "Season 01"), "Show.S01E02.1080p.mkv");
            var inventory = MountedSeriesInventory.Read(Expanded(false), Settings(root), default);
            Assert.NotNull(inventory);
            Assert.Equal(["Show", "Show.S01E01.1080p.mkv"], inventory!.Names.OrderBy(n => n, StringComparer.Ordinal));
        }

        [Fact]
        public void RecursiveInventorySeesNestedFilesAndDirectories()
        {
            Write(Path.Combine("Show", "Season 01"), "Show.S01E02.1080p.mkv");
            var inventory = MountedSeriesInventory.Read(Expanded(true), Settings(root), default);
            Assert.NotNull(inventory);
            Assert.Contains("Show.S01E02.1080p.mkv", inventory!.Names);
            Assert.Contains("Show", inventory.Names);
            Assert.Contains("Season 01", inventory.Names);
        }

        [Fact]
        public void RecursiveInventoryStopsAtTheDocumentedDepth()
        {
            // Depth one is the mount root itself, so a season folder holds its files at depth three.
            Write(Path.Combine("Show", "Season 01"), "Show.S01E01.1080p.mkv");
            Write(Path.Combine("Show", "Season 01", "Extras"), "Show.S01E02.1080p.mkv");
            var inventory = MountedSeriesInventory.Read(Expanded(true), Settings(root), default);
            Assert.NotNull(inventory);
            Assert.Contains("Show.S01E01.1080p.mkv", inventory!.Names);
            Assert.DoesNotContain("Show.S01E02.1080p.mkv", inventory.Names);
        }

        [Fact]
        public void EntryLimitFailsClosedInsteadOfReturningPartialEvidence()
        {
            Write("", "One.S01E01.1080p.mkv");
            Write("", "Two.S01E01.1080p.mkv");
            Write("", "Three.S01E01.1080p.mkv");
            Assert.Null(MountedSeriesInventory.Read(Expanded(true), Settings(root), default, InventoryLimits.Recursive with { MaximumEntries = 2 }));
        }

        [Fact]
        public void NameBudgetFailsClosedInsteadOfReturningPartialEvidence()
        {
            Write("", "Show.S01E01.1080p.mkv");
            Assert.Null(MountedSeriesInventory.Read(Expanded(true), Settings(root), default, InventoryLimits.Recursive with { MaximumNameBytes = 4 }));
        }

        [Fact]
        public void ScanTimeoutFailsClosedInsteadOfReturningPartialEvidence()
        {
            Write("", "Show.S01E01.1080p.mkv");
            Assert.Null(MountedSeriesInventory.Read(Expanded(true), Settings(root), default, InventoryLimits.Recursive with { Timeout = TimeSpan.Zero }));
        }

        [Fact]
        public void CancellationPropagatesInsteadOfReturningEvidence()
        {
            Write("", "Show.S01E01.1080p.mkv");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => MountedSeriesInventory.Read(Expanded(true), Settings(root), cancellation.Token));
        }

        [Fact]
        public void UnmappedMissingAndUnreadableRootsFailClosed()
        {
            Assert.Null(MountedSeriesInventory.Read(Expanded(true), Settings(Path.Combine(root, "missing")), default));
            Assert.Null(MountedSeriesInventory.Read(Expanded(false), new ConfigurationBuilder().Build(), default));
            // A file is not a readable directory root.
            string file = Path.Combine(root, "not-a-directory");
            File.WriteAllText(file, "fixture");
            Assert.Null(MountedSeriesInventory.Read(Expanded(true), Settings(file), default));
        }

        [Fact]
        public void SymlinkedDirectoriesAreNeverFollowed()
        {
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "Show.S01E01.1080p.mkv"), "fixture");
            string link = Path.Combine(root, "linked");
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (UnauthorizedAccessException) { return; }
            catch (IOException) { return; }
            catch (PlatformNotSupportedException) { return; }
            Assert.Null(MountedSeriesInventory.Read(Expanded(true), Settings(root), default));
        }

        [Fact]
        public void InventoryFingerprintChangesWithTheObservedNames()
        {
            Write("", "Show.S01E01.1080p.mkv");
            var first = MountedSeriesInventory.Read(Expanded(true), Settings(root), default);
            Assert.NotNull(first);
            var unchanged = MountedSeriesInventory.Read(Expanded(true), Settings(root), default);
            Assert.Equal(Convert.ToHexString(first!.Fingerprint), Convert.ToHexString(unchanged!.Fingerprint));
            Write("", "Show.S01E02.1080p.mkv");
            var changed = MountedSeriesInventory.Read(Expanded(true), Settings(root), default);
            Assert.NotEqual(Convert.ToHexString(first.Fingerprint), Convert.ToHexString(changed!.Fingerprint));
        }
    }
}
