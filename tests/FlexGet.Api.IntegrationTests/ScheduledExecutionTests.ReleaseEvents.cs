using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>A scheduled run behaves the same whether or not release events are observed.</summary>
public sealed partial class ScheduledExecutionTests
{
    private sealed class Unobserved(NativeStateStore state, IExecutionHistoryStore history, ILogger<ReleaseEvents> logger)
        : ReleaseEvents(state, history, logger)
    {
        internal override void Discovered(string owner, string executionId, ExecutionCapture capture) { }
        internal override void Project(string owner) { }
    }

    private static async Task<(string[] Outcome, int Observations, int Events)> ScheduledOutcome(bool observed, bool uncertain)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        using var h = new Harness(rpc, services: observed ? null : s =>
        {
            s.RemoveAll<ReleaseEvents>(); s.AddSingleton<ReleaseEvents, Unobserved>();
        });
        rpc.FailAfterAdd = uncertain;

        var result = await h.Execute(h.Claim());

        var receipt = h.Store.Get("owner", result.ExecutionId!)!;
        string[] outcome = [result.State.ToString(), receipt.Status,
            .. receipt.Entries.Select(e => $"{e.Decision}|{e.Status}|{e.Reason}|{e.InfoHash}"),
            .. h.Store.SubmissionIntents("owner").Select(i => $"{i.State}|{i.Provenance}|{i.Episode}"),
            $"{rpc.Adds}|{rpc.Reads}|{h.Acquirer.Calls}"];
        var state = h.Factory.Services.GetRequiredService<NativeStateStore>();
        return (outcome, ((IReleaseLedger)h.Store).Observations("owner", 0, 100).Count, state.ReleaseEvents("owner").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScheduledRunIsTheSameWithAndWithoutReleaseObservation(bool uncertain)
    {
        var without = await ScheduledOutcome(false, uncertain);
        var with = await ScheduledOutcome(true, uncertain);

        Assert.Equal(without.Outcome, with.Outcome);
        Assert.Equal((0, 0), (without.Observations, without.Events));
        Assert.True(with.Observations > 0 && with.Events >= with.Observations);
    }
}
