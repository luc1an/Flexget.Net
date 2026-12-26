using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Scheduling;
using FlexGet.Notifications;
using FlexGet.TemplateCompiler;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Microsoft.AspNetCore.Identity;
using FlexGet.Api.Configuration;
using FlexGet.Api.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduledExecutionTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Authorization : IScheduledExecutionAuthorization
    {
        public bool Allowed = true;
        public bool Revoke;
        public int Calls;
        public Action? Before;
        public bool IsAuthorized(ScheduledExecutionOwner owner, ScheduleOccurrence occurrence, CancellationToken cancellation)
        { Before?.Invoke(); return Allowed && !(Revoke && ++Calls > 1); }
    }
    private sealed class Feed : IConfiguredRssFetcher
    {
        public int Calls;
        public Action? Before;
        public string? Xml;
        public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation)
        {
            Calls++; Before?.Invoke();
            return Encoding.UTF8.GetBytes(Xml ?? "<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/e1</link></item></channel></rss>");
        }
    }
    private sealed class Acquirer : ITorrentAcquirer
    {
        public int Calls;
        public bool Fail;
        public Action? Before;
        public ITorrentPayload Acquire(string url, CancellationToken cancellation)
        {
            Calls++; Before?.Invoke();
            if (Fail) throw new IOException("injected");
            // Magnet items carry their own hash, so two of them are two torrents.
            return url.StartsWith("magnet:", StringComparison.Ordinal) ? TorrentMetainfo.Magnet(url) : TorrentMetainfo.Parse(TransmissionTests.Metainfo());
        }
    }
    private sealed class Notifier : INotificationTransportFactory, INotificationTransport
    {
        public int Calls;
        public NotificationStatus Status = NotificationStatus.Delivered;
        public Action? Before { get; set; }
        public string Mechanism => "email";
        public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration) => new(this, NotificationStatus.Delivered);
        public Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
        { Calls++; Before?.Invoke(); return Task.FromResult(new NotificationTransportResult(Status)); }
    }
    private sealed class Harness : IDisposable
    {
        public readonly ApiFixture Fixture = new();
        public readonly Clock Clock = new();
        public readonly Authorization Authorization = new();
        public readonly Feed Feed = new();
        public readonly Acquirer Acquirer = new();
        public readonly Notifier Notifier = new();
        public readonly WebApplicationFactory<Program> Factory;
        public readonly ExecutionHistoryStore Store;
        private readonly bool fixtureGrant;
        public ITaskExecutionCoordinator Coordinator => Factory.Services.GetRequiredService<ITaskExecutionCoordinator>();
        public Harness(ControlledExecutionTests.Rpc rpc, bool productionAuthorization = false, Action<IServiceCollection>? services = null)
        {
            fixtureGrant = !productionAuthorization;
            RssSimulationTests.Seed(Fixture);
            File.WriteAllText(Fixture.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'",
                "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true"));
            Factory = Fixture.CreateFactory().WithWebHostBuilder(b =>
            {
                b.UseSetting("FLEXGET_EXECUTION_DB", Path.Combine(Fixture.DirectoryPath, "executions.sqlite"));
                b.UseSetting("FLEXGET_STATE_DB", Path.Combine(Fixture.DirectoryPath, "state.sqlite"));
                b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                b.ConfigureServices(s =>
                {
                    s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(Clock);
                    s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(Feed);
                    s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(Acquirer);
                    s.RemoveAll<ITransmissionClient>(); s.AddSingleton(rpc.Client);
                    s.RemoveAll<INotificationTransportFactory>(); s.AddSingleton<INotificationTransportFactory>(Notifier);
                    if (!productionAuthorization)
                    { s.RemoveAll<IScheduledExecutionAuthorization>(); s.AddSingleton<IScheduledExecutionAuthorization>(Authorization); }
                    services?.Invoke(s);
                });
            });
            Store = (ExecutionHistoryStore)Factory.Services.GetRequiredService<IExecutionHistoryStore>();
        }
        public string Fingerprint => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Fixture.YamlPath)));
        public ScheduleClaimResult Claim()
        {
            Store.CreateSchedule(new("schedule", "fixture_task", "owner", true, 1, new IntervalTrigger(3600, Clock.Now)), Fingerprint);
            if (fixtureGrant) ScheduleGrantFixture.Authorize(Store, "owner", "schedule");
            return Store.ClaimOccurrence("owner", "schedule", 1, Clock.Now, Fingerprint);
        }
        public Task<ScheduleOccurrence> Execute(ScheduleClaimResult claim, CancellationToken cancellation = default) => Coordinator.ExecuteScheduled(new("owner"), claim, cancellation);
        public void Dispose() { Factory.Dispose(); Fixture.Dispose(); }
    }

    [Fact]
    public async Task ScheduledExecutionUsesExistingEngineAndReceiptBeforeAnyExternalOperation()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var claim = h.Claim();
        h.Feed.Before = () =>
        {
            var occurrence = h.Store.GetOccurrence("owner", claim.Occurrence!.Id)!;
            Assert.Equal(ScheduleOccurrenceState.Running, occurrence.State);
            Assert.NotNull(h.Store.Get("owner", occurrence.ExecutionId!));
            Assert.Equal(occurrence.ExecutionId, h.Store.GetOccurrenceTransitions("owner", occurrence.Id)[1].ExecutionId);
        };
        var result = await h.Execute(claim);
        Assert.Equal(ScheduleOccurrenceState.Finished, result.State);
        Assert.Equal("submitted", h.Store.Get("owner", result.ExecutionId!)!.Entries[0].Status);
        Assert.Equal(1, rpc.Adds); Assert.Equal(1, h.Acquirer.Calls);
        await Assert.ThrowsAsync<ExecutionProblem>(() => h.Execute(claim)); Assert.Equal(1, rpc.Adds);
    }

    [Theory]
    [InlineData("disabled", ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Disabled)]
    [InlineData("deleted", ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Disabled)]
    [InlineData("revision", ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.ConfigurationChanged)]
    [InlineData("removed", ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskMissing)]
    [InlineData("invalid", ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.TaskInvalid)]
    [InlineData("changed", ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.ConfigurationChanged)]
    [InlineData("denied", ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized)]
    [InlineData("revoked", ScheduleOccurrenceState.Blocked, ScheduleOccurrenceReason.Unauthorized)]
    [InlineData("expired", ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.RequestExpired)]
    [InlineData("cancelled", ScheduleOccurrenceState.Skipped, ScheduleOccurrenceReason.Cancelled)]
    public async Task RejectedRequestsHaveNoReceiptFetchAcquisitionOrRpc(string scenario, ScheduleOccurrenceState expected, ScheduleOccurrenceReason reason)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc); var claim = h.Claim();
        var schedule = h.Store.GetSchedule("owner", "schedule")!;
        switch (scenario)
        {
            case "disabled": h.Store.UpdateSchedule(schedule.Definition with { Enabled = false }, h.Fingerprint); break;
            case "deleted": h.Store.DeleteSchedule("owner", "schedule", 1); break;
            case "revision": h.Store.UpdateSchedule(schedule.Definition with { Trigger = new IntervalTrigger(7200, h.Clock.Now) }, h.Fingerprint); break;
            case "removed": File.WriteAllText(h.Fixture.YamlPath, "tasks: {other: {transmission: true}}"); break;
            case "invalid": File.WriteAllText(h.Fixture.YamlPath, "tasks: {"); break;
            case "changed": File.AppendAllText(h.Fixture.YamlPath, "\n# changed"); break;
            case "denied": h.Authorization.Allowed = false; break;
            case "revoked": h.Authorization.Revoke = true; break;
            case "expired": h.Clock.Now = h.Clock.Now.AddMinutes(2); break;
        }
        using var cancel = new CancellationTokenSource(); if (scenario == "cancelled") cancel.Cancel();
        var result = await h.Execute(claim, cancel.Token);
        Assert.Equal(expected, result.State); Assert.Equal(reason, result.Reason); Assert.Null(result.ExecutionId);
        Assert.Empty(h.Store.List("owner")); Assert.Equal(0, h.Feed.Calls); Assert.Equal(0, h.Acquirer.Calls); Assert.Equal(0, rpc.Reads);
    }

    [Fact]
    public async Task ExistingClaimObservationAndWrongOwnerAreRejected()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc); var claim = h.Claim();
        var existing = h.Store.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, h.Fingerprint);
        await Assert.ThrowsAsync<ExecutionProblem>(() => h.Execute(existing));
        await Assert.ThrowsAsync<ExecutionProblem>(() => h.Coordinator.ExecuteScheduled(new("other"), claim, default));
        Assert.Equal(ScheduleOccurrenceState.Claimed, h.Store.GetOccurrence("owner", claim.Occurrence!.Id)!.State);
        Assert.Equal(0, h.Feed.Calls); Assert.Equal(0, rpc.Reads);
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("disabled-transmission")]
    [InlineData("task-limit")]
    public async Task FreshReadinessAndTaskLimitAreRequiredEvenWithMatchingFingerprint(string scenario)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var yaml = File.ReadAllText(h.Fixture.YamlPath);
        if (scenario == "unsupported") yaml = yaml.Replace("transmission: true", "transmission: true, unknown_plugin: true");
        if (scenario == "disabled-transmission") yaml = yaml.Replace("transmission: true", "transmission: false");
        if (scenario == "task-limit")
            yaml = yaml.Replace("tasks: {fixture_task:", "tasks: {" + string.Join(",", Enumerable.Range(1, 50).Select(n => $"task{n}: {{transmission: true}}")) + ",fixture_task:");
        File.WriteAllText(h.Fixture.YamlPath, yaml);
        var result = await h.Execute(h.Claim());
        Assert.Equal(ScheduleOccurrenceState.Blocked, result.State); Assert.Null(result.ExecutionId);
        Assert.Equal(0, h.Feed.Calls); Assert.Equal(0, rpc.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditAtAuthorizationBoundaryIsRecheckedInsideHandoff(bool delete)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc); var claim = h.Claim();
        int calls = 0;
        h.Authorization.Before = () =>
        {
            if (++calls != 2) return;
            if (delete) h.Store.DeleteSchedule("owner", "schedule", 1);
            else h.Store.UpdateSchedule(h.Store.GetSchedule("owner", "schedule")!.Definition with { Enabled = false }, h.Fingerprint);
        };
        var result = await h.Execute(claim);
        Assert.Equal(ScheduleOccurrenceState.Skipped, result.State);
        Assert.Null(result.ExecutionId); Assert.Equal(0, h.Feed.Calls); Assert.Equal(0, rpc.Reads);
    }

    [Fact]
    public async Task ProductionStandingAuthorizationFailsClosedWithoutManagementGrants()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true);
        var result = await h.Execute(h.Claim());
        Assert.Equal(ScheduleOccurrenceReason.Unauthorized, result.Reason); Assert.Equal(0, h.Feed.Calls);
    }

    [Fact]
    public async Task ExistingIdentityAccountDoesNotConstituteStandingConsent()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true);
        using var scope = h.Factory.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin");
        Assert.NotNull(user);
        var occurrence = h.Claim().Occurrence! with { Owner = user.Id };
        Assert.False(h.Factory.Services.GetRequiredService<IScheduledExecutionAuthorization>().IsAuthorized(new(user.Id), occurrence, default));
        Assert.Same(h.Store, h.Factory.Services.GetRequiredService<IScheduledExecutionStore>());
        Assert.Equal(0, h.Feed.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownExecutionFailureAndUncertainRemoteOutcomeRemainDistinct(bool uncertain)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc); var claim = h.Claim();
        rpc.FailAfterAdd = uncertain; h.Acquirer.Fail = !uncertain;
        var result = await h.Execute(claim);
        Assert.Equal(uncertain ? ScheduleOccurrenceState.ReconciliationRequired : ScheduleOccurrenceState.Finished, result.State);
        var receipt = h.Store.Get("owner", result.ExecutionId!)!;
        Assert.Equal(uncertain ? "reconciliation-required" : "partial", receipt.Status);
        Assert.Equal(uncertain ? 1 : 0, rpc.Adds);
        Assert.Equal(ScheduleClaimStatus.Existing, h.Store.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, h.Fingerprint).Status);
    }

    [Fact]
    public async Task FailureAfterHandoffPreservesReceiptWithoutReplay()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc); var claim = h.Claim();
        h.Feed.Before = () => throw new InvalidOperationException("injected process boundary");
        var result = await h.Execute(claim);
        Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, result.State); Assert.NotNull(result.ExecutionId);
        Assert.Equal(0, h.Acquirer.Calls); Assert.Equal(0, rpc.Adds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentDispatchConflictObservesWinnerWithoutChangingItsOutcome(bool gateTimeout)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var claim = h.Claim();
        using var validated = new ManualResetEventSlim(); using var proceed = new ManualResetEventSlim();
        using var acquiring = new ManualResetEventSlim(); using var finish = new ManualResetEventSlim();
        int checks = 0;
        h.Authorization.Before = () =>
        {
            if (Interlocked.Increment(ref checks) != 1) return;
            validated.Set(); Assert.True(proceed.Wait(TimeSpan.FromSeconds(15)));
        };
        h.Acquirer.Before = () =>
        {
            acquiring.Set();
            if (gateTimeout) Assert.True(finish.Wait(TimeSpan.FromSeconds(15)));
        };
        var winner = h.Execute(claim);
        Task<ScheduleOccurrence>? loser = null;
        try
        {
            Assert.True(validated.Wait(TimeSpan.FromSeconds(10)));
            // ExecuteScheduled validates Claimed synchronously, then awaits the occupied gate.
            loser = h.Execute(claim); Assert.False(loser.IsCompleted);
            proceed.Set();
            if (gateTimeout)
            {
                Assert.True(acquiring.Wait(TimeSpan.FromSeconds(10)));
                var running = h.Store.GetOccurrence("owner", claim.Occurrence!.Id)!;
                Assert.Equal(ScheduleOccurrenceState.Running, running.State);
                var audit = h.Store.GetOccurrenceTransitions("owner", running.Id);
                var observed = await loser.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(running, observed);
                Assert.Equal(audit, h.Store.GetOccurrenceTransitions("owner", running.Id));
                finish.Set();
            }
            var completed = await winner.WaitAsync(TimeSpan.FromSeconds(15));
            var rejected = await loser.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(completed.ExecutionId, rejected.ExecutionId);
            if (!gateTimeout) Assert.Equal(completed, rejected);
            Assert.Equal(ScheduleOccurrenceState.Finished, completed.State);
            Assert.Single(h.Store.List("owner")); Assert.Equal(1, h.Acquirer.Calls); Assert.Equal(1, rpc.Adds);
            var transitions = h.Store.GetOccurrenceTransitions("owner", completed.Id);
            Assert.Equal(new[] { ScheduleOccurrenceState.Claimed, ScheduleOccurrenceState.Running, ScheduleOccurrenceState.Finished }, transitions.Select(t => t.To));
        }
        finally
        {
            proceed.Set(); finish.Set();
            await winner.WaitAsync(TimeSpan.FromSeconds(15));
            if (loser is not null) await loser.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedSqliteFailureIsNotReportedAsDispatchConflict(bool authorizationDenied)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var claim = h.Claim(); h.Authorization.Allowed = !authorizationDenied;
        using (var db = new SqliteConnection($"Data Source={Path.Combine(h.Fixture.DirectoryPath, "executions.sqlite")};Pooling=False"))
        {
            db.Open(); using var sql = db.CreateCommand();
            sql.CommandText = "CREATE TRIGGER reject_dispatch BEFORE UPDATE ON schedule_occurrences BEGIN SELECT RAISE(ABORT,'injected storage failure'); END";
            sql.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<SqliteException>(() => h.Execute(claim));
        Assert.Equal(claim.Occurrence, h.Store.GetOccurrence("owner", claim.Occurrence!.Id));
        Assert.Empty(h.Store.List("owner")); Assert.Equal(0, h.Feed.Calls); Assert.Equal(0, rpc.Adds);
    }

    [Fact]
    public async Task AbruptShutdownPreservesOriginalFailureAndRecoversUnresolvedReceiptWithoutRedelivery()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true",
            "transmission: true, notify: {task: {via: [{email: {}}]}}"));
        var claim = h.Claim();
        var failure = new ApplicationException("injected abrupt failure during notification delivery");
        Task shutdown = Task.CompletedTask;
        h.Notifier.Before = () =>
        {
            shutdown = Task.Run(h.Store.Dispose);
            Assert.True(SpinWait.SpinUntil(() => h.Store.IsStopping, TimeSpan.FromSeconds(10)));
            Assert.False(shutdown.IsCompleted); // The admitted execution still owns its receipt.
            throw failure;
        };
        try { Assert.Same(failure, await Assert.ThrowsAsync<ApplicationException>(() => h.Execute(claim))); }
        finally { await shutdown.WaitAsync(TimeSpan.FromSeconds(15)); }

        var services = h.Factory.Services;
        var configuration = services.GetRequiredService<IConfiguration>();
        string executionId;
        using (var inspect = new ExecutionHistoryStore(configuration, readOnly: true))
        {
            var unresolved = Assert.Single(inspect.InspectScheduleRecovery("owner"));
            Assert.Equal(ScheduleOccurrenceState.Running, unresolved.State);
            executionId = Assert.IsType<string>(unresolved.ExecutionId);
            Assert.Equal("completed", inspect.Get("owner", executionId)!.Status);
            Assert.Equal("in-progress", Assert.Single(inspect.Attempts("owner", executionId)).Status);
            Assert.Equal(2, inspect.GetOccurrenceTransitions("owner", unresolved.Id).Count);
        }
        using (var recovered = new ExecutionHistoryStore(configuration))
        {
            var unresolved = Assert.Single(recovered.InspectScheduleRecovery("owner"));
            Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, unresolved.State);
            Assert.Equal(executionId, unresolved.ExecutionId);
            Assert.Equal(ScheduleOccurrenceReason.ProcessInterrupted, unresolved.Reason);
            Assert.Equal("interrupted", Assert.Single(recovered.Attempts("owner", executionId)).Status);
            Assert.Equal(3, recovered.GetOccurrenceTransitions("owner", unresolved.Id).Count);
            var coordinator = new TaskExecutionCoordinator(services.GetRequiredService<RssSimulations>(),
                services.GetRequiredService<ImportedSources>(), configuration, h.Acquirer, recovered,
                new TransmissionSubmissionService(rpc.Client, recovered, configuration), services.GetRequiredService<ExecutionGate>(),
                services.GetRequiredService<NativeStateStore>(), services.GetRequiredService<NotificationService>(),
                services.GetRequiredService<ILogger<TaskExecutionCoordinator>>(), h.Authorization);
            var existing = recovered.ClaimOccurrence("owner", "schedule", 1, h.Clock.Now, h.Fingerprint);
            Assert.Equal(ScheduleClaimStatus.Existing, existing.Status);
            await Assert.ThrowsAsync<ExecutionProblem>(() => coordinator.ExecuteScheduled(new("owner"), existing, default));
            await Assert.ThrowsAsync<ExecutionProblem>(() => coordinator.ExecuteScheduled(new("owner"), claim, default));
        }
        using (var restarted = new ExecutionHistoryStore(configuration))
        {
            Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, Assert.Single(restarted.InspectScheduleRecovery("owner")).State);
            Assert.Equal(3, restarted.GetOccurrenceTransitions("owner", claim.Occurrence!.Id).Count);
        }
        Assert.Equal(1, rpc.Adds); Assert.Equal(1, h.Acquirer.Calls); Assert.Equal(1, h.Notifier.Calls);
    }

    [Theory]
    [InlineData(NotificationStatus.Delivered, false)]
    [InlineData(NotificationStatus.Failed, false)]
    [InlineData(NotificationStatus.Interrupted, true)]
    public async Task NotificationsRetainExistingDurableOrderingAndUncertainty(NotificationStatus status, bool uncertain)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true",
            "transmission: true, notify: {task: {via: [{email: {}}]}}"));
        var claim = h.Claim(); h.Notifier.Status = status;
        h.Notifier.Before = () =>
        {
            var occurrence = h.Store.GetOccurrence("owner", claim.Occurrence!.Id)!;
            Assert.Equal(ScheduleOccurrenceState.Running, occurrence.State);
            Assert.Equal("registered", h.Store.Registration("owner", occurrence.ExecutionId!)!.State);
            Assert.Equal("completed", h.Store.Get("owner", occurrence.ExecutionId!)!.Status);
        };
        var result = await h.Execute(claim);
        Assert.Equal(1, rpc.Adds); Assert.Equal(1, h.Notifier.Calls);
        Assert.Equal(uncertain ? ScheduleOccurrenceState.ReconciliationRequired : ScheduleOccurrenceState.Finished, result.State);
        Assert.Equal(NotificationStatusText.Word(status), Assert.Single(h.Store.Get("owner", result.ExecutionId!)!.Notifications!).Status);
        await Assert.ThrowsAsync<ExecutionProblem>(() => h.Execute(claim)); Assert.Equal(1, h.Notifier.Calls);
    }

    [Fact]
    public async Task LostNotificationOutcomeRemainsUncertainWithoutResubmissionOrRedelivery()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true",
            "transmission: true, notify: {task: {via: [{email: {}}]}}"));
        var claim = h.Claim();
        h.Notifier.Before = () =>
        {
            using var db = new SqliteConnection($"Data Source={Path.Combine(h.Fixture.DirectoryPath, "executions.sqlite")};Pooling=False");
            db.Open(); using var sql = db.CreateCommand();
            sql.CommandText = "CREATE TRIGGER lose_outcome BEFORE INSERT ON notification_attempts WHEN NEW.status='delivered' BEGIN SELECT RAISE(ABORT,'injected'); END";
            sql.ExecuteNonQuery();
        };
        var result = await h.Execute(claim);
        Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, result.State);
        Assert.Equal("interrupted", Assert.Single(h.Store.Get("owner", result.ExecutionId!)!.Notifications!).Status);
        Assert.Equal(1, rpc.Adds); Assert.Equal(1, h.Notifier.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualAndScheduledExecutionShareGateWithBoundedScheduledWait(bool timeout)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc);
        var manual = h.Coordinator.Plan("owner", "fixture_task", null, default); var claim = h.Claim();
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        h.Acquirer.Before = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(20))); };
        var active = h.Coordinator.Execute("owner", manual.Id, default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        try
        {
            var scheduled = h.Execute(claim);
            if (timeout)
            {
                var blocked = await scheduled.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(ScheduleOccurrenceReason.Busy, blocked.Reason); Assert.Null(blocked.ExecutionId);
            }
            else
            {
                await Task.Delay(150); Assert.False(scheduled.IsCompleted); release.Set();
                var result = await scheduled;
                Assert.Equal(ScheduleOccurrenceState.Finished, result.State);
            }
        }
        finally { release.Set(); await active; }
        Assert.Equal(1, rpc.Adds); // Shared reservations suppress the second submission.
    }
}
