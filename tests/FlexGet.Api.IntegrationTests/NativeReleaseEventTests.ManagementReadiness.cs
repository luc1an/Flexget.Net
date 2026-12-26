using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    private static async Task<JsonElement> Diagnostic(Harness h, string path)
    {
        using var response = await h.Client.GetAsync("/api/management/" + path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(h.Fixture.DirectoryPath, text);
        Assert.DoesNotContain("PRIVATE_FEED_TOKEN", text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static JsonElement Assessment(JsonElement report, string name = "fixture_task") =>
        report.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("name").GetString() == name).GetProperty("assessment");

    [Theory]
    [InlineData("mounted")]
    [InlineData("removed")]
    [InlineData("obsolete")]
    [InlineData("locked")]
    public async Task S4B4_NativeManagementUsesApplicableOwnerHistoryWithoutOpeningPython(string source)
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        if (source == "removed") await RemovePython(h);
        if (source == "obsolete") File.WriteAllText(h.Fixture.DatabasePath, "obsolete unreadable Python history");
        // Exclusive access proves neither snapshots, hashing nor SQLite opens touch this source.
        using var locked = source == "locked" ? new FileStream(h.Fixture.DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var before = h.Rows(h.State, "SELECT * FROM native_series");
        var status = await Diagnostic(h, "status");
        Assert.Equal("native", status.GetProperty("installationAuthority").GetString());
        Assert.Equal("available", status.GetProperty("nativeHistoryStatus").GetString());
        Assert.Equal("not-required", status.GetProperty("legacyDatabaseStatus").GetString());
        Assert.True(status.GetProperty("historyAvailable").GetBoolean());
        var report = await Diagnostic(h, "readiness");
        var assessment = Assessment(report);
        Assert.Equal("available", assessment.GetProperty("history").GetString());
        Assert.Equal("runtime-validation-required", assessment.GetProperty("overall").GetString());
        Assert.Equal(1, assessment.GetProperty("series").GetProperty("usable").GetInt32());
        Assert.Equal("not-assessed", Assessment(report, "movie_task").GetProperty("history").GetString());
        Assert.Equal(before, h.Rows(h.State, "SELECT * FROM native_series"));
        Assert.Empty(h.Daemon.Calls); Assert.Equal(0, h.Acquirer.Calls);
        var evaluation = await Simulate(h, Second);
        Assert.DoesNotContain(Issues(evaluation, Second), code => code?.StartsWith("native-history-", StringComparison.Ordinal) == true);
        Assert.Equal("accepted", evaluation.GetProperty("entries")[0].GetProperty("decision").GetString());
        Assert.Empty(h.Daemon.Calls); Assert.Equal(0, h.Acquirer.Calls);
        using var scope = h.Factory.Services.CreateScope();
        Assert.All(scope.ServiceProvider.GetRequiredService<TaskReadinessEvaluator>().Evaluate(default).Tasks, t => Assert.Null(t.Assessment));
    }

    [Fact]
    public async Task S4B4_LegacyDiagnosticsAndSupportedRollbackStillUseLegacyStorage()
    {
        await using var h = await Installation();
        Assert.Equal("available-read-only", (await Diagnostic(h, "status")).GetProperty("legacyDatabaseStatus").GetString());
        Assert.Equal("available", Assessment(await Diagnostic(h, "readiness")).GetProperty("history").GetString());
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        Assert.Equal("available", Assessment(await Diagnostic(h, "readiness")).GetProperty("history").GetString());
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h, "rollback")).Status);
        Assert.Equal("available-read-only", (await Diagnostic(h, "status")).GetProperty("legacyDatabaseStatus").GetString());
        Assert.Equal("available", Assessment(await Diagnostic(h, "readiness")).GetProperty("history").GetString());
    }

    [Fact]
    public async Task S4B4_OtherOwnerCannotReadNativeEvidence()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", "other-account", h.History.IntentWatermark());
        var status = await Diagnostic(h, "status");
        Assert.Equal("owner-restricted", status.GetProperty("nativeHistoryStatus").GetString());
        Assert.False(status.GetProperty("historyAvailable").GetBoolean());
        var assessment = Assessment(await Diagnostic(h, "readiness"));
        Assert.Equal("unavailable", assessment.GetProperty("history").GetString());
        Assert.Equal(JsonValueKind.Null, assessment.GetProperty("series").ValueKind);
    }

    [Fact]
    public async Task S4B4_PartialHistoryAndNewRegistrationNeverBecomeEmptyHistory()
    {
        await using var h = await Installation(series: ["Show", "Other"]);
        h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_seasons VALUES(1,'S01','ep',1,2); INSERT INTO season_releases VALUES(1,1,'720p hdtv h264',0,1,'Other.S01.720p','2020');");
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var assessment = Assessment(await Diagnostic(h, "readiness"));
        Assert.Equal("partial", assessment.GetProperty("history").GetString());
        Assert.Equal(1, assessment.GetProperty("series").GetProperty("withheld").GetInt32());
        h.Store.RegisterSeries(h.Owner, "Fresh");
        File.AppendAllText(h.Fixture.YamlPath, "\n");
        var yaml = File.ReadAllText(h.Fixture.YamlPath).Replace("series: [", "series: [Fresh, ");
        File.WriteAllText(h.Fixture.YamlPath, yaml);
        assessment = Assessment(await Diagnostic(h, "readiness"));
        Assert.Equal("partial", assessment.GetProperty("history").GetString());
        Assert.Equal(0, assessment.GetProperty("series").GetProperty("new").GetInt32());
        Assert.Equal(2, assessment.GetProperty("series").GetProperty("withheld").GetInt32());
        Assert.Empty(h.Daemon.Calls);
    }

    [Fact]
    public async Task S4B4_RepeatedDownloadedQualityIsReportedWithoutAcquiring()
    {
        await using var h = await Installation(releases: [(A, true), (B, true)]);
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var assessment = Assessment(await Diagnostic(h, "readiness"));
        Assert.True(assessment.GetProperty("series").GetProperty("repeatedDownloads").GetBoolean());
        Assert.Equal("limited", assessment.GetProperty("overall").GetString());
        Assert.Empty(h.Daemon.Calls);
    }

    [Theory]
    [InlineData("seen: true", "not-assessed")]
    [InlineData("seen: false, retry_failed: false", "not-required")]
    public async Task S4B4_SharedHistoryAndNoHistoryTasksRemainDistinct(string plugins, string expected)
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        File.WriteAllText(h.Fixture.YamlPath, "tasks: {fixture_task: {rss: 'https://fixture.invalid/feed', transmission: true, " + plugins + "}}");
        var assessment = Assessment(await Diagnostic(h, "readiness"));
        Assert.Equal(expected, assessment.GetProperty("history").GetString());
        Assert.NotEqual("ready", assessment.GetProperty("overall").GetString());
    }

    [Theory]
    [InlineData("status")]
    [InlineData("readiness")]
    public async Task S4B4_ManagementDiagnosticsRequireAuthentication(string path)
    {
        await using var h = await Installation();
        using var client = h.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/management/" + path)).StatusCode);
    }
    [Theory]
    [InlineData("missing")]
    [InlineData("unsupported")]
    public async Task S4B4_UnavailableSharedEvidenceIsNeverAssumedEmpty(string evidence)
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        h.Sql(h.State, evidence == "missing" ? "DELETE FROM native_shared_history" : "UPDATE native_shared_history SET seen_state='unsupported'");
        var assessment = Assessment(await Diagnostic(h, "readiness"), "movie_task");
        Assert.Equal("unavailable", assessment.GetProperty("history").GetString());
        Assert.Equal("blocked", assessment.GetProperty("overall").GetString());
    }

    [Fact]
    public async Task S4B4_StaticBaselineAssessmentIsExplicitlyUnassessedAndDoesNotOpenPython()
    {
        await using var h = await BaselineHarness();
        var p = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "s4b4-baseline", true), default);
        h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", h.Owner, h.History.IntentWatermark());
        File.WriteAllText(h.Fixture.YamlPath, "tasks: {fixture_task: {rss: 'https://fixture.invalid/feed', series: [Fresh], seen: false, retry_failed: false, transmission: true}}");
        using var locked = new FileStream(h.Fixture.DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var assessment = Assessment(await Diagnostic(h, "readiness"));
        Assert.Equal("not-assessed", assessment.GetProperty("history").GetString());
        Assert.Contains("native-history-requires-entry-or-baseline-validation", assessment.GetProperty("limitations").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task S4B4_DiagnosticsPreservePersistentFilesCancellationAndSourceLeases()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var files = new[] { h.State, h.Ledger, h.Fixture.YamlPath }.Concat(Directory.GetFiles(h.Fixture.DirectoryPath, "*.sqlite")).Distinct().ToArray();
        static string Hash(string file)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        }
        string[] Contents(string file) => h.Rows(file, "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")
            .SelectMany(table => h.Rows(file, "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\"")
                .Select(row => table + ":" + row)).ToArray();
        var before = files.ToDictionary(f => f, Hash);
        var rows = files.Where(f => f.EndsWith(".sqlite", StringComparison.Ordinal)).ToDictionary(f => f, Contents);
        for (var i = 0; i < 2; i++) { await Diagnostic(h, "status"); await Diagnostic(h, "readiness"); }
        foreach (var f in files) Assert.Equal(before[f], Hash(f));
        foreach (var f in rows.Keys) Assert.Equal(rows[f], Contents(f));
        using var scope = h.Factory.Services.CreateScope();
        var evaluator = scope.ServiceProvider.GetRequiredService<TaskReadinessEvaluator>();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => evaluator.Evaluate(cancelled.Token, assess: true, owner: h.Owner));
        // Synchronous lightweight scheduling may already hold this thread-affine lease.
        using var held = h.Factory.Services.GetRequiredService<ImportedSources>().Acquire();
        Assert.All(evaluator.Evaluate(default, held.ConfigurationPath).Tasks, t => Assert.Null(t.Assessment));
    }

}
