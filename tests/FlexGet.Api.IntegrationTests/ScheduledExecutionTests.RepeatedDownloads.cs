using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>The execution guard applies to a scheduled run with a standing grant as well.</summary>
public sealed partial class ScheduledExecutionTests
{
    // S01E01 downloaded twice in 720p. The 1080p of the feed is an upgrade, which the task
    // allows: Python accepts it, and before the evaluator correction .NET decided nothing.
    private static void SeedRepeatedDownloads(Harness h)
    {
        using var db = new SqliteConnection($"Data Source={h.Fixture.DatabasePath};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep');
            INSERT INTO episode_releases VALUES(1,1,'720p',0,1),(2,1,'720p',1,1);
            """;
        command.ExecuteNonQuery();
    }

    private static void AuthorizeRepeatedDownloads(Harness h, bool enabled) =>
        h.Factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_REPEATED_DOWNLOAD_EXECUTION_ENABLED"] = enabled ? "true" : "false";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScheduledRunFollowsTheRepeatedDownloadSetting(bool enabled)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        SeedRepeatedDownloads(h);
        if (enabled) AuthorizeRepeatedDownloads(h, true);

        var result = await h.Execute(h.Claim());

        // The occurrence finishes either way: a withheld entry is not an uncertain outcome.
        Assert.Equal(ScheduleOccurrenceState.Finished, result.State);
        var receipt = h.Store.Get("owner", result.ExecutionId!)!;
        var entry = Assert.Single(receipt.Entries);
        Assert.Equal(("accepted", enabled ? "submitted" : "blocked"), (entry.Decision, entry.Status));
        Assert.Contains(entry.Provenance!, line => line == "execution-policy:repeated-download-history:" + (enabled ? "authorized" : "withheld"));
        Assert.Equal((enabled ? 1 : 0, enabled ? 1 : 0), (h.Acquirer.Calls, rpc.Adds));
        if (!enabled)
        {
            Assert.Equal(("repeated-download-history-withheld", "partial"), (entry.Reason, receipt.Status));
        }
    }

    [Fact]
    public async Task ALaterOccurrenceCannotGetPastTheSettingByRetrying()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        SeedRepeatedDownloads(h);
        await h.Execute(h.Claim());

        ScheduleOccurrence Next()
        {
            h.Clock.Now = h.Clock.Now.AddHours(1);
            return h.Execute(h.Store.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, h.Fingerprint)).GetAwaiter().GetResult();
        }
        var second = Next();
        Assert.Equal("blocked", h.Store.Get("owner", second.ExecutionId!)!.Entries[0].Status);
        Assert.Equal(0, rpc.Adds);

        // Once authorized, the same schedule submits it, exactly once.
        AuthorizeRepeatedDownloads(h, true);
        Assert.Equal("submitted", h.Store.Get("owner", Next().ExecutionId!)!.Entries[0].Status);
        Assert.Equal("filtered-out", h.Store.Get("owner", Next().ExecutionId!)!.Entries[0].Status);
        Assert.Equal(1, rpc.Adds);
    }

    // The repeated download belongs to Show; Other has no history at all.
    private static void SeedAffectedTask(Harness h)
    {
        SeedRepeatedDownloads(h);
        using (var db = new SqliteConnection($"Data Source={h.Fixture.DatabasePath};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "INSERT INTO series(id,name,name_lower,identified_by) VALUES(2,'Other','other','ep')";
            command.ExecuteNonQuery();
        }
        File.WriteAllText(h.Fixture.YamlPath,
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}, {Other: {identified_by: ep}}]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
        h.Feed.Xml = "<rss version='2.0'><channel><title>Fixture</title>" +
            "<item><title>Show S01E01 1080p</title><link>magnet:?xt=urn:btih:" + new string('a', 40) + "</link></item>" +
            "<item><title>Other S01E01 720p</title><link>magnet:?xt=urn:btih:" + new string('b', 40) + "</link></item></channel></rss>";
    }

    [Fact]
    public async Task ManualAndScheduledExecutionRestrictTheSameEntries()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        SeedAffectedTask(h);
        static (string, string, string, string)[] Outcomes(ExecutionRecord record) =>
            record.Entries.Select(e => (e.Id, e.Decision, e.Status, e.Reason)).ToArray();

        var manual = h.Coordinator.Plan("owner", "fixture_task", null, default);
        var occurrence = await h.Execute(h.Claim());
        var scheduled = h.Store.Get("owner", occurrence.ExecutionId!)!;

        Assert.Equal(ScheduleOccurrenceState.Finished, occurrence.State);
        Assert.Equal(Outcomes(manual), Outcomes(scheduled));
        Assert.All(scheduled.Entries, e => Assert.Equal(("accepted", "blocked", "repeated-download-history-withheld"), (e.Decision, e.Status, e.Reason)));
        var confirmed = await h.Coordinator.Execute("owner", manual.Id, default);
        Assert.Equal(Outcomes(scheduled), Outcomes(confirmed));
        Assert.Equal((0, 0), (h.Acquirer.Calls, rpc.Adds));

        AuthorizeRepeatedDownloads(h, true);
        Assert.Equal(["eligible", "eligible"], h.Coordinator.Plan("owner", "fixture_task", null, default).Entries.Select(e => e.Status));
        h.Clock.Now = h.Clock.Now.AddHours(1);
        var next = await h.Execute(h.Store.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, h.Fingerprint));
        Assert.Equal(["submitted", "submitted"], h.Store.Get("owner", next.ExecutionId!)!.Entries.Select(e => e.Status));
        Assert.Equal(["filtered-out", "filtered-out"], h.Coordinator.Plan("owner", "fixture_task", null, default).Entries.Select(e => e.Status));
        Assert.Equal(2, rpc.Adds);
    }
}
