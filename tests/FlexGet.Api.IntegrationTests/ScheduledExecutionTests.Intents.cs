using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>The intents of task executions, through the real coordinator and simulation.</summary>
public sealed partial class ScheduledExecutionTests
{
    private static string FeedOf(string title) => "<rss version='2.0'><channel><title>Fixture</title><item><title>" + title +
        "</title><link>https://fixture.invalid/e1</link></item></channel></rss>";

    [Theory]
    [InlineData("Show S01E01 1080p", 0)]
    [InlineData("Show  S01E01 PROPER 1080p", 1)]
    [InlineData("show.s01e01.1080p-GRP", 0)]
    public async Task ATaskIntentCarriesTheDecidedReleaseAndTheExactTitle(string title, int proper)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        h.Feed.Xml = FeedOf(title);
        var plan = h.Coordinator.Plan("owner", "fixture_task", null, default);
        Assert.Empty(h.Store.SubmissionIntents("owner"));

        var receipt = await h.Coordinator.Execute("owner", plan.Id, default);
        await h.Coordinator.Execute("owner", plan.Id, default);

        Assert.Equal("submitted", receipt.Entries[0].Status);
        var intent = Assert.Single(h.Store.SubmissionIntents("owner"));
        Assert.Equal((receipt.Id, "E1", "task", "handed-off", "added"),
            (intent.ExecutionId, intent.EntryId, intent.Kind, intent.State, intent.Provenance));
        Assert.Equal(("Show", "S01E01", "1080p", proper), (intent.ConfiguredSeries, intent.Episode, intent.Quality, intent.ProperCount));
        Assert.Equal(ReleaseIdentity.Digest(title), intent.TitleDigest);
        Assert.Equal(receipt.Entries[0].InfoHash, intent.Hash);
        // A second plan rejects the release as downloaded and records nothing.
        var again = h.Coordinator.Plan("owner", "fixture_task", null, default);
        Assert.Equal("filtered-out", again.Entries[0].Status);
        await h.Coordinator.Execute("owner", again.Id, default);
        Assert.Single(h.Store.SubmissionIntents("owner"));
        Assert.Equal(1, rpc.Adds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScheduledRunUsesTheSameIntentLifecycle(bool lost)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        rpc.FailAfterAdd = lost;
        var claim = h.Claim();

        var occurrence = await h.Execute(claim);
        await Assert.ThrowsAsync<ExecutionProblem>(() => h.Execute(claim));

        var intent = Assert.Single(h.Store.SubmissionIntents("owner"));
        Assert.Equal(occurrence.ExecutionId, intent.ExecutionId);
        Assert.Equal((lost ? "uncertain" : "handed-off", lost ? null : "added"), (intent.State, intent.Provenance));
        Assert.Equal(("task", "Show", "S01E01", 0), (intent.Kind, intent.ConfiguredSeries, intent.Episode, intent.ProperCount));
        Assert.Equal(lost ? ScheduleOccurrenceState.ReconciliationRequired : ScheduleOccurrenceState.Finished, occurrence.State);
        Assert.Equal(1, rpc.Adds);
    }

    [Fact]
    public async Task ARevokedGrantLeavesNoIntent()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var claim = h.Claim();
        h.Authorization.Allowed = false;

        var occurrence = await h.Execute(claim);

        Assert.Equal(ScheduleOccurrenceState.Blocked, occurrence.State);
        Assert.Empty(h.Store.SubmissionIntents("owner"));
        Assert.Equal(0, rpc.Adds);
    }
}
