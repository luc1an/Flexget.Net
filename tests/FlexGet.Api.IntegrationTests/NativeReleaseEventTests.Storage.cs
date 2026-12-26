using System.Security.Cryptography;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4B.2 over an installation that has acquired something: a refused start, an adoption and a
/// verified restart leave its accounts, authority, reservations and history alone, and a refused
/// start dispatches and contacts nothing.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private static IConfiguration StorageConfiguration(Harness h) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FLEXGET_AUTH_DB"] = Path.Combine(h.Fixture.DirectoryPath, "auth.sqlite"),
        [InstallationStorage.Setting] = h.Fixture.IdentityPath
    }).Build();

    private static string FileHash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>The databases by content, and nothing beside them that was not there. The lock names its last owner.</summary>
    private static string[] Databases(Harness h) => [.. Directory.EnumerateFiles(h.Fixture.DirectoryPath, "*.sqlite*").Where(path => !path.EndsWith(".owner.lock")).Order(StringComparer.Ordinal)
        .Select(path => Path.GetFileName(path) + "|" + FileHash(path))];

    /// <summary>Stops the application and lets go of its files, as the end of its process would.</summary>
    private static void Stop(Harness h) { h.Client.Dispose(); h.Factory.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }

    private static void DeleteIdentity(Harness h)
    {
        File.SetAttributes(h.Fixture.IdentityPath, FileAttributes.Normal);
        File.Delete(h.Fixture.IdentityPath);
    }

    private static async Task RefusedStart(Harness h, string code)
    {
        var before = Databases(h);
        var (calls, acquired) = (h.Daemon.Calls.Count, h.Feed.Titles);
        // The fixture would provision an installation without an identity. This start must not.
        var factory = h.Fixture.CreateFactory(provision: false).WithWebHostBuilder(_ => { });
        Exception? error;
        await using (factory) error = Record.Exception(() => factory.Services);
        while (error is not (null or InstallationStorageException)) error = error.InnerException;
        Assert.Equal(code, Assert.IsType<InstallationStorageException>(error).Code);
        Assert.Equal(before, Databases(h));
        Assert.Equal((calls, acquired), (h.Daemon.Calls.Count, h.Feed.Titles));
    }

    [Fact]
    public async Task S4B2_ARefusedStartDispatchesNothingAndAVerifiedAdoptionKeepsEveryRecord()
    {
        await using var h = await Installation(settings: new() { ["FLEXGET_SCHEDULER_POLL_SECONDS"] = "1" });
        await h.Run([Second]);
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == System.Net.HttpStatusCode.OK, report.GetRawText());
        await h.Run([Third], "response-lost"); // Uncertain: S4B.1 keeps its reservation.
        var reservations = Reservations(h);
        Assert.NotEmpty(reservations);
        var intents = IntentRows(h);
        var owner = h.Owner;

        // Due while the refused start is made, for anything that polls.
        foreach (var hosted in h.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<HostedScheduler>())
            await hosted.StopAsync(default);
        DateTimeOffset Schedule(string id, string task)
        {
            var due = DateTimeOffset.UtcNow.AddSeconds(5);
            h.History.CreateSchedule(new(id, task, h.Owner, true, 1, new IntervalTrigger(3600, due)),
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(h.Fixture.YamlPath))));
            ScheduleGrantFixture.Authorize(h.History, h.Owner, id);
            return due;
        }
        string[] Occurrences() => h.Rows(h.Ledger, "SELECT schedule_id,state FROM schedule_occurrences");
        var missed = Schedule("missed", "movie_task");
        h.Feed.Titles = [Third];
        Stop(h);

        var identity = File.ReadAllText(h.Fixture.IdentityPath);
        DeleteIdentity(h);
        await RefusedStart(h, "identity-missing");
        while (DateTimeOffset.UtcNow < missed.AddSeconds(2)) await Task.Delay(100); // Two polls: nothing was left running either.
        Assert.Empty(Occurrences());

        // As for an installation that predates the identity file.
        var databases = Databases(h);
        InstallationStorage.Adopt(StorageConfiguration(h), h.Fixture.DirectoryPath);
        Assert.Equal(identity, File.ReadAllText(h.Fixture.IdentityPath));
        Assert.Equal(databases, Databases(h));

        var adds = Adds(h);
        await h.Restart();
        Assert.Equal(owner, h.Owner);
        Assert.Equal("native", (await InstallationAuthority(h)).GetProperty("authority").GetString());
        Assert.Equal(reservations, Reservations(h));
        Assert.Equal(intents, IntentRows(h)[..intents.Length]);

        // The control: an equal schedule does run once the storage is the installation's.
        Schedule("control", "fixture_task");
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (!Occurrences().SequenceEqual(["control|Finished"]))
        { Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(40), string.Join(';', Occurrences())); await Task.Delay(100); }
        // And the uncertain release is still not submitted a second time.
        Assert.Equal(adds, Adds(h));
        Assert.Equal(reservations, Reservations(h));
    }

    [Theory]
    [InlineData("older-state", "pairing-state-older-than-ledger")]
    [InlineData("older-ledger", "pairing-ledger-older-than-state")]
    public async Task S4B2_OneStoreOfAnOlderBackupIsNotAdoptedAndStaysUnderThePairingRules(string change, string expected)
    {
        await using var h = await Harness.Start(releases: [(B, false)]);
        var (state, ledger) = (Snapshot(h, h.State), Snapshot(h, h.Ledger));
        await h.Run([A]);
        Stop(h);
        if (change == "older-state") File.Copy(state, h.State, true); else File.Copy(ledger, h.Ledger, true);

        // The identities are right, so it starts for diagnosis, and submits nothing
        // (AMismatchedPairStopsEverySubmissionAndCanStillBeRead).
        await h.Restart();
        Assert.Equal(expected, "pairing-" + Pairing(h).Inspect().State);
        Assert.Equal("database-" + expected, (await PlanOnly(h, Second)).GetProperty("executionBlocker").GetString());
        Stop(h);

        DeleteIdentity(h);
        var before = Databases(h);
        Assert.Equal(expected, Assert.Throws<InstallationStorageException>(() => InstallationStorage.Adopt(StorageConfiguration(h), h.Fixture.DirectoryPath)).Code);
        Assert.Equal(before, Databases(h));
        Assert.False(File.Exists(h.Fixture.IdentityPath));

        // The pair of one backup is one again.
        File.Copy(state, h.State, true);
        File.Copy(ledger, h.Ledger, true);
        InstallationStorage.Adopt(StorageConfiguration(h), h.Fixture.DirectoryPath);
        await h.Restart();
        Assert.Equal("paired", Pairing(h).Inspect().State);
    }

    [Fact]
    public async Task S4B2_ACoordinatedRestoreStartsWithTheReservationsItWasTakenWith()
    {
        await using var h = await Harness.Start(releases: [(B, false)]);
        await h.Run([A]);
        Stop(h);
        var backup = Path.Combine(h.Fixture.DirectoryPath, "backup");
        Directory.CreateDirectory(backup);
        var sources = new[] { h.Ledger, h.State, Path.Combine(h.Fixture.DirectoryPath, "auth.sqlite"), h.Fixture.IdentityPath };
        foreach (var file in sources) File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));
        await h.Restart();
        var (owner, reservations, intents) = (h.Owner, Reservations(h), IntentRows(h));
        Assert.NotEmpty(reservations);
        Stop(h);

        // The volume is lost and the deployment directory with it.
        foreach (var file in sources) { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); }
        await RefusedStart(h, "identity-missing");
        File.Copy(Path.Combine(backup, "installation.json"), h.Fixture.IdentityPath);
        await RefusedStart(h, "execution-database-missing");
        foreach (var file in sources[..3]) File.Copy(Path.Combine(backup, Path.GetFileName(file)), file);

        await h.Restart();
        Assert.Equal((owner, "paired"), (h.Owner, Pairing(h).Inspect().State));
        Assert.Equal(reservations, Reservations(h));
        Assert.Equal(intents, IntentRows(h));
        Assert.NotEqual("submitted", Status(await h.Run([A]), A));
    }
}
