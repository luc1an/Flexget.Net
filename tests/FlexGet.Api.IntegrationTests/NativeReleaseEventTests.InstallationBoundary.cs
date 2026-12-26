using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S1D.1: the boundaries of installation authority: one migration owner, no fresh installation
/// read from an unavailable library, a durable acquisition watermark, suspension at the submission
/// boundary, sources fixed until activation completes, kept continuity baselines and restores.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private static async Task<(ScheduleOccurrenceState State, ScheduleOccurrenceReason? Reason)> Scheduled(Harness h, string id, string task)
    {
        foreach (var hosted in h.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<HostedScheduler>())
            await hosted.StopAsync(default);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(h.Fixture.YamlPath)));
        var due = DateTimeOffset.UtcNow.AddSeconds(-10);
        h.History.CreateSchedule(new(id, task, h.Owner, true, 1, new IntervalTrigger(3600, due)), fingerprint);
        ScheduleGrantFixture.Authorize(h.History, h.Owner, id);
        var before = due.AddMinutes(-1).UtcTicks;
        h.Sql(h.Ledger, $"UPDATE schedule_definitions SET created_ticks={before} WHERE id='{id}'; UPDATE schedule_revisions SET modified_ticks={before} WHERE schedule_id='{id}'; " +
            $"UPDATE schedule_grants SET created_ticks={before} WHERE schedule_id='{id}'");
        var occurrence = await h.Factory.Services.GetRequiredService<ITaskExecutionCoordinator>()
            .ExecuteScheduled(new(h.Owner), h.History.ClaimOccurrence(h.Owner, id, 1, due, fingerprint), default);

        return (occurrence.State, occurrence.Reason);
    }

    [Fact]
    public async Task S1D1_NativeExecutionIsLimitedToTheMigrationOwnerForTasksSchedulesAndManualAdditions()
    {
        await using var h = await Installation();
        var (status, report) = await InstallationTransition(h);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((h.Owner, "native-execution-limited-to-execution-owner"),
            (report.GetProperty("executionOwner").GetString(), report.GetProperty("accountRestriction").GetString()));
        await RemovePython(h);
        // The installation's native authority now belongs to another account.
        var manualPlan = await PostOk(h, "/api/execution/manual/inspect", new { url = "https://fixture.invalid/manual/Show.S01E02.1080p.WEB-DL.x264-MAN.torrent" });
        h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", "another-account", h.History.IntentWatermark());
        h.Feed.Titles = [Second];
        using (var plan = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" }))
            Assert.Contains("native-execution-owner-restricted", await plan.Content.ReadAsStringAsync());
        Assert.NotEqual(ScheduleOccurrenceState.Finished, (await Scheduled(h, "other", "fixture_task")).State);
        var manual = await PostOk(h, "/api/execution/manual/confirm", new { planId = manualPlan.GetProperty("id").GetString(), confirm = true });
        Assert.Equal(("blocked", "native-execution-owner-restricted"),
            (manual.GetProperty("entries")[0].GetProperty("status").GetString(), manual.GetProperty("entries")[0].GetProperty("reason").GetString()));
        Assert.Equal(0, Adds(h));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("another-account")]
    public async Task S1D1_AnUnavailableOrInvalidLibraryOrAnotherAccountsImportIsNeverAFreshInstallation(string library)
    {
        await using var h = await Installation(import: false);
        switch (library)
        {
            case "missing": File.Delete(h.Fixture.DatabasePath); break;
            case "invalid": File.WriteAllText(h.Fixture.DatabasePath, "not a database"); break;
            default:
                Assert.Equal(LegacyImportOutcome.Completed, new LegacySeriesImporter(h.Store).Import("another-account", h.Fixture.DatabasePath).Outcome);
                h.Settings["FLEXGET_LEGACY_DB"] = "";
                File.Delete(h.Fixture.DatabasePath);
                await h.Restart();
                break;
        }
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.StartsWith(library == "invalid" ? "transition-final-import-" : "transition-python-library-unavailable", Error(refused));
        Assert.Equal("legacy", h.History.InstallationAuthority()!.Authority);
    }

    [Fact]
    public async Task S1D1_TheAcquisitionBoundaryIsTheLedgerSequenceNotTheClock()
    {
        var clock = new Clock();
        await using var h = await Installation(clock: clock);
        Assert.Equal("submitted", (await Manual(h, "Show.S01E02.1080p.WEB-DL.x264-MAN")).GetProperty("entries")[0].GetProperty("status").GetString());
        var (status, report) = await InstallationTransition(h);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(h.History.IntentWatermark(), report.GetProperty("acquisitionBoundary").GetInt64());
        Assert.Equal(h.History.IntentWatermark(), h.History.InstallationAuthority()!.Boundary);
        await RemovePython(h);
        // The clock runs back past the activation: what is submitted now is still after it.
        clock.Offset = TimeSpan.FromDays(-1);
        await UnknownManual(h, "after");
        var after = h.History.SubmissionIntents(h.Owner).Last();
        Assert.True(after.Created < h.History.InstallationAuthority()!.Recorded);
        // An ordinary addition after activation withholds no series; a return to the library is refused.
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Third]), Third));
        Assert.Equal((HttpStatusCode.Conflict, "rollback-would-lose-native-acquisitions"),
            ((await InstallationTransition(h, "rollback")).Status, Error((await InstallationTransition(h, "rollback")).Body)));
    }

    [Fact]
    public async Task S1D1_AnInterruptedActivationRefusesEveryNewAcquisitionAfterRestartIncludingPreparedPlans()
    {
        await using var h = await Installation();
        // Prepared while the installation was still on the library.
        h.Feed.Titles = [Second];
        var prepared = await PostOk(h, "/api/execution/plan", new { task = "fixture_task" });
        h.History.RecordInstallationAuthority(ExecutionHistoryStore.ActivatingAuthority, "test", "{}");
        await h.Restart();
        using (var confirm = await h.Client.PostAsJsonAsync("/api/execution/confirm", new { planId = prepared.GetProperty("id").GetString(), confirm = true }))
            Assert.NotEqual("submitted", JsonDocument.Parse(await confirm.Content.ReadAsStringAsync()).RootElement.TryGetProperty("entries", out var entries)
                ? entries[0].GetProperty("status").GetString() : null);

        // A local magnet can still be inspected; HTTP fetching is now refused earlier.
        var manualPlan = await PostOk(h, "/api/execution/manual/inspect", new { url = Magnet("suspended") + "&dn=Show.S01E03.1080p.WEB-DL.x264-MAN" });
        manualPlan = await PostOk(h, "/api/execution/manual/selection", new { planId = manualPlan.GetProperty("id").GetString(), kind = "SeriesEpisode" });
        var manual = await PostOk(h, "/api/execution/manual/confirm", new { planId = manualPlan.GetProperty("id").GetString(), confirm = true });
        Assert.Equal(("blocked", "execution-authority-suspended"),
            (manual.GetProperty("entries")[0].GetProperty("status").GetString(), manual.GetProperty("entries")[0].GetProperty("reason").GetString()));
        Assert.NotEqual(ScheduleOccurrenceState.Finished, (await Scheduled(h, "suspended", "fixture_task")).State);
        using (var plan = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" }))
            Assert.Contains("execution-authority-suspended", await plan.Content.ReadAsStringAsync());
        // Reading stays available.
        Assert.Equal("suspended", (await InstallationAuthority(h)).GetProperty("authority").GetString());
        Assert.Equal(0, Adds(h));
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("source")]
    public async Task S1D1_ASourceOrConfigurationChangedDuringActivationRefusesIt(string change)
    {
        await using var h = await Installation(settings: new()
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(Path.GetTempPath(), "flexget-s1d1-" + Guid.NewGuid().ToString("N"))
        });
        FlexGet.Api.Authority.InstallationTransition.Observe = stage =>
        {
            if (stage != "imported") return;
            if (change == "configuration")
            {
                using var content = new StringContent(File.ReadAllText(h.Fixture.YamlPath) + "\n# edited\n", Encoding.UTF8, "text/plain");
                using var saved = h.Client.PutAsync("/api/management/configuration", content).GetAwaiter().GetResult();
                Assert.True(saved.IsSuccessStatusCode, saved.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
            else h.Sql(h.Fixture.DatabasePath, "INSERT INTO seen_entry VALUES(99,'movie_task','2024-01-02 03:04:05',0)");
        };
        try
        {
            var (status, refused) = await InstallationTransition(h);
            Assert.Equal((HttpStatusCode.Conflict, "transition-source-changed"), (status, Error(refused)));
            Assert.Equal("legacy", h.History.InstallationAuthority()!.Authority);
        }
        finally { FlexGet.Api.Authority.InstallationTransition.Observe = null; }
    }

    [Fact]
    public async Task S1D1_AScheduleClaimedDuringActivationNeverRunsAgainstTheLibrary()
    {
        await using var h = await Installation();
        Task<(ScheduleOccurrenceState State, ScheduleOccurrenceReason? Reason)>? claimed = null;
        h.Feed.Titles = [Second];
        FlexGet.Api.Authority.InstallationTransition.Observe = stage => { if (stage == "imported") claimed = Task.Run(() => Scheduled(h, "during", "fixture_task")); };
        try { Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status); }
        finally { FlexGet.Api.Authority.InstallationTransition.Observe = null; }
        var (state, reason) = await claimed!;
        // Either it found the gate held, or it ran after native authority was recorded.
        Assert.True(state == ScheduleOccurrenceState.Finished || reason == ScheduleOccurrenceReason.Busy, state + " " + reason);
        Assert.Equal("native", h.History.InstallationAuthority()!.Authority);
    }

    [Fact]
    public async Task S1D1_AMissingOrUnsupportedSharedPartKeepsItsContinuityBaseline()
    {
        await using var h = await Installation();
        Seen(h, 1, "movie_task", 0, ("imdb_id", "tt1000001"));
        Seen(h, 2, "movie_task", 0, ("imdb_id", "tt1000002"));
        h.Import();
        var valid = h.Fixture.DatabasePath + ".valid";
        File.Copy(h.Fixture.DatabasePath, valid);
        // An import whose seen tables are not there: the history is unusable and its rows are kept.
        h.Sql(h.Fixture.DatabasePath, "DROP TABLE seen_field; DROP TABLE seen_entry;");
        h.Import();
        Assert.Equal("missing", h.Store.SharedHistory(h.Owner)!.SeenState);
        Assert.Equal("2", h.Rows(h.State, "SELECT COUNT(*) FROM native_shared_seen")[0]);
        // Then one that lost a record: still detected against the kept baseline.
        File.Copy(valid, h.Fixture.DatabasePath, overwrite: true);
        h.Sql(h.Fixture.DatabasePath, "DELETE FROM seen_field WHERE seen_entry_id=1; DELETE FROM seen_entry WHERE id=1");
        var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
        Assert.Contains(h.Store.ImportConflicts(h.Owner, report.RunId), c => c.Kind == SourceContinuity.SharedHistoryRegressed);
        // The valid library again: native execution resumes from it.
        File.Copy(valid, h.Fixture.DatabasePath, overwrite: true);
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        Movie(h, Wanted, "tt1000002"); Movie(h, Other, "tt1000003");
        var record = await RunTask(h, "movie_task", [Wanted, Other]);
        Assert.Equal((false, "submitted"), (Status(record, Wanted) == "submitted", Status(record, Other)));
    }

    [Fact]
    public async Task S1D1_NativeAuthorityIsNeverLostToARepeatedActivationAndItsAcquisitionsStayProtected()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal((HttpStatusCode.Conflict, "installation-already-native"), (status, Error(refused)));
        Assert.Equal("native", h.History.InstallationAuthority()!.Authority);
        await RemovePython(h);
        // An unknown manual addition keeps its torrent reserved.
        await UnknownManual(h, "kept");
        var again = await PostOk(h, "/api/execution/manual/inspect", new { url = Magnet("kept") + "&dn=kept.Unclear" });
        again = await PostOk(h, "/api/execution/manual/selection", new { planId = again.GetProperty("id").GetString(), kind = "Unknown" });
        var duplicate = await PostOk(h, "/api/execution/manual/confirm", new { planId = again.GetProperty("id").GetString(), confirm = true });
        Assert.NotEqual("submitted", duplicate.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal(1, Adds(h));
    }

    [Theory]
    [InlineData("executions.sqlite")]
    [InlineData("state.sqlite")]
    public async Task S1D1_RestoringEitherStoreAloneStopsEverySubmission(string restored)
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var path = restored == "state.sqlite" ? h.State : h.Ledger;
        h.Client.Dispose(); h.Factory.Dispose();
        var backup = path + ".backup";
        File.Copy(path, backup);
        await h.Boot();
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        // One store from before that submission, the other as it is.
        h.Client.Dispose(); h.Factory.Dispose();
        File.Copy(backup, path, overwrite: true);
        await h.Boot();
        h.Feed.Titles = [Third];
        var plan = await PostOk(h, "/api/execution/plan", new { task = "fixture_task" });
        using (var confirm = await h.Client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true }))
        {
            Assert.Equal(HttpStatusCode.Conflict, confirm.StatusCode);
            Assert.Contains("database-pairing-" + (restored == "state.sqlite" ? "state-older-than-ledger" : "ledger-older-than-state"),
                await confirm.Content.ReadAsStringAsync());
        }

        Assert.Equal(1, Adds(h));
    }
}
