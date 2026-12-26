using System.Text.Json;
using FlexGet.Api.Execution;

namespace FlexGet.Api.IntegrationTests;

/// <summary>Test executable protocol only. Parent terminates this process after the real SQLite commit.</summary>
internal static class ScheduleLedgerProcess
{
    private sealed class DispatchClock : TimeProvider
    {
        public DateTimeOffset Now = ScheduleLedgerTests.Anchor;
        public Action? OnRead;
        public override DateTimeOffset GetUtcNow() { OnRead?.Invoke(); return Now; }
    }

    internal static int DispatchCrash(string path, string boundary)
    {
        void Barrier() { Console.WriteLine("boundary"); Console.Out.Flush(); Console.ReadLine(); }
        var clock = new DispatchClock();
        using var store = new ExecutionHistoryStore(ScheduleLedgerTests.Config(path), timeProvider: clock);
        store.CreateSchedule(ScheduleLedgerTests.Definition(), ScheduleLedgerTests.Fingerprint);
        ScheduleGrantFixture.Authorize(store, "owner", "series-hourly");
        clock.Now = clock.Now.AddHours(1);
        var claim = store.ClaimOccurrence("owner", "series-hourly", 1, clock.Now, ScheduleLedgerTests.Fingerprint);
        var receipt = new ExecutionRecord("scheduled", "series", "snapshot", "execute", "running", clock.Now, null, []);
        if (boundary == "before") Barrier();
        int reads = 0;
        if (boundary == "transaction") clock.OnRead = () => { if (++reads == 2) Barrier(); };
        store.BeginScheduledExecution(new("owner"), claim, ScheduleLedgerTests.Fingerprint, receipt, true);
        clock.OnRead = null;
        if (boundary == "committed") Barrier();
        receipt = receipt with { Entries = [new("E1", "Show", "accepted", "acquiring", "test")] };
        store.Save("owner", receipt);
        if (boundary == "executing") Barrier();
        // Persisted submission evidence is injected; this child makes no claim about a real daemon.
        receipt = receipt with { Entries = [new("E1", "Show", "accepted", "submitted", "test")] };
        store.Save("owner", receipt);
        if (boundary == "effects") Barrier();
        receipt = receipt with { Status = "completed", FinishedAt = clock.Now };
        store.Complete("owner", receipt, []);
        store.FinishScheduledExecution("owner", claim.Occurrence!.Id, receipt);
        if (boundary == "completed") Barrier();
        return 0;
    }

    internal static int Run(string path)
    {
        using var store = new ExecutionHistoryStore(ScheduleLedgerTests.Config(path));
        store.CreateSchedule(ScheduleLedgerTests.Definition(), ScheduleLedgerTests.Fingerprint);
        var claim = store.ClaimOccurrence("owner", "series-hourly", 1, ScheduleLedgerTests.Anchor.AddHours(1), ScheduleLedgerTests.Fingerprint);
        Console.WriteLine(JsonSerializer.Serialize(claim));
        Console.Out.Flush();
        Console.ReadLine(); // Explicit committed-claim barrier; no execution or remote endpoint exists.
        return 0;
    }
}
