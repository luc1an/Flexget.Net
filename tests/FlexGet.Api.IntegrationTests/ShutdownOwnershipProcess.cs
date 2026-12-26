using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlexGet.Api.IntegrationTests;

/// <summary>Independent test host with a deliberately uncooperative admitted lease.
/// Pending effect evidence is injected; no Transmission or notification endpoint is contacted.</summary>
internal static class ShutdownOwnershipProcess
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = ScheduleLedgerTests.Anchor;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AdmittedExecution(ExecutionHistoryStore store, Clock clock, bool cooperative) : BackgroundService
    {
        public readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ExecutionRecord? receipt;
        public string? OccurrenceId { get; private set; }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                using var lease = store.AcquireExecutionLease();
                store.CreateSchedule(ScheduleLedgerTests.Definition(), ScheduleLedgerTests.Fingerprint);
                ScheduleGrantFixture.Authorize(store, "owner", "series-hourly");
                clock.Now = clock.Now.AddHours(1);
                var claim = store.ClaimOccurrence("owner", "series-hourly", 1, clock.Now, ScheduleLedgerTests.Fingerprint);
                OccurrenceId = claim.Occurrence!.Id;
                receipt = new("shutdown-execution", "series", "fixture", "execute", "running", clock.Now, null,
                    [new("E1", "Fixture", "accepted", "submitting", "injected-unresolved-intent")]);
                store.BeginScheduledExecution(new("owner"), claim, ScheduleLedgerTests.Fingerprint, receipt, true);
                store.SaveIntent("owner", new NotificationIntent(receipt.Id, "entries.0", "email", "E1", clock.Now));
                store.SaveAttempt("owner", new NotificationAttempt(receipt.Id, "entries.0", "email", "E1",
                    NotificationAttempt.InProgressStatus, StartedAt: clock.Now));
                if (!store.Reserve([store.Identity("shutdown-fixture")], receipt.Id, "E1", new string('a', 40), "fixture"))
                    throw new InvalidOperationException("test-reservation-not-acquired");
                using var registration = stoppingToken.Register(() => CancellationObserved.TrySetResult());
                Admitted.TrySetResult();
                if (cooperative)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken); }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                }
                else await Release.Task; // Deliberately ignore the host cancellation token.
                // Cancellation/completion of this worker supplies no evidence of remote success.
            }
            catch (Exception error) { Admitted.TrySetException(error); throw; }
            finally { Finished.TrySetResult(); }
        }

        public void AccessWhileStopping()
        {
            store.EnsureOwnership();
            store.Save("owner", receipt ?? throw new InvalidOperationException("test-not-admitted"));
        }
    }

    internal static async Task<int> Run(string path, bool cooperative)
    {
        void Say(string status, object? detail = null) { Console.WriteLine(JsonSerializer.Serialize(new { status, detail })); Console.Out.Flush(); }
        var clock = new Clock();
        using var host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
            // Only the explicit parent-controlled token ends the test's grace period. There is
            // no wall-clock timeout/sleep deciding whether the admitted execution cooperates.
            .ConfigureServices(services =>
            {
                services.Configure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);
                services.AddSingleton(_ => new ExecutionHistoryStore(ScheduleLedgerTests.Config(path), timeProvider: clock));
                services.AddSingleton(sp => new AdmittedExecution(sp.GetRequiredService<ExecutionHistoryStore>(), clock, cooperative));
                services.AddHostedService(sp => sp.GetRequiredService<AdmittedExecution>());
            }).Build();
        await host.StartAsync();
        var worker = host.Services.GetRequiredService<AdmittedExecution>();
        var store = host.Services.GetRequiredService<ExecutionHistoryStore>();
        await worker.Admitted.Task;
        Say("admitted", worker.OccurrenceId);
        using var deadline = new CancellationTokenSource();
        Task stopping = Task.CompletedTask;
        Task disposing = Task.CompletedTask;
        while (Console.ReadLine() is { } command)
        {
            switch (command)
            {
                case "stop":
                    stopping = host.StopAsync(deadline.Token);
                    await worker.CancellationObserved.Task;
                    Say("cancellation-observed");
                    break;
                case "deadline":
                    deadline.Cancel();
                    await stopping;
                    Say("host-stop-returned");
                    break;
                case "dispose":
                    disposing = Task.Run(host.Dispose);
                    if (!SpinWait.SpinUntil(() => store.IsStopping, TimeSpan.FromSeconds(15))) throw new TimeoutException("test-disposal-not-entered");
                    Say("disposal-observed", !disposing.IsCompleted);
                    break;
                case "access":
                    worker.AccessWhileStopping();
                    Say("admitted-access-retained");
                    break;
                case "finish":
                    worker.Release.TrySetResult();
                    await worker.Finished.Task;
                    await disposing;
                    Say("disposed");
                    break;
                case "exit": return 0;
                default: return 2;
            }
        }
        return 0;
    }
}
