using System.Collections.Concurrent;
using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using System.Diagnostics;
using System.Text.Json;

namespace FlexGet.Api.IntegrationTests;

public sealed class HostedSchedulerTests
{
    internal sealed class Clock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = ScheduleLedgerTests.Anchor;
        public readonly SemaphoreSlim TimerScheduled = new(0);
        public Action? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow() { OnRead?.Invoke(); lock (gate) return now; }
        public void Set(DateTimeOffset value) { lock (gate) now = value; }
        public void Advance(TimeSpan amount)
        {
            Timer[] due;
            lock (gate)
            {
                now += amount;
                due = timers.Where(t => t.Due <= now).ToArray();
                foreach (var timer in due) timer.Due = DateTimeOffset.MaxValue;
            }
            foreach (var timer in due) timer.Callback(timer.State);
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            lock (gate) timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            public readonly TimerCallback Callback = callback;
            public readonly object? State = state;
            public DateTimeOffset Due = DateTimeOffset.MaxValue;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (clock.gate) Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock.now + dueTime;
                clock.TimerScheduled.Release();
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class TestLog<T> : ILogger<T>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format) => Entries.Enqueue((level, format(state, exception)));
    }
    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
        public void Dispose() => stopping.Dispose();
    }
    private sealed class Discovery(IScheduleDiscovery inner) : IScheduleDiscovery
    {
        public Action? Before { get; set; }
        public int Calls;
        public IReadOnlyList<ScheduleIdentity> ListScheduleIdentities(string? afterId, int limit, CancellationToken cancellation)
        { Calls++; Before?.Invoke(); return inner.ListScheduleIdentities(afterId, limit, cancellation); }
    }
    private sealed class Coordinator(ExecutionHistoryStore store) : ITaskExecutionCoordinator
    {
        public readonly List<ScheduleClaimResult> Claims = [];
        public Func<ScheduleClaimResult, CancellationToken, Task<ScheduleOccurrence>>? OnExecute { get; set; }
        public readonly SemaphoreSlim Dispatched = new(0);
        public ExecutionRecord Plan(string owner, string task, string? orderingMode, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<ExecutionRecord> Execute(string owner, string planId, CancellationToken cancellation) => throw new NotSupportedException();
        public async Task<ScheduleOccurrence> ExecuteScheduled(ScheduledExecutionOwner owner, ScheduleClaimResult claim, CancellationToken cancellation)
        {
            Claims.Add(claim);
            Assert.Equal(ScheduleClaimStatus.Claimed, claim.Status);
            Assert.Equal(owner.UserId, claim.Occurrence!.Owner);
            var result = OnExecute is null
                ? store.TransitionOccurrence(owner.UserId, claim.Occurrence.Id, ScheduleOccurrenceState.Claimed, ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized, cancellation)
                : await OnExecute(claim, cancellation);
            Dispatched.Release();
            return result;
        }
    }
    private sealed class Rig : IDisposable
    {
        public readonly ApiFixture Fixture = new();
        public readonly Clock Clock = new();
        public ExecutionHistoryStore Store;
        public Coordinator Coordinator;
        public Discovery Discovery;
        public ScheduleDispatcher Dispatcher;
        public readonly TestLog<ScheduleDispatcher> Log = new();
        public string Path => System.IO.Path.Combine(Fixture.DirectoryPath, "executions.sqlite");
        public Rig()
        {
            Store = new(ScheduleLedgerTests.Config(Path), timeProvider: Clock);
            Coordinator = new(Store); Discovery = new((IScheduleDiscovery)Store);
            Dispatcher = CreateDispatcher(); Dispatcher.StartObservation();
        }
        public ScheduleDispatcher CreateDispatcher() => new(Discovery, Store, Coordinator, Store, new ScheduleEvaluator(), Clock, Log);
        public StoredSchedule Add(string id = "schedule", string owner = "owner", ScheduleTrigger? trigger = null) =>
            Store.CreateSchedule(new(id, "task-" + id, owner, true, 1, trigger ?? new IntervalTrigger(60, ScheduleLedgerTests.Anchor)), ScheduleLedgerTests.Fingerprint);
        public Task Poll(int seconds) { Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(seconds)); return Dispatcher.PollAsync(default); }
        public void Restart()
        {
            Store.Dispose(); Store = new(ScheduleLedgerTests.Config(Path), timeProvider: Clock);
            Coordinator = new(Store); Discovery = new((IScheduleDiscovery)Store);
            Dispatcher = CreateDispatcher(); Dispatcher.StartObservation();
        }
        public void Sql(string sql)
        {
            using var db = new SqliteConnection($"Data Source={Path};Pooling=False"); db.Open();
            using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
        }
        public void Dispose() { Store.Dispose(); Fixture.Dispose(); }
    }

    [Fact]
    public async Task IntervalJitterAndExactPollBoundaryDispatchOnce()
    {
        using var r = new Rig(); r.Add();
        await r.Poll(59); Assert.Empty(r.Coordinator.Claims);
        await r.Poll(67); Assert.Equal(ScheduleLedgerTests.Anchor.AddSeconds(60), Assert.Single(r.Coordinator.Claims).Occurrence!.ScheduledAt);
        await r.Poll(70); Assert.Single(r.Coordinator.Claims);
        await r.Poll(120); Assert.Equal(2, r.Coordinator.Claims.Count);
        Assert.Equal(ScheduleLedgerTests.Anchor.AddSeconds(120), r.Coordinator.Claims[1].Occurrence!.ScheduledAt);
    }

    [Theory]
    [InlineData("UTC", "2026-01-01T00:00:00Z", "2026-01-01T00:01:00Z", "* * * * *")]
    [InlineData("Europe/Bucharest", "2026-03-29T00:59:00Z", "2026-03-29T01:00:00Z", "0 4 * * *")]
    [InlineData("Europe/Bucharest", "2026-10-25T00:29:00Z", "2026-10-25T00:30:00Z", "30 3 * * *")]
    public async Task CronTimezoneAndDaylightSavingUseExistingEvaluator(string zone, string start, string next, string expression)
    {
        using var r = new Rig(); var from = DateTimeOffset.Parse(start); var due = DateTimeOffset.Parse(next);
        r.Clock.Set(from); r.Dispatcher.StartObservation();
        var stored = r.Add(trigger: new CronTrigger(expression, zone));
        Assert.Equal(due, new ScheduleEvaluator().GetNextOccurrence(stored.Definition, from).Occurrences[0]);
        r.Clock.Set(due.AddSeconds(9)); await r.Dispatcher.PollAsync(default);
        Assert.Equal(due, Assert.Single(r.Coordinator.Claims).Occurrence!.ScheduledAt);
    }

    [Fact]
    public async Task ForwardJumpSelectsOnlyFreshTickAndBackwardJumpDoesNotRepeat()
    {
        using var r = new Rig(); r.Add();
        await r.Poll(60); await r.Poll(30); Assert.Single(r.Coordinator.Claims);
        await r.Poll(61); Assert.Single(r.Coordinator.Claims);
        await r.Poll(6007);
        Assert.Equal(2, r.Coordinator.Claims.Count);
        Assert.Equal(ScheduleLedgerTests.Anchor.AddSeconds(6000), r.Coordinator.Claims[1].Occurrence!.ScheduledAt);
        Assert.Equal(2, r.Store.GetOccurrenceTransitions("owner", r.Coordinator.Claims[1].Occurrence!.Id).Count);
    }

    [Fact]
    public async Task RestartAfterDowntimeStartsAtNowAndNeverDispatchesPriorClaims()
    {
        using var r = new Rig(); var stored = r.Add();
        r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(60));
        var old = r.Store.ClaimOccurrence("owner", stored.Definition.Id, 1, r.Clock.GetUtcNow(), ScheduleLedgerTests.Fingerprint);
        r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(6000)); r.Restart();
        await r.Dispatcher.PollAsync(default); Assert.Empty(r.Coordinator.Claims);
        await r.Poll(6009); Assert.Empty(r.Coordinator.Claims);
        await r.Poll(6067); Assert.Single(r.Coordinator.Claims);
        Assert.Equal(ScheduleOccurrenceState.Claimed, r.Store.GetOccurrence("owner", old.Occurrence!.Id)!.State);
        Assert.Equal(ScheduleLedgerTests.Anchor.AddSeconds(6060), r.Coordinator.Claims[0].Occurrence!.ScheduledAt);
    }

    [Fact]
    public async Task ExistingOccurrenceIsObservationNeverDispatch()
    {
        using var r = new Rig(); var stored = r.Add();
        r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(60));
        var existing = r.Store.ClaimOccurrence("owner", stored.Definition.Id, 1, r.Clock.GetUtcNow(), ScheduleLedgerTests.Fingerprint);
        await r.Dispatcher.PollAsync(default);
        Assert.Empty(r.Coordinator.Claims);
        Assert.Single(r.Store.GetOccurrenceTransitions("owner", existing.Occurrence!.Id));
        Assert.Contains(r.Log.Entries, e => e.Message.Contains("Existing"));
    }

    [Fact]
    public async Task SimultaneousSchedulesHaveBoundedOrdinalPagesAcrossOwners()
    {
        using var r = new Rig();
        for (int i = 104; i >= 0; i--) r.Add("s" + i.ToString("D3"), "owner-" + i);
        await r.Poll(60); Assert.Equal(100, r.Coordinator.Claims.Count);
        await r.Poll(70); Assert.Equal(105, r.Coordinator.Claims.Count);
        Assert.Equal(Enumerable.Range(0, 105).Select(i => "s" + i.ToString("D3")), r.Coordinator.Claims.Select(c => c.Occurrence!.ScheduleId));
        Assert.Equal(2, r.Discovery.Calls);
    }

    [Fact]
    public async Task SlowExecutionDoesNotQueueExpiredOccurrencesOrSweepHistory()
    {
        using var r = new Rig(); r.Add("a"); r.Add("b");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Coordinator.OnExecute = async (claim, token) =>
        {
            if (claim.Occurrence!.ScheduleId == "a") { entered.TrySetResult(); await release.Task.WaitAsync(token); }
            return r.Store.TransitionOccurrence(claim.Occurrence.Owner, claim.Occurrence.Id, ScheduleOccurrenceState.Claimed,
                ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized, token);
        };
        var poll = r.Poll(60); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(6007));
        Assert.Single(r.Coordinator.Claims); Assert.Equal(1, r.Discovery.Calls);
        release.SetResult(); await poll;
        Assert.Equal(ScheduleLedgerTests.Anchor.AddSeconds(6000), r.Coordinator.Claims[1].Occurrence!.ScheduledAt);
        Assert.Equal(2, r.Coordinator.Claims.Count);
    }

    private sealed class ChangingEvaluator(IScheduleEvaluator inner, Action change) : IScheduleEvaluator
    {
        public ScheduleValidationResult Validate(ScheduleDefinition definition) => inner.Validate(definition);
        public ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition, DateTimeOffset referenceUtc, CancellationToken cancellation = default)
        { var result = inner.GetNextOccurrence(definition, referenceUtc, cancellation); change(); return result; }
        public ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition, CancellationToken cancellation = default) => inner.GetNextOccurrence(definition, cancellation);
        public ScheduleCalculationResult GetUpcomingOccurrences(ScheduleDefinition definition, DateTimeOffset referenceUtc, int count, CancellationToken cancellation = default) => inner.GetUpcomingOccurrences(definition, referenceUtc, count, cancellation);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("expire")]
    [InlineData("fingerprint")]
    public async Task ChangeBetweenDiscoveryAndClaimNeverUsesCachedAuthority(string change)
    {
        using var r = new Rig(); var stored = r.Add();
        var evaluator = new ChangingEvaluator(new ScheduleEvaluator(), () =>
        {
            if (change == "delete") r.Store.DeleteSchedule("owner", "schedule", 1);
            else if (change == "expire") r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(121));
            else r.Store.UpdateSchedule(stored.Definition with { Enabled = change != "disable", Trigger = new IntervalTrigger(120, ScheduleLedgerTests.Anchor) },
                change == "fingerprint" ? new string('b', 64) : ScheduleLedgerTests.Fingerprint);
        });
        var dispatcher = new ScheduleDispatcher(r.Discovery, r.Store, r.Coordinator, r.Store, evaluator, r.Clock, r.Log);
        dispatcher.StartObservation(); r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(60)); await dispatcher.PollAsync(default);
        Assert.Empty(r.Coordinator.Claims); Assert.Empty(r.Store.InspectScheduleRecovery("owner"));
    }

    [Fact]
    public async Task NewAndReenabledSchedulesAreVisibleWithoutRestart()
    {
        using var r = new Rig(); await r.Poll(10); var schedule = r.Add();
        r.Store.UpdateSchedule(schedule.Definition with { Enabled = false }, ScheduleLedgerTests.Fingerprint);
        await r.Poll(60); Assert.Empty(r.Coordinator.Claims);
        r.Store.UpdateSchedule(schedule.Definition with { Revision = 2 }, ScheduleLedgerTests.Fingerprint);
        await r.Poll(120); Assert.Equal(3, Assert.Single(r.Coordinator.Claims).Occurrence!.Revision);
    }

    [Fact]
    public async Task InvalidRevisionAndStorageFailureDoNotStopOtherSchedulesOrLeakSecrets()
    {
        using var r = new Rig(); r.Add("a"); r.Add("b"); r.Add("c");
        r.Sql("UPDATE schedule_revisions SET timezone_id='PRIVATE-invalid-zone',trigger_kind='cron',interval_seconds=NULL,anchor_ticks=NULL,cron_expression='* * * * *' WHERE schedule_id='a'; " +
            "CREATE TRIGGER failed_claim BEFORE INSERT ON schedule_occurrences WHEN NEW.schedule_id='b' BEGIN SELECT RAISE(ABORT,'PRIVATE-storage-error'); END;");
        await r.Poll(60);
        Assert.Equal("c", Assert.Single(r.Coordinator.Claims).Occurrence!.ScheduleId);
        Assert.Contains(r.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("invalid-definition"));
        Assert.Contains(r.Log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SqliteException"));
        Assert.DoesNotContain(r.Log.Entries, e => e.Message.Contains("PRIVATE"));
    }

    [Fact]
    public async Task DiscoveryFailureIsLoggedAndRetriedWithoutRetryingClaims()
    {
        using var r = new Rig(); r.Add(); bool fail = true;
        r.Discovery.Before = () => { if (fail) throw new IOException("PRIVATE-source"); };
        using var lifetime = new Lifetime(); var log = new TestLog<HostedScheduler>();
        using var service = new HostedScheduler(r.Dispatcher, r.Clock, new ConfigurationBuilder().Build(), lifetime, log);
        await service.StartAsync(default); await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        r.Clock.Advance(TimeSpan.FromSeconds(60));
        await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("IOException"));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("PRIVATE"));
        fail = false; r.Clock.Advance(TimeSpan.FromSeconds(10));
        await r.Coordinator.Dispatched.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        lifetime.StopApplication(); await service.StopAsync(default);
        Assert.Single(r.Coordinator.Claims);
    }

    [Fact]
    public async Task SqliteWriterContentionIsAnErrorAndNextPollCanDiscoverFutureWork()
    {
        using var r = new Rig(); r.Add();
        using (var db = new SqliteConnection($"Data Source={r.Path};Pooling=False"))
        {
            db.Open(); using var writer = db.BeginTransaction(deferred: false);
            // Exercise the real, bounded SQLite lock wait. No assertion depends on elapsed time.
            await Task.Run(() => r.Poll(60));
            Assert.Empty(r.Coordinator.Claims);
            Assert.Contains(r.Log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("claim failed (SqliteException)"));
            writer.Rollback();
        }
        await r.Poll(120); Assert.Single(r.Coordinator.Claims);
        Assert.Equal(ScheduleLedgerTests.Anchor.AddSeconds(120), r.Coordinator.Claims[0].Occurrence!.ScheduledAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticClaimChecksWindowInsideTransactionAndRollsBackExpiry(bool duringTransaction)
    {
        using var r = new Rig(); r.Add();
        var due = ScheduleLedgerTests.Anchor.AddSeconds(60);
        r.Clock.Set(duringTransaction ? due : due.AddSeconds(60));
        int reads = 0;
        if (duringTransaction) r.Clock.OnRead = () => { if (++reads == 2) r.Clock.Set(due.AddSeconds(60)); };
        Assert.Equal(ScheduleLedgerCodes.DispatchExpired, Assert.Throws<ScheduleLedgerException>(() =>
            r.Store.ClaimDueOccurrence("owner", "schedule", 1, due, ScheduleLedgerTests.Fingerprint)).Code);
        r.Clock.OnRead = null;
        Assert.Empty(r.Store.InspectScheduleRecovery("owner"));
        Assert.Empty(r.Store.GetOccurrenceTransitions("owner", $"occ2-schedule:{due.UtcTicks}"));
    }

    [Fact]
    public async Task ReceiptAndM6RecoveryFinishBeforeFirstDiscoveryAndOldClaimsRemainUnexecuted()
    {
        using var r = new Rig(); var schedule = r.Add(); var other = r.Add("other");
        r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(60));
        var claim = r.Store.ClaimOccurrence("owner", "schedule", 1, r.Clock.GetUtcNow(), ScheduleLedgerTests.Fingerprint);
        var unexecuted = r.Store.ClaimOccurrence("owner", other.Definition.Id, 1, r.Clock.GetUtcNow(), ScheduleLedgerTests.Fingerprint);
        ScheduleGrantFixture.Authorize(r.Store, "owner", "schedule");
        r.Store.BeginScheduledExecution(new("owner"), claim, ScheduleLedgerTests.Fingerprint,
            new("old-execution", schedule.Definition.Task, "snapshot", "execute", "running", r.Clock.GetUtcNow(), null, []), true);
        r.Clock.Set(ScheduleLedgerTests.Anchor.AddSeconds(6000)); r.Restart();
        r.Discovery.Before = () =>
        {
            Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, r.Store.GetOccurrence("owner", claim.Occurrence!.Id)!.State);
            Assert.Equal("interrupted", r.Store.Registration("owner", "old-execution")!.State);
            Assert.Equal(ScheduleOccurrenceState.Claimed, r.Store.GetOccurrence("owner", unexecuted.Occurrence!.Id)!.State);
        };
        await r.Dispatcher.PollAsync(default); Assert.Empty(r.Coordinator.Claims);
        var transitions = r.Store.GetOccurrenceTransitions("owner", claim.Occurrence!.Id);
        r.Restart(); await r.Dispatcher.PollAsync(default);
        Assert.Equal(transitions, r.Store.GetOccurrenceTransitions("owner", claim.Occurrence.Id)); Assert.Empty(r.Coordinator.Claims);
    }

    internal static async Task<int> RunCrash(string path, string boundary)
    {
        var clock = new Clock();
        using var store = new ExecutionHistoryStore(ScheduleLedgerTests.Config(path), timeProvider: clock);
        store.CreateSchedule(new("schedule", "task-schedule", "owner", true, 1, new IntervalTrigger(60, ScheduleLedgerTests.Anchor)), ScheduleLedgerTests.Fingerprint);
        var coordinator = new Coordinator(store);
        coordinator.OnExecute = async (claim, token) =>
        {
            if (boundary == "running")
            {
                ScheduleGrantFixture.Authorize(store, "owner", "schedule");
                store.BeginScheduledExecution(new("owner"), claim, ScheduleLedgerTests.Fingerprint,
                    new("hosted-execution", "task-schedule", "snapshot", "execute", "running", clock.GetUtcNow(), null, []), true, token);
            }
            Console.WriteLine(JsonSerializer.Serialize(claim)); Console.Out.Flush();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        };
        using var lifetime = new Lifetime();
        var dispatcher = new ScheduleDispatcher((IScheduleDiscovery)store, store, coordinator, store, new ScheduleEvaluator(), clock, new TestLog<ScheduleDispatcher>());
        using var service = new HostedScheduler(dispatcher, clock, new ConfigurationBuilder().Build(), lifetime, new TestLog<HostedScheduler>());
        await service.StartAsync(default); await clock.TimerScheduled.WaitAsync(); clock.Advance(TimeSpan.FromSeconds(60));
        await service.ExecuteTask!;
        return 0;
    }

    [Theory]
    [InlineData("claimed")]
    [InlineData("running")]
    public async Task AbruptHostedProcessTerminationDoesNotReplayUnresolvedWork(string boundary)
    {
        using var fixture = new ApiFixture(); string path = System.IO.Path.Combine(fixture.DirectoryPath, "hosted.sqlite");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
        start.ArgumentList.Add("--hosted-scheduler-crash"); start.ArgumentList.Add(path); start.ArgumentList.Add(boundary);
        using var process = Process.Start(start)!;
        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var claim = JsonSerializer.Deserialize<ScheduleClaimResult>(Assert.IsType<string>(line))!;
            process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var clock = new Clock(); clock.Set(ScheduleLedgerTests.Anchor.AddHours(2));
            for (int restart = 0; restart < 2; restart++)
            {
                // The killed process's lock handle can outlive WaitForExit briefly on Windows; the
                // lock is untouched: the first open waits, bounded, as ScheduleLedgerTests does.
                var waited = Stopwatch.StartNew();
                ExecutionHistoryStore? opened = null;
                while (opened is null)
                {
                    try { opened = new ExecutionHistoryStore(ScheduleLedgerTests.Config(path), timeProvider: clock); }
                    catch (ExecutionProblem error) when (error.Message == "execution-ledger-ownership-unavailable" && waited.Elapsed < TimeSpan.FromSeconds(10))
                    { await Task.Delay(20); }
                }
                using var store = opened;
                // What the killed owner left is told apart from a release.
                if (restart == 0) Assert.Equal("previous-abandoned", store.OwnershipAcquisition!.Value.Previous);
                var coordinator = new Coordinator(store);
                var dispatcher = new ScheduleDispatcher((IScheduleDiscovery)store, store, coordinator, store, new ScheduleEvaluator(), clock, new TestLog<ScheduleDispatcher>());
                dispatcher.StartObservation(); await dispatcher.PollAsync(default);
                Assert.Empty(coordinator.Claims);
                var observed = Assert.Single(store.InspectScheduleRecovery("owner"));
                Assert.Equal(claim.Occurrence!.Id, observed.Id);
                Assert.Equal(boundary == "claimed" ? ScheduleOccurrenceState.Claimed : ScheduleOccurrenceState.ReconciliationRequired, observed.State);
                Assert.Equal(boundary == "claimed" ? 1 : 3, store.GetOccurrenceTransitions("owner", observed.Id).Count);
                if (boundary == "running") Assert.Equal("interrupted", store.Registration("owner", "hosted-execution")!.State);
            }
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    [Fact]
    public async Task HostedLifecycleUsesFakeTimerAndApplicationStoppingPreventsClaims()
    {
        using var r = new Rig(); r.Add(); using var lifetime = new Lifetime();
        var log = new TestLog<HostedScheduler>();
        using var service = new HostedScheduler(r.Dispatcher, r.Clock, new ConfigurationBuilder().Build(), lifetime, log);
        await service.StartAsync(default); await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        r.Clock.Advance(TimeSpan.FromSeconds(60));
        await r.Coordinator.Dispatched.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        lifetime.StopApplication(); await service.StopAsync(default);
        r.Clock.Advance(TimeSpan.FromHours(1)); Assert.Single(r.Coordinator.Claims);
        Assert.Contains(log.Entries, e => e.Message.Contains("started")); Assert.Contains(log.Entries, e => e.Message.Contains("stopped"));
    }

    [Fact]
    public async Task HostShutdownCancelsAdmittedDispatchAndDoesNotClaimLaterSchedules()
    {
        using var r = new Rig(); r.Add("a"); r.Add("b"); using var lifetime = new Lifetime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Coordinator.OnExecute = async (_, token) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); throw new InvalidOperationException(); };
        using var service = new HostedScheduler(r.Dispatcher, r.Clock, new ConfigurationBuilder().Build(), lifetime, new TestLog<HostedScheduler>());
        await service.StartAsync(default); await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        r.Clock.Advance(TimeSpan.FromSeconds(60)); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lifetime.StopApplication(); await service.StopAsync(default);
        Assert.Single(r.Coordinator.Claims);
        Assert.Equal("a", Assert.Single(r.Store.InspectScheduleRecovery("owner")).ScheduleId);
    }

    [Fact]
    public async Task ApplicationStoppingDuringEvaluationPreventsTheFirstClaim()
    {
        using var r = new Rig(); r.Add(); using var lifetime = new Lifetime();
        var evaluator = new ChangingEvaluator(new ScheduleEvaluator(), lifetime.StopApplication);
        var dispatcher = new ScheduleDispatcher(r.Discovery, r.Store, r.Coordinator, r.Store, evaluator, r.Clock, r.Log);
        using var service = new HostedScheduler(dispatcher, r.Clock, new ConfigurationBuilder().Build(), lifetime, new TestLog<HostedScheduler>());
        await service.StartAsync(default); await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        r.Clock.Advance(TimeSpan.FromSeconds(60)); await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        Assert.Empty(r.Coordinator.Claims); Assert.Empty(r.Store.InspectScheduleRecovery("owner"));
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("1", 1)]
    [InlineData("30", 30)]
    public async Task PollIntervalUsesConfiguredTimeProviderDelay(string? setting, int seconds)
    {
        using var r = new Rig(); using var lifetime = new Lifetime();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_SCHEDULER_POLL_SECONDS"] = setting }).Build();
        using var service = new HostedScheduler(r.Dispatcher, r.Clock, config, lifetime, new TestLog<HostedScheduler>());
        await service.StartAsync(default); await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        r.Clock.Advance(TimeSpan.FromSeconds(seconds - 1)); Assert.Equal(0, r.Discovery.Calls);
        r.Clock.Advance(TimeSpan.FromSeconds(1));
        await r.Clock.TimerScheduled.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10)); Assert.Equal(1, r.Discovery.Calls);
        lifetime.StopApplication(); await service.StopAsync(default);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("31")]
    [InlineData("invalid")]
    public async Task InvalidPollConfigurationFailsStartup(string setting)
    {
        using var r = new Rig(); using var lifetime = new Lifetime();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_SCHEDULER_POLL_SECONDS"] = setting }).Build();
        using var service = new HostedScheduler(r.Dispatcher, r.Clock, config, lifetime, new TestLog<HostedScheduler>());
        Assert.Equal("scheduler-poll-interval-invalid", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(default))).Message);
    }
}
