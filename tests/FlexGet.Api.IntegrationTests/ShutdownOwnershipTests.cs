using System.Diagnostics;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class ShutdownOwnershipTests
{
    private sealed class Child : IAsyncDisposable
    {
        private readonly Process process;
        public Child(string path, bool? cooperative)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
            start.ArgumentList.Add(cooperative.HasValue ? "--shutdown-ownership" : "--ledger-process");
            start.ArgumentList.Add(path);
            if (cooperative.HasValue) start.ArgumentList.Add(cooperative.Value.ToString());
            process = Process.Start(start)!;
        }
        public async Task<JsonElement> Read()
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(line);
            return JsonDocument.Parse(line).RootElement.Clone();
        }
        public async Task<JsonElement> Command(string command)
        { await process.StandardInput.WriteLineAsync(command); await process.StandardInput.FlushAsync(); return await Read(); }
        public async Task Kill()
        { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        public async Task AcquireAfterExit()
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                var result = await Command("open");
                if (result.GetProperty("status").GetString() == "owned") return;
                Status("execution-ledger-ownership-unavailable", result);
                Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15));
            }
        }
        public async ValueTask DisposeAsync()
        { if (!process.HasExited) await Kill(); process.Dispose(); }
    }

    private static void Status(string expected, JsonElement result) => Assert.Equal(expected, result.GetProperty("status").GetString());

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task HostDeadlineCannotSafelyEndDisposalUntilAdmittedWorkEndsOrProcessDies(bool cooperative, bool terminate)
    {
        using var fixture = new ApiFixture(); string path = Path.Combine(fixture.DirectoryPath, "shutdown.sqlite");
        await using var owner = new Child(path, cooperative);
        await using var contender = new Child(path, null);
        var admitted = await owner.Read(); Status("admitted", admitted);
        string occurrenceId = admitted.GetProperty("detail").GetString()!;
        Status("ready", await contender.Read());
        Status("cancellation-observed", await owner.Command("stop"));
        // The host's stop deadline is advanced explicitly, independent of machine speed.
        Status("host-stop-returned", await owner.Command("deadline"));
        Status("execution-ledger-ownership-unavailable", await contender.Command("open"));
        var disposal = await owner.Command("dispose"); Status("disposal-observed", disposal);
        if (!cooperative)
        {
            Assert.True(disposal.GetProperty("detail").GetBoolean()); // A held lease makes completion impossible.
            Status("execution-ledger-ownership-unavailable", await contender.Command("open"));
            Status("admitted-access-retained", await owner.Command("access"));
            using var read = new ExecutionHistoryStore(ScheduleLedgerTests.Config(path), readOnly: true);
            Assert.Equal(ScheduleOccurrenceState.Running, Assert.Single(read.InspectScheduleRecovery("owner")).State);
            var receipt = read.Get("owner", "shutdown-execution")!;
            Assert.Equal("running", receipt.Status); Assert.Null(receipt.FinishedAt);
            Assert.Equal("submitting", Assert.Single(receipt.Entries).Status);
            Assert.Contains(read.Attempts("owner", receipt.Id), a => a.Identity == "entries.0" && a.Status == "in-progress");
            Assert.Equal(2, read.GetOccurrenceTransitions("owner", occurrenceId).Count);
        }
        if (terminate) await owner.Kill();
        else Status("disposed", await owner.Command("finish"));
        await contender.AcquireAfterExit();
        for (int restart = 0; restart < 2; restart++)
        {
            using (var read = new ExecutionHistoryStore(ScheduleLedgerTests.Config(path), readOnly: true))
            {
                var occurrence = Assert.Single(read.InspectScheduleRecovery("owner"));
                Assert.Equal(occurrenceId, occurrence.Id);
                Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, occurrence.State);
                Assert.Equal(ScheduleOccurrenceReason.ProcessInterrupted, occurrence.Reason);
                var receipt = read.Get("owner", "shutdown-execution")!;
                Assert.Equal("reconciliation-required", receipt.Status); Assert.Null(receipt.FinishedAt);
                Assert.Equal("reconciliation-required", Assert.Single(receipt.Entries).Status);
                Assert.Contains(read.Attempts("owner", receipt.Id), a => a.Identity == "entries.0" && a.Status == "interrupted");
                Assert.True(read.HasIdentity(read.Identity("shutdown-fixture")));
                Assert.Equal(3, read.GetOccurrenceTransitions("owner", occurrenceId).Count);
            }
            Status("released", await contender.Command("dispose"));
            await contender.AcquireAfterExit();
        }
    }
}
