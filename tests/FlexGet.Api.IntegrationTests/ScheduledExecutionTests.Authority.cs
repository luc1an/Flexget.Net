using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>Scheduled execution under store pairing, and per-series authority an earlier build left (S2A).</summary>
public sealed partial class ScheduledExecutionTests
{
    private static void Direct(Harness h, string file, string sql)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(h.Fixture.DirectoryPath, file)};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task AMismatchedStorePairBlocksAClaimedOccurrenceBeforeAnything()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var claim = h.Claim();
        Direct(h, "state.sqlite", "DROP TRIGGER native_store_identity_final; UPDATE native_store_identity SET state_id='STother'");

        var result = await h.Execute(claim);

        Assert.Equal(ScheduleOccurrenceState.Blocked, result.State);
        Assert.Equal((0, 0, 0), (h.Feed.Calls, h.Acquirer.Calls, rpc.Adds));
        Assert.Null(result.ExecutionId);
    }

    [Fact]
    public async Task AClaimedNameAnEarlierBuildLeftWithholdsAScheduledRun()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var claim = h.Claim();
        // S2A: no claim is made any more; one an earlier build left is never discarded.
        Direct(h, "executions.sqlite", "CREATE TABLE authority_claims(name TEXT PRIMARY KEY, owner TEXT, series_id TEXT, source TEXT, claimed TEXT);" +
            "INSERT INTO authority_claims VALUES('show','owner','series','canonical','2026-01-01')");

        var result = await h.Execute(claim);

        // Refused before anything, as for unpaired stores: nothing is fetched, acquired or sent.
        Assert.Equal(ScheduleOccurrenceState.Blocked, result.State);
        Assert.Equal((0, 0, 0), (h.Feed.Calls, h.Acquirer.Calls, rpc.Adds));
        Assert.Null(result.ExecutionId);
    }
}
