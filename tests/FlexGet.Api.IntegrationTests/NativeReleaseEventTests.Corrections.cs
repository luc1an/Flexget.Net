using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Scheduling;
using FlexGet.TemplateCompiler;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// One epoch per freeze marker (§45.4), manual additions beside protection (§45.5), the
    /// tasks whose schedules are checked (§45.6) and where filesystem evidence came from (§45.3).
    /// </summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static int Sends(Harness h) => h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal));

        // ---------- Epochs ----------

        // ---------- Schema ----------

        // ---------- Manual additions ----------

        // ---------- Configuration changed during protection ----------

        // ---------- Schedule scope ----------

        // ---------- Filesystem evidence ----------

        private static ConfigurationValue ExistsSeries() => ConfiguredTaskReader.Expand(
            "tasks:\n  t1:\n    exists_series:\n      path: /configured/series\n      recursive: true\n", "T1", default)!;

        [Theory]
        [InlineData("empty", FilesystemProvenance.VerifiedEmpty)]
        [InlineData("episodes", FilesystemProvenance.VerifiedInventory)]
        [InlineData("no-mounts", FilesystemProvenance.MissingMount)]
        [InlineData("missing-directory", FilesystemProvenance.MissingMount)]
        [InlineData("link", FilesystemProvenance.Unreadable)]
        [InlineData("limit", FilesystemProvenance.ResourceLimit)]
        [InlineData("not-asked", FilesystemProvenance.NotApplicable)]
        public void AnInventorySaysWhereItCameFrom(string situation, string expected)
        {
            var folder = Directory.CreateTempSubdirectory("fg-inventory-");
            try
            {
                var media = Directory.CreateDirectory(Path.Combine(folder.FullName, "media")).FullName;
                if (situation is "episodes" or "limit")
                    foreach (var name in new[] { "Show.S01E01.mkv", "Show.S01E02.mkv" }) File.WriteAllText(Path.Combine(media, name), "");
                if (situation == "link")
                {
                    var target = Directory.CreateDirectory(Path.Combine(folder.FullName, "target")).FullName;
                    var link = Path.Combine(media, "linked");
                    // A junction needs no privilege, unlike a symbolic link.
                    if (OperatingSystem.IsWindows())
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                        { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
                    else Directory.CreateSymbolicLink(link, target);
                }
                var mount = situation == "missing-directory" ? Path.Combine(folder.FullName, "absent") : media;
                var settings = new Dictionary<string, string?>();
                if (situation != "no-mounts")
                    settings["FLEXGET_SERIES_MOUNTS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = mount });
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
                var expanded = situation == "not-asked"
                    ? ConfiguredTaskReader.Expand("tasks:\n  t1:\n    seen: false\n", "T1", default) : ExistsSeries();

                var (inventory, provenance) = MountedSeriesInventory.Probe(expanded, configuration, default,
                    situation == "limit" ? new InventoryLimits(MaximumEntries: 1) : null);

                Assert.Equal(expected, provenance);
                Assert.Equal(FilesystemProvenance.Verified(expected), inventory is not null);
            }
            finally
            {
                var link = Path.Combine(folder.FullName, "media", "linked");
                if (Directory.Exists(link)) Directory.Delete(link);
                folder.Delete(recursive: true);
            }
        }

    }
}
