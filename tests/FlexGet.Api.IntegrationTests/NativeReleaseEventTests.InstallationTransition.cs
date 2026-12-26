using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S1D: the installation's transition from the Python library to native execution, through the
/// one management operation, with synthetic fixtures and the mocked daemon only.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private static void Operator(Harness h) => h.Settings[InstallationOperators.Setting] = JsonSerializer.Serialize(new[] { h.Owner });

    private static async Task<(HttpStatusCode Status, JsonElement Body)> InstallationTransition(Harness h, string action = "activate",
        string? acknowledge = null, bool statements = true)
    {
        using var response = await h.Client.PostAsJsonAsync("/api/management/installation/transition",
            new { action, pythonStopped = statements, backupsTaken = statements, confirm = true, acknowledgeSeenRemoval = acknowledge });
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<JsonElement> InstallationAuthority(Harness h) =>
        await h.Client.GetFromJsonAsync<JsonElement>("/api/management/installation");

    /// <summary>A manual addition nothing can classify, kept as Unknown by the user.</summary>
    private static async Task UnknownManual(Harness h, string name)
    {
        var plan = await PostOk(h, "/api/execution/manual/inspect", new { url = Magnet(name) + "&dn=" + name + ".Unclear" });
        plan = await PostOk(h, "/api/execution/manual/selection", new { planId = plan.GetProperty("id").GetString(), kind = "Unknown" });
        var receipt = await PostOk(h, "/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
        Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
    }

    private static string Error(JsonElement body) => body.GetProperty("error").GetString()!;

    /// <summary>An operator who may change the installation, from the next start on.</summary>
    private static async Task<Harness> Installation(string tasks = "", (string Title, bool Downloaded)[]? releases = null, string[]? series = null,
        Dictionary<string, string>? settings = null, Clock? clock = null, bool import = true)
    {
        var h = await Harness.Start(tasks: "tasks: {" + SeriesTasks + ", " + MovieTask + tasks + "}", releases: releases ?? [(A, true)], series: series,
            settings: settings, clock: clock, import: import, services: s => { s.RemoveAll<IImdbWatchlistSource>(); s.AddSingleton<IImdbWatchlistSource>(new MovieWatchlist()); });
        Operator(h);
        await h.Restart();
        return h;
    }

    /// <summary>After the transition: no library, configured or on disk.</summary>
    private static async Task RemovePython(Harness h)
    {
        h.Settings["FLEXGET_LEGACY_DB"] = "";
        File.Delete(h.Fixture.DatabasePath);
        await h.Restart();
    }

    [Fact]
    public async Task S1D_AnImportedInstallationTransitionsAndExecutesSeriesMoviesAndSchedulesWithoutPython()
    {
        await using var h = await Installation();
        Seen(h, 1, "movie_task", 0, ("imdb_id", "tt1000001"));
        Assert.Equal("legacy", (await InstallationAuthority(h)).GetProperty("authority").GetString());

        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        Assert.True(report.GetProperty("activated").GetBoolean());
        Assert.Equal("native", report.GetProperty("authority").GetString());
        Assert.StartsWith("sha256:", report.GetProperty("historicalSource").GetProperty("fingerprint").GetString());
        Assert.Equal(1, report.GetProperty("series").GetProperty("executable").GetInt32());
        Assert.Equal("imported", report.GetProperty("sharedHistory").GetProperty("seen").GetString());
        Assert.False(report.GetProperty("statements").GetProperty("verified").GetBoolean());

        await RemovePython(h);
        Assert.Equal("native", (await InstallationAuthority(h)).GetProperty("authority").GetString());
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        Movie(h, Downloaded, "tt1000001"); Movie(h, Wanted, "tt1000002");
        var movies = await RunTask(h, "movie_task", [Downloaded, Wanted]);
        Assert.Equal(("submitted", false), (Status(movies, Wanted), Status(movies, Downloaded) == "submitted"));
        // Duplicate prevention after the transition.
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));

        // Scheduled.
        foreach (var hosted in h.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<HostedScheduler>())
            await hosted.StopAsync(default);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(h.Fixture.YamlPath)));
        var due = DateTimeOffset.UtcNow.AddSeconds(-10);
        h.History.CreateSchedule(new("after", "fixture_task", h.Owner, true, 1, new IntervalTrigger(3600, due)), fingerprint);
        ScheduleGrantFixture.Authorize(h.History, h.Owner, "after");
        var before = due.AddMinutes(-1).UtcTicks;
        h.Sql(h.Ledger, $"UPDATE schedule_definitions SET created_ticks={before}; UPDATE schedule_revisions SET modified_ticks={before}; UPDATE schedule_grants SET created_ticks={before}");
        h.Feed.Titles = [Third];
        var occurrence = await h.Factory.Services.GetRequiredService<ITaskExecutionCoordinator>()
            .ExecuteScheduled(new(h.Owner), h.History.ClaimOccurrence(h.Owner, "after", 1, due, fingerprint), default);

        Assert.True(occurrence.State == ScheduleOccurrenceState.Finished, occurrence.State + " " + occurrence.Reason);
        Assert.Equal(3, Adds(h));
    }

    [Fact]
    public async Task S1D_AuthoritySurvivesRestartAndNoConfigurationChangeOrRollbackResumesTheLibraryAfterNativeAcquisitions()
    {
        await using var h = await Installation();
        var backup = h.Fixture.DatabasePath + ".s1d";
        File.Copy(h.Fixture.DatabasePath, backup);
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));

        // The library and its setting come back: the installation stays native.
        File.Copy(backup, h.Fixture.DatabasePath);
        h.Settings.Remove("FLEXGET_LEGACY_DB");
        await h.Restart();
        var authority = await InstallationAuthority(h);
        Assert.Equal(("native", "native"), (authority.GetProperty("authority").GetString(), authority.GetProperty("recorded").GetString()));
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        // A return to the library would lose what was acquired natively.
        var (status, refused) = await InstallationTransition(h, "rollback");
        Assert.Equal((HttpStatusCode.Conflict, "rollback-would-lose-native-acquisitions"), (status, Error(refused)));
        Assert.Equal(1, Adds(h));
    }

    [Fact]
    public async Task S1D_AnInterruptedActivationSuspendsExecutionAndARefusedOneReturnsToTheLibrary()
    {
        await using var h = await Installation();
        // A stop after the transition began: the ledger says activating.
        h.History.RecordInstallationAuthority(ExecutionHistoryStore.ActivatingAuthority, "test", "{}");
        await h.Restart();
        Assert.Equal(("suspended", "activation-not-finished"), ((await InstallationAuthority(h)).GetProperty("authority").GetString(), (await InstallationAuthority(h)).GetProperty("reason").GetString()));
        h.Feed.Titles = [Second];
        using (var plan = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" }))
            Assert.Contains("execution-authority-suspended", await plan.Content.ReadAsStringAsync());
        Assert.Equal(0, Adds(h));

        // Refused this time (statements missing are refused before anything), then refused inside: back to legacy.
        Assert.Equal(HttpStatusCode.BadRequest, (await InstallationTransition(h, statements: false)).Status);
        h.Sql(h.Fixture.DatabasePath, "DROP TABLE seen_field; CREATE TABLE seen_field(id INTEGER PRIMARY KEY, seen_entry_id INTEGER, field TEXT);");
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal((HttpStatusCode.Conflict, "transition-shared-history-incomplete"), (status, Error(refused)));
        Assert.Equal("legacy", (await InstallationAuthority(h)).GetProperty("authority").GetString());
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
    }

    [Fact]
    public async Task S1D_UnresolvedSubmissionsOrAPairingMismatchPreventActivation()
    {
        await using var h = await Installation();
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second], mode: "response-lost"), Second));
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal((HttpStatusCode.Conflict, "transition-unsafe:submissions-unresolved"), (status, Error(refused)));
        Assert.Null(h.History.InstallationAuthority());

        await using var other = await Installation();
        other.Factory.Services.GetRequiredService<StorePairing>().Verify();
        other.Sql(other.Ledger, "UPDATE installation_pairing SET checkpoint=checkpoint+5, pending=pending+5");
        (status, refused) = await InstallationTransition(other);
        Assert.Equal((HttpStatusCode.Conflict, "transition-unsafe:database-pairing-state-older-than-ledger"), (status, Error(refused)));
        Assert.Null(other.History.InstallationAuthority());
    }

    [Fact]
    public async Task S1D_AnIncompleteSeriesIsWithheldAloneAndTheInstallationTransitions()
    {
        await using var h = await Installation(series: ["Show", "Other"]);
        // A downloaded season pack: history this build does not support, for Other only.
        h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_seasons VALUES(1,'S01','ep',1,2); INSERT INTO season_releases VALUES(1,1,'720p hdtv h264',0,1,'Other.S01.720p','2020');");
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        var withheld = Assert.Single(report.GetProperty("withheld").EnumerateArray());
        Assert.Equal("Other", withheld.GetProperty("series").GetString());
        await RemovePython(h);
        var record = await RunTask(h, "fixture_task", [Second, Unrelated]);
        Assert.Equal(("submitted", "blocked"), (Status(record, Second), Status(record, Unrelated)));
    }

    [Fact]
    public async Task S1D_LostHistoricalSeenRecordsRefuseTheTransitionUntilExactlyThoseAreAcknowledged()
    {
        await using var h = await Installation();
        Seen(h, 1, "movie_task", 0, ("imdb_id", "tt1000001"));
        Seen(h, 2, "movie_task", 0, ("imdb_id", "tt1000002"));
        h.Import();
        // The older record is gone; the newest is still there.
        h.Sql(h.Fixture.DatabasePath, "DELETE FROM seen_field WHERE seen_entry_id=1; DELETE FROM seen_entry WHERE id=1");
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.StartsWith("transition-shared-history-regressed:missing-seen-records:1:seen-removal:", Error(refused));
        Assert.Equal("legacy", (await InstallationAuthority(h)).GetProperty("authority").GetString());
        // Another acknowledgement is not this one.
        Assert.Equal(HttpStatusCode.Conflict, (await InstallationTransition(h, acknowledge: "seen-removal:0000")).Status);
        var token = Error(refused)[Error(refused).IndexOf("seen-removal:", StringComparison.Ordinal)..];
        var (accepted, report) = await InstallationTransition(h, acknowledge: token);
        Assert.True(accepted == HttpStatusCode.OK, report.GetRawText());
        Assert.Equal(token, report.GetProperty("seenRemovalAcknowledged").GetString());
    }

    [Fact]
    public async Task S1D_LegacyAndNativeRetryCountsStayApart()
    {
        await using var h = await Installation(RetryTask);
        var past = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO failed VALUES(1,'{Second}','{Magnet(Second)}',2,'{past}');" +
            $"INSERT INTO failed VALUES(2,'{Third}','{Magnet(Third)}',2,'{past}');");
        h.Import();
        // Legacy: the library holds its own count; the native one counts native failures alone, as before.
        Assert.Equal("failed", Status(await RunTask(h, "retry_task", [Second], mode: "add-refused"), Second));
        Assert.Equal(1, Assert.Single(h.Store.Read(h.Owner).Failures).Count);
        // Native: the count continues from the imported history.
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        Assert.Equal("failed", Status(await RunTask(h, "retry_task", [Third], mode: "add-refused"), Third));
        Assert.Equal(3, h.Store.Read(h.Owner).Failures.Single(f => f.Title == Third).Count);
    }

    [Fact]
    public async Task S1D_ManualAcquisitionsKeepTheirProtectionAndUnknownOnesAreReported()
    {
        await using var h = await Installation(series: ["Show", "Other"]);
        // Before the transition: an established episode, and one nothing could classify.
        Assert.Equal("submitted", (await Manual(h, "Show.S01E02.1080p.WEB-DL.x264-MAN")).GetProperty("entries")[0].GetProperty("status").GetString());
        await UnknownManual(h, "unknown");
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        Assert.Single(report.GetProperty("acquisitions").GetProperty("unattributedManual").EnumerateArray());
        Assert.Single(report.GetProperty("acquisitions").GetProperty("establishedManual").EnumerateArray());
        await RemovePython(h);
        // The unknown one still withholds the series conservatively until resolved.
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Third]), Third));
        // Resolved as concerning no series through the existing recovery disposition, the episode stays protected.
        Grant(h);
        await Decide(h, "manual-submission", "unrelated");
        var record = await RunTask(h, "fixture_task", [Second, Third]);
        Assert.False(Status(record, Second) == "submitted");
        Assert.True(Status(record, Third) == "submitted", Entry(record, Third).GetRawText() + string.Join(",", Issues(await Simulate(h, Third), Third)));
        // A new unclassifiable manual addition under native authority withholds no series.
        await UnknownManual(h, "later");
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Fourth]), Fourth));
    }

    [Fact]
    public async Task S1D_ConfigurationIsEditedAndUsedWithoutThePythonLibrary()
    {
        await using var h = await Installation(settings: new()
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(Path.GetTempPath(), "flexget-s1d-" + Guid.NewGuid().ToString("N"))
        });
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var yaml = File.ReadAllText(h.Fixture.YamlPath) + "\n";
        using var content = new StringContent(yaml, Encoding.UTF8, "text/plain");
        using var saved = await h.Client.PutAsync("/api/management/configuration", content);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var read = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/configuration");
        Assert.Equal(yaml, read.GetProperty("yaml").GetString());
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
    }

    [Fact]
    public async Task S1D_AnUncertainNativeSubmissionIsReconciledAndStaysProtectedAcrossRestart()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var lost = await RunTask(h, "fixture_task", [Second], mode: "response-lost");
        Assert.NotEqual("submitted", Status(lost, Second));
        await h.Restart();
        // Restart recovery keeps it uncertain and protected; reconciliation finds it at the daemon.
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        using (var reconciled = await h.Client.PostAsync("/api/execution/history/" + lost.GetProperty("id").GetString() + "/reconcile", null))
            Assert.True(reconciled.IsSuccessStatusCode, await reconciled.Content.ReadAsStringAsync());

        await h.Restart();
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Third]), Third));
        Assert.Equal(2, Adds(h));
    }
}
