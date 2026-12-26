using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduledExecutionTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("missing-yaml")]
    [InlineData("invalid-yaml")]
    [InlineData("changed-yaml")]
    [InlineData("removed-task")]
    [InlineData("denied")]
    [InlineData("revoked")]
    [InlineData("uncertain")]
    [InlineData("existing")]
    [InlineData("production-authorization")]
    public async Task HostedDiscoveryUsesRealCoordinatorAndPreservesAuthorizationAndRemoteIdempotency(string scenario)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        using var h = new Harness(rpc, productionAuthorization: scenario == "production-authorization");
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true",
            "transmission: true, notify: {task: {via: [{email: {}}]}}"));
        var dispatcher = new ScheduleDispatcher((IScheduleDiscovery)h.Store, h.Store, h.Coordinator, h.Store,
            new ScheduleEvaluator(), h.Clock, NullLogger<ScheduleDispatcher>.Instance);
        dispatcher.StartObservation();
        var fingerprint = h.Fingerprint;
        h.Store.CreateSchedule(new("schedule", "fixture_task", "owner", true, 1, new IntervalTrigger(60, h.Clock.Now)), fingerprint);
        if (scenario != "production-authorization") ScheduleGrantFixture.Authorize(h.Store, "owner", "schedule");
        if (scenario == "missing-yaml") File.Delete(h.Fixture.YamlPath);
        if (scenario == "invalid-yaml") File.WriteAllText(h.Fixture.YamlPath, "tasks: {");
        if (scenario == "changed-yaml") File.AppendAllText(h.Fixture.YamlPath, "\n# changed");
        if (scenario == "removed-task") File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("fixture_task:", "other_task:"));
        if (scenario == "denied") h.Authorization.Allowed = false;
        if (scenario == "revoked") h.Authorization.Revoke = true;
        if (scenario == "uncertain") rpc.FailAfterAdd = true;
        h.Clock.Now += TimeSpan.FromSeconds(60);
        if (scenario == "existing") h.Store.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, fingerprint);
        await dispatcher.PollAsync(default);
        string id = $"occ2-schedule:{h.Clock.Now.UtcTicks}";
        var occurrence = h.Store.GetOccurrence("owner", id)!;
        if (scenario is "success" or "uncertain")
        {
            Assert.Equal(scenario == "success" ? ScheduleOccurrenceState.Finished : ScheduleOccurrenceState.ReconciliationRequired, occurrence.State);
            Assert.Equal(1, rpc.Adds); Assert.Equal(1, h.Acquirer.Calls);
            // M6 does not announce an uncertain submission as a confirmed download.
            Assert.Equal(scenario == "success" ? 1 : 0, h.Notifier.Calls);
            Assert.Single(h.Store.List("owner"));
        }
        else
        {
            Assert.Null(occurrence.ExecutionId); Assert.Equal(0, rpc.Adds); Assert.Equal(0, h.Acquirer.Calls); Assert.Equal(0, h.Notifier.Calls);
            Assert.Equal(scenario == "existing" ? ScheduleOccurrenceState.Claimed : scenario == "changed-yaml" ? ScheduleOccurrenceState.Skipped : ScheduleOccurrenceState.Blocked, occurrence.State);
        }
        int adds = rpc.Adds, notifications = h.Notifier.Calls;
        h.Clock.Now += TimeSpan.FromSeconds(10); await dispatcher.PollAsync(default);
        Assert.Equal(adds, rpc.Adds); Assert.Equal(notifications, h.Notifier.Calls);
        Assert.Equal(occurrence, h.Store.GetOccurrence("owner", id));
    }
}
