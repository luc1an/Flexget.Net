using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S2C_NativeActivationExecutionAndSchedulingNeedNoValidationOrOperationalDatabase(bool existing)
    {
        using var fixture = new ApiFixture();
        var path = Path.Combine(fixture.DirectoryPath, "operations.sqlite");
        if (existing)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            // Deliberately unsupported: current code must not even open it for compatibility.
            command.CommandText = "CREATE TABLE ops_schema(version INTEGER); INSERT INTO ops_schema VALUES(999); CREATE TABLE ops_sessions(value TEXT); INSERT INTO ops_sessions VALUES('historical-review'); CREATE TABLE ops_executions(value TEXT); INSERT INTO ops_executions VALUES('historical-execution')";
            command.ExecuteNonQuery();
        }
        var before = existing ? SHA256.HashData(File.ReadAllBytes(path)) : null;
        await using var h = await Installation(settings: Logged(("FLEXGET_OPERATIONS_DB", path), ("FLEXGET_VALIDATION_MIN_DAYS", "365")));
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        await RemovePython(h);
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        h.Feed.Titles = ["Show.S01E08.720p.HDTV.x264-GRP"];
        Assert.Equal(ScheduleOccurrenceState.Finished, (await Scheduled(h, "s2c", "fixture_task")).State);
        Assert.NotEmpty(Coded(h, "Task.Completed"));
        Assert.NotEmpty(Coded(h, "Feed.Captured"));
        Assert.NotEmpty(Coded(h, "Submission.Confirmed"));
        foreach (var type in new[] { "OperationalStore", "OperationalValidationService", "OperationalAssessment", "OperationalHeartbeat" })
            Assert.Null(typeof(Program).Assembly.GetType("FlexGet.Api.Operations." + type));
        foreach (var route in new[] { "", "/sessions/OVexample", "/sessions/OVexample/assessment", "/sessions/OVexample/report", "/filesystem", "/series" })
        {
            using var removed = await h.Client.GetAsync("/api/management/operational-validation" + route);
            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        }
        foreach (var route in new[] { "/sessions", "/sessions/OVexample/approve", "/sessions/OVexample/verifications", "/verifications/OVexample/revoke" })
        {
            using var removed = await h.Client.PostAsJsonAsync("/api/management/operational-validation" + route, new { confirm = true });
            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        }
        Assert.False(File.Exists(Path.Combine(h.Fixture.DirectoryPath, "operations.sqlite")));
        Assert.Equal(existing, File.Exists(path));
        if (existing) Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public async Task S2C_FilesystemDiagnosticsRetainTheirAuthorizationAndNoStoreBoundary()
    {
        await using var h = await Harness.Start();
        using var denied = await h.Client.GetAsync("/api/management/filesystem-dependencies");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Grant(h);
        using var allowed = await h.Client.GetAsync("/api/management/filesystem-dependencies");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("no-store", allowed.Headers.CacheControl!.ToString());
    }


    [Fact]
    public async Task S2C_ActualFilesystemRulesStillWithholdAnOtherwiseEligibleEpisode()
    {
        await using var control = await Harness.Start(releases: [(B, false)]);
        await using var guarded = await Harness.Start(releases: [(B, false)], plugins: ", exists_series: /configured/series");
        var ordinary = await PlanOnly(control, Second);
        var missingMount = await PlanOnly(guarded, Second);
        Assert.Equal("eligible", ordinary.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.NotEqual("eligible", missingMount.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.DoesNotContain(guarded.Daemon.Calls, call => call.StartsWith("add:", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(guarded.Fixture.DirectoryPath, "operations.sqlite")));
    }

}
