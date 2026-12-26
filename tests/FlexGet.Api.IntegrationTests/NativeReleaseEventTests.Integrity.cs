using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.Operations;
using FlexGet.Api.Configuration;
using FlexGet.Api.Simulation;
using FlexGet.Notifications;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// Filesystem availability, provenance and bounded diagnostic instrumentation through
    /// the running application, using private fixtures.
    /// </summary>
    public sealed partial class NativeReleaseEventTests
    {

        // ---------------------------------------------------------------- filesystem dependencies

        [Theory]
        [InlineData("available", "available", "available")]
        [InlineData("mapping-missing", "unavailable", "mapping-missing")]
        [InlineData("mapping-unlisted", "unavailable", "mapping-missing")]
        [InlineData("mapping-invalid", "unavailable", "mapping-invalid")]
        [InlineData("mapping-relative", "unavailable", "mapping-invalid")]
        [InlineData("directory-missing", "unavailable", "directory-missing")]
        [InlineData("access-denied", "unavailable", "access-denied")]
        [InlineData("unsupported-link", "unavailable", "unsupported-link")]
        [InlineData("timeout", "unknown", "inventory-timeout")]
        public async Task FilesystemDependenciesAreReportedAtStartAndOnRequestWithoutBlockingTheApplication(string situation, string status, string reason)
        {
            using var media = new Media();
            var mapping = situation switch
            {
                "mapping-missing" => null,
                "mapping-unlisted" => JsonSerializer.Serialize(new Dictionary<string, string> { ["/other"] = media.Path }),
                "mapping-invalid" => "{not json",
                "mapping-relative" => JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = "relative/series" }),
                "directory-missing" => JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = media.Path + "-absent" }),
                _ => media.Mapping
            };
            await using var h = await Harness.Start(releases: [(B, false)], plugins: ", exists_series: /configured/series",
                settings: mapping is null ? [] : new() { ["FLEXGET_SERIES_MOUNTS"] = mapping });
            Grant(h);
            var dependencies = h.Factory.Services.GetRequiredService<FilesystemDependencies>();
            // Conditions a test cannot make on this disk are answered for it.
            if (situation is "access-denied" or "unsupported-link" or "timeout")
                dependencies.Probe = _ => situation switch
                {
                    "access-denied" => (true, false, FilesystemReasons.AccessDenied),
                    "unsupported-link" => (true, null, FilesystemReasons.UnsupportedLink),
                    _ => (true, null, FilesystemReasons.InventoryTimeout)
                };

            // The application is up whatever the mount is; the startup check ran in the background.
            var until = DateTime.UtcNow.AddSeconds(30);
            while (dependencies.Startup is null && DateTime.UtcNow < until) await Task.Delay(20);
            Assert.NotNull(dependencies.Startup);
            var report = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/filesystem-dependencies");
            var task = report.GetProperty("tasks").EnumerateArray().Single();
            Assert.Equal("fixture_task", task.GetProperty("task").GetString());
            Assert.Equal((status, reason), (task.GetProperty("status").GetString(), task.GetProperty("reason").GetString()));
            var path = task.GetProperty("paths")[0];
            Assert.Equal("/configured/series", path.GetProperty("path").GetString());
            Assert.Contains("never used as filesystem verification", report.GetProperty("establishes").GetString());
        }

        [Fact]
        public void InventoryReasonsSayWhyAndNeverChangeTheProvenanceDecisionsRead()
        {
            using var media = new Media();
            for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(media.Path, $"Show.S01E0{i}.mkv"), "");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_SERIES_MOUNTS"] = media.Mapping }).Build();
            var task = FlexGet.Api.Configuration.ConfiguredTaskReader.Expand("tasks:\n  t1:\n    exists_series: /configured/series\n", "T1", default);
            foreach (var (limits, reason) in new (InventoryLimits?, string)[]
                     {
                         (null, FilesystemReasons.Available), (new(MaximumEntries: 2), FilesystemReasons.EntryLimit),
                         (new(MaximumNameBytes: 10), FilesystemReasons.NameSizeLimit), (new(Timeout: TimeSpan.Zero), FilesystemReasons.InventoryTimeout)
                     })
            {
                var inspected = MountedSeriesInventory.Inspect(task, configuration, default, limits);
                var probed = MountedSeriesInventory.Probe(task, configuration, default, limits);
                Assert.Equal(reason, inspected.Reason);
                Assert.Equal(probed.Provenance, inspected.Provenance);
            }
        }

        [Fact]
        public async Task TheStartupCheckChangesNoDecision()
        {
            await using var quiet = await Harness.Start(releases: [(B, false)], plugins: ", exists_series: /configured/series",
                services: s => s.RemoveAll<IHostedService>());
            await using var checking = await Harness.Start(releases: [(B, false)], plugins: ", exists_series: /configured/series");
            var dependencies = checking.Factory.Services.GetRequiredService<FilesystemDependencies>();
            var until = DateTime.UtcNow.AddSeconds(30);
            while (dependencies.Startup is null && DateTime.UtcNow < until) await Task.Delay(20);

            var a = await PlanOnly(quiet, A, Second, "Other.S01E01.720p");
            var b = await PlanOnly(checking, A, Second, "Other.S01E01.720p");

            string Decisions(JsonElement plan) => string.Join(";", plan.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("status").GetString() + "/" + e.GetProperty("reason").GetString() + "/" + e.GetProperty("decision").GetString()));
            Assert.Equal(Decisions(a), Decisions(b));
            // An unavailable mount still withholds what it would have to verify.
            Assert.DoesNotContain("eligible", Decisions(b));
            Assert.Equal("mapping-missing", dependencies.Startup!.Tasks.Single().Reason);
        }

        [Fact]
        public async Task NetworkShareCredentialsNeverReachReportsOrLogs()
        {
            const string secret = "SYNTHETICSHAREPASSWORD42";
            var mapping = JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = $"//nasuser:{secret}@nas/series" });
            await using var h = await Harness.Start(releases: [(B, false)], plugins: ", exists_series: /configured/series",
                settings: Logged(("FLEXGET_SERIES_MOUNTS", mapping)));
            Grant(h);

            var report = await h.Client.GetStringAsync("/api/management/filesystem-dependencies");
            await PlanOnly(h, A);

            Assert.DoesNotContain(secret, report);
            Assert.Contains("***@nas/series", report);
            var logs = string.Concat(Directory.GetFiles(Path.Combine(h.Fixture.DirectoryPath, "logs")).Select(f =>
            {
                using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new StreamReader(stream).ReadToEnd();
            }));
            Assert.Contains("Filesystem.DependencyUnavailable", logs);
            Assert.DoesNotContain(secret, logs);
            Assert.Equal(@"\\***@nas\share", Observability.LogSafety.Redact(@"\\nasuser:" + secret + @"@nas\share"));
            Assert.Equal("smb://***@nas/share", Observability.LogSafety.Redact("smb://nasuser:" + secret + "@nas/share"));
        }

        // ---------------------------------------------------------------- configured series denominator

        [Fact]
        public async Task ANameTwoImportedSeriesWouldShareIsNeverImportedTwice()
        {
            // The legacy library gives Show the alternate name Shared, which another series has as its name.
            await using var h = await Harness.Start(["Show", "Shared"], yaml: "[{Shared: {identified_by: ep}}]", import: false, settings: TestSettings());
            h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_alternate_names VALUES(1,'Shared','shared',1)");
            Assert.Equal(Import.LegacyImportOutcome.Partial, new Import.LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath).Outcome);
            Grant(h);

            // The store refuses the collision: the configured name is one identity, never two, and without a record it blocks.
            Assert.True(h.Store.ListSeries(h.Owner).Count(s => s.NormalizedName == "shared") <= 1);

        }

        // ---------------------------------------------------------------- OV1.9 instrumentation

        [Fact]
        public async Task ParserFilesystemAndOwnershipInstrumentationIsRecordedWithBoundedTags()
        {
            var seen = new List<(string Instrument, string Key, object? Value)>();
            using var meters = new MeterListener();
            meters.InstrumentPublished = (i, l) => { if (i.Meter.Name == Observability.OperationalTelemetry.Name) l.EnableMeasurementEvents(i); };
            meters.SetMeasurementEventCallback<long>((i, _, t, _) => { lock (seen) { seen.Add((i.Name, "", null)); foreach (var tag in t) seen.Add((i.Name, tag.Key, tag.Value)); } });
            meters.SetMeasurementEventCallback<double>((i, _, t, _) => { lock (seen) { seen.Add((i.Name, "", null)); foreach (var tag in t) seen.Add((i.Name, tag.Key, tag.Value)); } });
            meters.Start();
            using var media = new Media();
            await using var h = await Harness.Start(releases: [(B, false)], plugins: ", exists_series: /configured/series",
                settings: new() { ["FLEXGET_SERIES_MOUNTS"] = media.Mapping });
            // The first owner was provisioning (S4B.2).
            Assert.Equal("previous-clean", h.History.OwnershipAcquisition!.Value.Previous);

            await PlanOnly(h, A, Second, "Show.S01E09.720p.HDTV.x264-AAA");
            await PlanOnly(h, A, Second, "Show.S01E09.720p.HDTV.x264-AAA");
            await h.Restart();

            Assert.Equal("previous-clean", h.History.OwnershipAcquisition!.Value.Previous);
            lock (seen)
            {
                var names = seen.Select(s => s.Instrument).ToHashSet();
                foreach (var name in new[] { "flexget.parser.duration", "flexget.parser.results", "flexget.parser.cache", "flexget.filesystem.inventories",
                             "flexget.filesystem.inventory.duration", "flexget.ledger.ownership", "flexget.ledger.ownership.duration" })
                    Assert.Contains(name, names);
                Assert.Contains(seen, s => s.Instrument == "flexget.parser.cache" && s.Value as string == "hit");
                Assert.Contains(seen, s => s.Instrument == "flexget.ledger.ownership" && s.Value as string == "released");
                Assert.All(seen.Where(s => s.Key.Length > 0), s => Assert.True(Observability.OperationalTelemetry.IsBounded(s.Key, s.Value), s.ToString()));
            }
        }

        [Theory]
        [InlineData("", "first-owner")]
        [InlineData("released 12 34\n", "previous-clean")]
        [InlineData("running 12 34\n", "previous-abandoned")]
        [InlineData("something else", "previous-unknown")]
        public void TheNextOwnerTellsAReleaseFromAnAbandonment(string left, string previous)
        {
            using var fixture = new ApiFixture();
            var ledger = Path.Combine(fixture.DirectoryPath, "owned.sqlite");
            if (left.Length > 0) File.WriteAllText(ledger + ".owner.lock", left);

            using (var owner = ExecutionLedgerOwnership.Acquire(ledger))
                Assert.Equal(previous, owner.Previous);

            // A released ownership says so to the next owner; the lock itself is the open handle, as before.
            using var next = ExecutionLedgerOwnership.Acquire(ledger);
            Assert.Equal("previous-clean", next.Previous);
            Assert.Throws<ExecutionProblem>(() => ExecutionLedgerOwnership.Acquire(ledger));
        }
    }
}
