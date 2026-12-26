using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>Feed order selection and propers in scheduled runs, beside the manual plan.</summary>
public sealed partial class ScheduledExecutionTests
{
    private static string SeriesFeed(params (string Title, char Hash)[] items) => "<rss version='2.0'><channel><title>Fixture</title>" +
        string.Concat(items.Select(item => "<item><title>" + item.Title + "</title><link>magnet:?xt=urn:btih:" + new string(item.Hash, 40) + "</link></item>")) +
        "</channel></rss>";

    [Fact]
    public async Task AScheduledRunTakesTheNextReleaseAfterAContentRejection()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        // The torrent of the web address holds an .mkv, which the filter of this task refuses.
        // A magnet has no file list and passes a filter that is not strict.
        File.WriteAllText(h.Fixture.YamlPath,
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}], content_filter: {require: ['*.avi']}}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
        h.Feed.Xml = "<rss version='2.0'><channel><title>Fixture</title>" +
            "<item><title>Show S01E01 720p</title><link>https://fixture.invalid/rejected</link></item>" +
            "<item><title>Show S01E01 1080p</title><link>magnet:?xt=urn:btih:" + new string('d', 40) + "</link></item></channel></rss>";
        var manual = h.Coordinator.Plan("owner", "fixture_task", null, default);
        Assert.Equal(["eligible", "filtered-out"], manual.Entries.Select(e => e.Status));

        var occurrence = await h.Execute(h.Claim());

        Assert.Equal(ScheduleOccurrenceState.Finished, occurrence.State);
        var receipt = h.Store.Get("owner", occurrence.ExecutionId!)!;
        Assert.Equal(["filtered-out", "submitted"], receipt.Entries.Select(e => e.Status));
        // A scheduled receipt attributes the fallback as a manual one does.
        Assert.Equal(("attempted", "E1"), (receipt.Entries[1].Fallback, receipt.Entries[1].FallbackFor));
        Assert.Equal(5, receipt.ContentFallback!.MaxRounds);
        Assert.Equal((2, 1), (h.Acquirer.Calls, rpc.Adds));
    }

    [Theory]
    [InlineData("720p", "1080p")]
    [InlineData("1080p", "720p")]
    public async Task AScheduledRunSelectsTheFirstReleaseThenItsProperOnce(string first, string second)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        File.WriteAllText(h.Fixture.YamlPath,
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
        h.Feed.Xml = SeriesFeed(($"Show S01E01 {first}", 'a'), ($"Show S01E01 {second}", 'b'));
        var manual = h.Coordinator.Plan("owner", "fixture_task", null, default);
        Assert.Equal(["eligible", "filtered-out"], manual.Entries.Select(e => e.Status));

        var occurrence = await h.Execute(h.Claim());
        var scheduled = h.Store.Get("owner", occurrence.ExecutionId!)!;
        Assert.Equal(["submitted", "filtered-out"], scheduled.Entries.Select(e => e.Status));

        h.Feed.Xml = SeriesFeed(($"Show S01E01 PROPER {first}", 'c'));
        foreach (var expected in new[] { "submitted", "filtered-out" })
        {
            h.Clock.Now = h.Clock.Now.AddHours(1);
            var next = await h.Execute(h.Store.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, h.Fingerprint));
            Assert.Equal(ScheduleOccurrenceState.Finished, next.State);
            Assert.Equal(expected, Assert.Single(h.Store.Get("owner", next.ExecutionId!)!.Entries).Status);
            // What an operator is shown for a recovery counts the claim of the episode too.
            var reserved = h.Store.ListRecoveryReservations("owner", next.Id);
            if (expected == "submitted") Assert.Equal(2, Assert.Single(reserved).IdentityCount);
            else Assert.Empty(reserved);
        }

        Assert.Equal(2, rpc.Adds);
        Assert.Equal("filtered-out", Assert.Single(h.Coordinator.Plan("owner", "fixture_task", null, default).Entries).Status);
    }

    /// <summary>"Show" is in the library, "Broken" is twice and "Fresh" is not.</summary>
    [Fact]
    public async Task AScheduledRunWithholdsOnlyTheUnusableSeriesAndTakesANewOne()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={h.Fixture.DatabasePath};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "INSERT INTO series VALUES(40,'Broken','broken','ep',NULL); INSERT INTO series VALUES(41,'Broken','broken','ep',NULL)";
            command.ExecuteNonQuery();
        }
        File.WriteAllText(h.Fixture.YamlPath,
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}, Broken, Fresh]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
        h.Feed.Xml = SeriesFeed(("Broken S01E01 720p", 'a'), ("Show S01E01 720p", 'b'), ("Fresh S01E01 720p", 'c'));

        var occurrence = await h.Execute(h.Claim());

        var receipt = h.Store.Get("owner", occurrence.ExecutionId!)!;
        Assert.Equal(["blocked", "submitted", "submitted"], receipt.Entries.Select(e => e.Status));
        Assert.Equal("legacy-series-identity-ambiguous", receipt.Entries[0].Reason);
        Assert.Equal("partial", receipt.Status);
        Assert.Equal(2, rpc.Adds);
    }

    [Fact]
    public async Task AScheduledRunPassesOverAnUnusableItem()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        File.WriteAllText(h.Fixture.YamlPath,
            "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep}}]}}\n" +
            "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}}");
        h.Feed.Xml = SeriesFeed(("Show S01E01 720p", 'a')).Replace("<channel><title>Fixture</title>",
            "<channel><title>Fixture</title><item><title>Show S01E02 720p</title></item>");

        var occurrence = await h.Execute(h.Claim());

        var receipt = h.Store.Get("owner", occurrence.ExecutionId!)!;
        Assert.Equal([("blocked", "entry-url-missing"), ("submitted", "transmission-confirmed")], receipt.Entries.Select(e => (e.Status, e.Reason)));
        Assert.Equal(1, rpc.Adds);
    }
}
