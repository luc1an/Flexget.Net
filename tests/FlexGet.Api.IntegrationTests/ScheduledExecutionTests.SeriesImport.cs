using FlexGet.Api.Import;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>A scheduled run is unaffected by an operator import that is running.</summary>
public sealed partial class ScheduledExecutionTests
{
    [Fact]
    public async Task AScheduledRunWhileAnImportRunsSubmitsAsUsual()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        using (var db = new SqliteConnection($"Data Source={h.Fixture.DatabasePath};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "ALTER TABLE series_seasons ADD COLUMN season INTEGER";
            command.ExecuteNonQuery();
        }
        var imports = h.Factory.Services.GetRequiredService<SeriesImportService>();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        imports.Observe = (_, stage, _) =>
        {
            if (stage != LegacyImportStage.SeriesAcquiring) return;
            reached.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        var import = Task.Run(() => imports.Import("owner", default));
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));

        var result = await h.Execute(h.Claim()).WaitAsync(TimeSpan.FromSeconds(30));
        release.Set();

        Assert.Equal(ScheduleOccurrenceState.Finished, result.State);
        Assert.Equal("submitted", Assert.Single(h.Store.Get("owner", result.ExecutionId!)!.Entries).Status);
        Assert.Equal(1, rpc.Adds);
        Assert.Equal("completed", (await import).Import.State);
    }
}
