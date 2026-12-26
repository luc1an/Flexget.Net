using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S1B native execution correctness (synthetic fixtures, mocked Transmission only): several
/// episodes in one execution, manual submissions isolated by their established identity, each
/// acquisition counted once, the explicit activation guard and the scope of the exceptions.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private const string Third = "Show.S01E03.720p.HDTV.x264-AAA", Fourth = "Show.S01E04.720p.HDTV.x264-AAA",
        Fifth = "Show.S01E05.720p.HDTV.x264-AAA", Unrelated = "Other.S01E01.720p.HDTV.x264-AAA";

    private static string Status(JsonElement record, string title) => Entry(record, title).GetProperty("status").GetString()!;

    /// <summary>A manual addition of a torrent file of this name through the mocked daemon; the receipt.</summary>
    private static async Task<JsonElement> Manual(Harness h, string name, string? kind = null, string mode = "ok")
    {
        h.Daemon.Mode = mode;
        var plan = await PostOk(h, "/api/execution/manual/inspect", new { url = "https://fixture.invalid/manual/" + name + ".torrent" });
        if (kind is not null)
            plan = await PostOk(h, "/api/execution/manual/selection", new { planId = plan.GetProperty("id").GetString(), kind });
        var receipt = await PostOk(h, "/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
        h.Daemon.Mode = "ok";
        return receipt;
    }

    [Fact]
    public async Task S1B_ThreeEpisodesOfOneSeriesInOneExecutionAreEachSubmittedOnceAcrossRestartAndALaterExecution()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        await WithoutPython(h);
        var first = await RunTask(h, "fixture_task", [Second, Third, Fourth]);
        Assert.All(new[] { Second, Third, Fourth }, title => Assert.Equal("submitted", Status(first, title)));
        Assert.Equal(3, Adds(h));
        // Each confirmed handoff is one native handoff: none counted twice.
        Assert.Equal(3, h.Stored().Count(row => row.StartsWith("handed-off|", StringComparison.Ordinal)));

        await h.Restart();
        var again = await RunTask(h, "fixture_task", [Second, Third, Fourth, Fifth]);
        Assert.Equal("submitted", Status(again, Fifth));
        Assert.All(new[] { Second, Third, Fourth }, title => Assert.NotEqual("submitted", Status(again, title)));
        Assert.Equal(4, Adds(h));
        var later = await RunTask(h, "fixture_task", [Second, Third, Fourth, Fifth]);
        Assert.DoesNotContain(later.GetProperty("entries").EnumerateArray(), e => e.GetProperty("status").GetString() == "submitted");
        Assert.Equal(4, Adds(h));
    }

    [Fact]
    public async Task S1B_AManualMovieDoesNotWithholdAnUnrelatedSeries()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        await WithoutPython(h);
        var movie = await Manual(h, "Fixture.Movie.2020.1080p.BluRay.x264", "Movie");
        Assert.Equal("submitted", movie.GetProperty("entries")[0].GetProperty("status").GetString());
        var record = await RunTask(h, "fixture_task", [Second]);
        Assert.Equal("submitted", Status(record, Second));
        Assert.Equal(2, Adds(h));
    }

    [Fact]
    public async Task S1B_AManualEpisodeProtectsThatEpisodeOnlyEvenAfterItsReceiptIsDeleted()
    {
        await using var h = await Harness.Start(series: ["Show", "Other"], releases: [(A, true)]);
        await WithoutPython(h);
        var manual = await Manual(h, "Show.S01E02.1080p.WEB-DL.x264-MAN");
        Assert.Equal("submitted", manual.GetProperty("entries")[0].GetProperty("status").GetString());
        var intent = Assert.Single(h.History.SubmissionIntents(h.Owner), i => i.Kind == "manual");
        Assert.Equal(("Show", "S01E02"), (intent.CanonicalSeries, intent.Episode));

        // The same episode in another release is not taken; another episode and another series are.
        var record = await RunTask(h, "fixture_task", [Second, Third, Unrelated]);
        Assert.NotEqual("submitted", Status(record, Second));
        Assert.Equal("submitted", Status(record, Third));
        Assert.Equal("submitted", Status(record, Unrelated));
        Assert.Equal(3, Adds(h));
        // A manual submission never becomes a position in the history.
        Assert.DoesNotContain(h.Store.ReleaseEvents(h.Owner), e => e.Refusal is null && e.ExecutionId == intent.ExecutionId);

        // Removing the receipt keeps the protection, across a restart.
        using (var deleted = await h.Client.DeleteAsync("/api/execution/history/" + manual.GetProperty("id").GetString()))
            Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        await h.Restart();
        var after = await RunTask(h, "fixture_task", [Second, "Show.S01E02.720p.HDTV.x264-BBB", Fourth]);
        Assert.NotEqual("submitted", Status(after, Second));
        Assert.NotEqual("submitted", Status(after, "Show.S01E02.720p.HDTV.x264-BBB"));
        Assert.Equal("submitted", Status(after, Fourth));
        Assert.Equal(4, Adds(h));
    }

    [Fact]
    public async Task S1B_ADefinitelyFailedManualEpisodeReleasesItAndAnUncertainOneKeepsItProtected()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        await WithoutPython(h);
        var refused = await Manual(h, "Show.S01E02.1080p.WEB-DL.x264-MAN", mode: "add-refused");
        Assert.Equal("failed", refused.GetProperty("entries")[0].GetProperty("status").GetString());
        var uncertain = await Manual(h, "Show.S01E03.1080p.WEB-DL.x264-MAN", mode: "response-lost");
        Assert.NotEqual("submitted", uncertain.GetProperty("entries")[0].GetProperty("status").GetString());
        var adds = Adds(h);

        var record = await RunTask(h, "fixture_task", [Second, Third, Fourth]);
        Assert.Equal("submitted", Status(record, Second));
        Assert.NotEqual("submitted", Status(record, Third));
        Assert.Equal("submitted", Status(record, Fourth));
        Assert.Equal(adds + 2, Adds(h));
    }

    [Fact]
    public async Task S1B_ANativeProperIsTakenOnceAndItsHandoffCountedOnce()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        await WithoutPython(h);
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Proper]), Proper));
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Proper]), Proper));
        Assert.Equal(1, Adds(h));
        var plan = await Simulate(h, Proper);
        Assert.Equal(2, plan.GetProperty("entries")[0].GetProperty("downloadedReleases").GetInt32());
    }

    [Fact]
    public async Task S1B_ANativeUpgradeDecisionSeesEachHandoffOnce()
    {
        await using var h = await Harness.Start(yaml: "[{Show: {identified_by: ep, upgrade: true}}]", releases: [(A, true)]);
        await WithoutPython(h);
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        // Counted twice, one handoff would read as a repeated download and withhold the task.
        var plan = await Simulate(h, Episode2Better);
        var entry = plan.GetProperty("entries")[0];
        Assert.Equal(1, entry.GetProperty("downloadedReleases").GetInt32());
        Assert.Equal("accepted", entry.GetProperty("decision").GetString());
        Assert.DoesNotContain("native-history:repeated-downloads-in-task", entry.GetProperty("trace").EnumerateArray().Select(t => t.GetString()));
        // The execution keeps the existing durable episode reservation, which only a proper passes.
        Assert.Equal("native-receipt-present", Status(await RunTask(h, "fixture_task", [Episode2Better]), Episode2Better));
        Assert.Equal(1, Adds(h));
        Assert.Equal(1, h.Stored().Count(row => row.StartsWith("handed-off|", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S1B_RepeatedDownloadRestrictionsApplyToNativeExecution(bool enabled)
    {
        // Two downloaded releases of one episode and quality in the imported history.
        await using var h = await Harness.Start(releases: [(A, true), (B, true)],
            settings: enabled ? new() { [RepeatedDownloadExecution.Setting] = "true" } : null);
        await WithoutPython(h);
        var plan = await Simulate(h, Second);
        Assert.Contains("native-history:repeated-downloads-in-task", plan.GetProperty("entries")[0].GetProperty("trace").EnumerateArray().Select(t => t.GetString()));
        var record = await RunTask(h, "fixture_task", [Second]);
        Assert.Equal(enabled ? "submitted" : "blocked", Status(record, Second));
        Assert.Equal(enabled ? 1 : 0, Adds(h));
    }

    [Fact]
    public async Task S1B_AScheduledExecutionRunsFromNativeHistoryThroughTheMockedDaemon()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        await WithoutPython(h);
        // The hosted scheduler is stopped: this test dispatches the occurrence itself.
        foreach (var hosted in h.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<HostedScheduler>())
            await hosted.StopAsync(default);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(h.Fixture.YamlPath)));
        var due = DateTimeOffset.UtcNow.AddSeconds(-10);
        h.History.CreateSchedule(new("native", "fixture_task", h.Owner, true, 1, new IntervalTrigger(3600, due)), fingerprint);
        ScheduleGrantFixture.Authorize(h.History, h.Owner, "native");
        // The schedule and its grant existed before the occurrence that is due.
        var before = due.AddMinutes(-1).UtcTicks;
        h.Sql(h.Ledger, $"UPDATE schedule_definitions SET created_ticks={before}; UPDATE schedule_revisions SET modified_ticks={before}; UPDATE schedule_grants SET created_ticks={before}");
        h.Feed.Titles = [Second, Third];
        var claim = h.History.ClaimOccurrence(h.Owner, "native", 1, due, fingerprint);
        var occurrence = await h.Factory.Services.GetRequiredService<ITaskExecutionCoordinator>().ExecuteScheduled(new(h.Owner), claim, default);

        Assert.True(occurrence.State == ScheduleOccurrenceState.Finished, occurrence.State + " " + occurrence.Reason);
        Assert.Equal(2, Adds(h));
        Assert.Equal(2, h.Stored().Count(row => row.StartsWith("handed-off|", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task S1B_AMissingPythonLibraryAloneDoesNotActivateNativeExecution()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        h.Settings["FLEXGET_LEGACY_DB"] = "";
        File.Delete(h.Fixture.DatabasePath);
        await h.Restart();
        h.Feed.Titles = [Second];
        using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(response.IsSuccessStatusCode, text);
        Assert.Contains("source-pair-not-configured", text);
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1B_AConfiguredButUnavailablePythonLibraryNeverFallsBackEvenWhenNativeExecutionIsEnabled()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        // S1D: nothing configured selects native execution; the installation stays on the library.
        File.Delete(h.Fixture.DatabasePath);
        await h.Restart();
        h.Feed.Titles = [Second];
        using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
        var text = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode)
            Assert.DoesNotContain(JsonDocument.Parse(text).RootElement.GetProperty("entries").EnumerateArray(),
                e => e.GetProperty("status").GetString() == "eligible");
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1B_TheExecutionExceptionsDoNotSuppressAnotherExecutionsUnresolvedEvidence()
    {
        await using var h = await Harness.Start(series: ["Show", "Other"], releases: [(A, true)]);
        await WithoutPython(h);
        // An earlier execution whose handoff of S01E02 is uncertain.
        var lost = await RunTask(h, "fixture_task", [Second], mode: "response-lost");
        Assert.NotEqual("submitted", Status(lost, Second));
        var adds = Adds(h);
        // A later execution's own exceptions do not reach it: the series stays withheld.
        var record = await RunTask(h, "fixture_task", [Third, Unrelated]);
        Assert.NotEqual("submitted", Status(record, Third));
        Assert.Equal("submitted", Status(record, Unrelated));
        Assert.Equal(adds + 1, Adds(h));
        Assert.Contains(Issues(await Simulate(h, Third), Third), issue => issue!.StartsWith("native-history-", StringComparison.Ordinal));
        Assert.Contains("submission-uncertain", h.Refusals());
    }
}
