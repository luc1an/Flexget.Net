using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Notifications;
using FlexGet.TemplateCompiler;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A notification is a secondary effect of a confirmed execution. It is delivered after the
    /// receipt is complete, its failure never changes the outcome of the execution, a preview and
    /// a simulation never deliver one, and a repeated confirmation never delivers it twice.
    /// </summary>
    public sealed class NotificationDeliveryTests
    {
        private const string EmailEntries =
            "    notify:\n      entries:\n        what: [entries]\n        title: '{{title}}'\n" +
            "        message: '{{series_name}} season {{series_season}} episode {{series_episode}} (Task: {{task}})'\n" +
            "        via:\n          - email:\n              to: someone@example.com\n              smtp_host: mail.invalid\n" +
            "              smtp_port: 587\n              smtp_username: fixture-user\n              smtp_password: fixture-password\n              smtp_tls: true\n";

        private const string EmailTask =
            "    notify:\n      task:\n        title: 'Task {{task}}'\n        via:\n          - email:\n" +
            "              to: someone@example.com\n              smtp_host: mail.invalid\n";

        private const string UnsupportedNotifier =
            "    notify:\n      entries:\n        what: [entries]\n        via:\n          - telegram:\n              to: someone@example.com\n";

        private sealed class Feed : IConfiguredRssFetcher
        {
            public bool SecondEpisode;
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) =>
                Encoding.UTF8.GetBytes("<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E01 1080p</title><link>https://fixture.invalid/PRIVATE_TORRENT</link></item>" +
                    (SecondEpisode ? "<item><title>Show S01E02 1080p</title><link>https://fixture.invalid/second</link></item>" : "") + "</channel></rss>");
        }

        private sealed class FakeAcquirer : ITorrentAcquirer
        {
            public int Calls;
            public Action? Before;
            public string Name = "Show.S01E01.1080p.mkv";
            public Func<string, ITorrentPayload>? Payload;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Calls++;
                Before?.Invoke();
                cancellation.ThrowIfCancellationRequested();
                return Payload is not null ? Payload(url) : TorrentMetainfo.Parse(TransmissionTests.Metainfo(Name));
            }
        }

        /// <summary>A transport that records every message and answers with a fixed outcome.</summary>
        private sealed class FakeTransport(Func<NotificationRequest, NotificationTransportResult> onDeliver) : INotificationTransport
        {
            public string Mechanism => "email";
            public List<NotificationRequest> Requests { get; } = [];
            public Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
            {
                lock (Requests) Requests.Add(request);
                return Task.FromResult(onDeliver(request));
            }
        }

        /// <summary>
        /// A factory that binds the two supported mechanisms to one transport and refuses every
        /// other mechanism exactly like the real factory does.
        /// </summary>
        private sealed class FakeFactory(FakeTransport transport) : INotificationTransportFactory
        {
            public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration) =>
                mechanism is "email" or "flexget_webhook"
                    ? new NotificationTransportBinding(transport, NotificationStatus.Delivered)
                    : new NotificationTransportBinding(null, NotificationStatus.Unsupported, "notification-mechanism-unsupported");
        }

        /// <summary>
        /// A ledger whose terminal notification outcome cannot be written. The failure of the
        /// write is the interruption of the outcome persistence: the attempt stays in-progress in
        /// the ledger, so its outcome stays unknown.
        /// </summary>
        private sealed class Ledger(ExecutionHistoryStore inner) : IExecutionHistoryStore
        {
            /// <summary>True when the outcome of a notification cannot be persisted.</summary>
            public bool FailOutcome;
            /// <summary>
            /// True when the registration of the notifications cannot be written. The completion
            /// of the execution and the registration of its notifications are one transaction, so
            /// the failure of that transaction is the failure of the whole completion phase.
            /// </summary>
            public bool FailRegistration;
            /// <summary>True when not even the interrupted registration can be written.</summary>
            public bool FailInterruptedRegistration;
            public IDisposable AcquireExecutionLease() => inner.AcquireExecutionLease();
            public void EnsureOwnership() => inner.EnsureOwnership();
            public string Identity(string value) => inner.Identity(value);
            public void Save(string owner, ExecutionRecord record) => inner.Save(owner, record);
            public ExecutionRecord? Get(string owner, string id) => inner.Get(owner, id);
            public ExecutionRecord[] List(string owner) => inner.List(owner);
            public ExecutionHistoryPage Query(string owner, ExecutionHistoryFilter filter, int page, int perPage) => inner.Query(owner, filter, page, perPage);
            public bool Reserve(string[] identities, string executionId, string entryId, string hash, string endpoint, SubmissionIntent? intent = null) => inner.Reserve(identities, executionId, entryId, hash, endpoint, intent);
            public bool BeginRemoteSubmission(string owner, ExecutionRecord record, string entryId, string[] identities) => inner.BeginRemoteSubmission(owner, record, entryId, identities);
            public void SaveOutcome(string owner, ExecutionRecord record, string entryId, IntentOutcome outcome, string[]? release = null) => inner.SaveOutcome(owner, record, entryId, outcome, release);
            public void Release(string[] identities, string executionId, string entryId) => inner.Release(identities, executionId, entryId);
            public bool HasIdentity(string identity) => inner.HasIdentity(identity);
            public string? Endpoint(string executionId, string entryId) => inner.Endpoint(executionId, entryId);
            public void SaveStateKeys(string owner, string executionId, string entryId, string[] keys) => inner.SaveStateKeys(owner, executionId, entryId, keys);
            public string[]? StateKeys(string owner, string executionId, string entryId) => inner.StateKeys(owner, executionId, entryId);
            public void SaveIntent(string owner, NotificationIntent intent) => inner.SaveIntent(owner, intent);
            public void BeginRegistration(string owner, string executionId) => inner.BeginRegistration(owner, executionId);
            public void Complete(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents)
            {
                if (FailRegistration) throw new IOException("The notification registration could not be written.");
                inner.Complete(owner, record, intents);
            }
            public void CompleteWithInterruptedRegistration(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents)
            {
                if (FailInterruptedRegistration) throw new IOException("The ledger could not be written.");
                inner.CompleteWithInterruptedRegistration(owner, record, intents);
            }
            public NotificationAttempt[] Attempts(string owner, string executionId) => inner.Attempts(owner, executionId);
            public void SaveAttempt(string owner, NotificationAttempt attempt)
            {
                // The intent and the in-progress state are written; the outcome is not.
                if (FailOutcome && attempt.Status is not (NotificationAttempt.PendingStatus or NotificationAttempt.InProgressStatus))
                    throw new IOException("The outcome of the notification could not be persisted.");
                inner.SaveAttempt(owner, attempt);
            }
        }

        private static void Seed(ApiFixture fixture, string notify)
        {
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath,
                "templates: {base: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: true}}]}}\n" +
                "tasks:\n  fixture_task:\n    template: base\n    rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'\n" +
                "    transmission: true\n" + notify);
        }

        private static WebApplicationFactory<Program> Factory(ApiFixture fixture, ControlledExecutionTests.Rpc rpc,
            Feed feed, FakeAcquirer acquire, FakeTransport transport, bool failOutcome = false,
            bool failRegistration = false, bool failInterruptedRegistration = false)
        {
            var factory = fixture.CreateFactory().WithWebHostBuilder(b =>
            {
                b.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                b.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                b.ConfigureServices(s =>
                {
                    s.RemoveAll<IConfiguredRssFetcher>(); s.AddSingleton<IConfiguredRssFetcher>(feed);
                    s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(acquire);
                    s.RemoveAll<ITransmissionClient>(); s.AddSingleton(rpc.Client);
                    s.RemoveAll<INotificationTransportFactory>(); s.AddSingleton<INotificationTransportFactory>(new FakeFactory(transport));
                    s.RemoveAll<IExecutionHistoryStore>();
                    s.AddSingleton<ExecutionHistoryStore>(); s.AddSingleton<Ledger>();
                    s.AddSingleton<IExecutionHistoryStore>(sp => sp.GetRequiredService<Ledger>());
                    // Keep hosted discovery on the same native ledger behind the receipt-only
                    // failure injector, rather than casting that injector to scheduling contracts.
                    s.RemoveAll<IScheduleDiscovery>();
                    s.AddSingleton<IScheduleDiscovery>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                    s.RemoveAll<FlexGet.Scheduling.IScheduleRepository>();
                    s.AddSingleton<FlexGet.Scheduling.IScheduleRepository>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                    s.RemoveAll<FlexGet.Scheduling.IScheduleGrantRepository>();
                    s.AddSingleton<FlexGet.Scheduling.IScheduleGrantRepository>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                    s.RemoveAll<IScheduleRecoveryRepository>();
                    s.AddSingleton<IScheduleRecoveryRepository>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                });
            });
            if (failOutcome) factory.Services.GetRequiredService<Ledger>().FailOutcome = true;
            if (failRegistration) factory.Services.GetRequiredService<Ledger>().FailRegistration = true;
            if (failInterruptedRegistration) factory.Services.GetRequiredService<Ledger>().FailInterruptedRegistration = true;
            return factory;
        }


        private static async Task<JsonElement> Plan(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static async Task<JsonElement> Confirm(HttpClient client, JsonElement plan)
        {
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static JsonElement[] Deliveries(JsonElement receipt) =>
            receipt.GetProperty("notifications").EnumerateArray().ToArray();

        [Fact]
        public async Task ASuccessfulNotificationIsDeliveredAfterTheConfirmedExecution()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            Assert.Equal("eligible", plan.GetProperty("entries")[0].GetProperty("status").GetString());
            // A preview never delivers a notification.
            Assert.Empty(transport.Requests);
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            var request = Assert.Single(transport.Requests);
            Assert.Equal("fixture_task", request.Task);
            Assert.Equal("E1", request.EntryId);
            Assert.Equal("Show S01E01 1080p", request.Title);
            Assert.Contains("fixture_task", request.Body);
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("email", delivery.GetProperty("mechanism").GetString());
            Assert.Equal("delivered", delivery.GetProperty("status").GetString());
            Assert.Equal("E1", delivery.GetProperty("entryId").GetString());
        }

        [Fact]
        public async Task AFailingNotificationNeverChangesASuccessfulSubmission()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => new NotificationTransportResult(NotificationStatus.Failed, "notification-smtp-connection-failed"));
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            // The submission succeeded and is never repeated.
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("completed", receipt.GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            // The failure of the notification is recorded separately.
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("failed", delivery.GetProperty("status").GetString());
            Assert.Equal("notification-smtp-connection-failed", delivery.GetProperty("code").GetString());
            // The receipt is durable and the outcome of the execution is unchanged.
            var history = JsonDocument.Parse(await client.GetStringAsync("/api/execution/history")).RootElement;
            Assert.Equal("completed", history[0].GetProperty("status").GetString());
        }

        [Fact]
        public async Task AFailingNotificationNeverHidesAFailedExecution()
        {
            using var f = new ApiFixture(); Seed(f, EmailTask);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var acquire = new FakeAcquirer { Before = () => throw new ExecutionProblem("torrent-request-failed") };
            var transport = new FakeTransport(_ => new NotificationTransportResult(NotificationStatus.Failed, "notification-smtp-connection-failed"));
            using var factory = Factory(f, rpc, new Feed(), acquire, transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            // The execution failed and its outcome is preserved.
            Assert.Equal("failed", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("partial", receipt.GetProperty("status").GetString());
            Assert.Equal(0, rpc.Adds);
            // The failure of the notification is recorded next to it.
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("failed", delivery.GetProperty("status").GetString());
            Assert.Single(transport.Requests);
        }

        [Fact]
        public async Task APreviewAndASimulationNeverDeliverANotification()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            using var simulation = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true });
            simulation.EnsureSuccessStatusCode();
            // Neither the preview nor the simulation delivers a message.
            Assert.Empty(transport.Requests);
            Assert.Equal(0, rpc.Adds);
            Assert.Equal("[]", await client.GetStringAsync("/api/execution/history"));
            // Only the confirmed execution delivers one.
            await Confirm(client, plan);
            Assert.Single(transport.Requests);
        }

        [Fact]
        public async Task ARepeatedConfirmationNeverDeliversANotificationTwice()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            var replay = await Confirm(client, plan);
            // The receipt of the first confirmation is returned unchanged.
            Assert.Equal(receipt.GetRawText(), replay.GetRawText());
            Assert.Equal(1, rpc.Adds);
            Assert.Single(transport.Requests);
        }

        [Theory]
        [InlineData("telegram")]
        [InlineData("custom-notifier")]
        public async Task AnUnsupportedMechanismIsNeverReportedAsDelivered(string mechanism)
        {
            using var f = new ApiFixture(); Seed(f, UnsupportedNotifier.Replace("telegram", mechanism));
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal(mechanism, delivery.GetProperty("mechanism").GetString());
            Assert.Equal("unsupported", delivery.GetProperty("status").GetString());
            Assert.Equal("notification-mechanism-unsupported", delivery.GetProperty("code").GetString());
            Assert.Empty(transport.Requests);
            using var history = JsonDocument.Parse(await client.GetStringAsync("/api/execution/history"));
            Assert.Equal(delivery.GetRawText(), Assert.Single(Deliveries(history.RootElement[0])).GetRawText());
            Assert.Equal(receipt.GetRawText(), (await Confirm(client, plan)).GetRawText());
            Assert.Equal(1, rpc.Adds);
        }

        [Fact]
        public async Task TheCredentialsOfANotificationAreNeverExposed()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            // The password of the notifier is never part of the receipt, of a diagnostic or of
            // the message that is delivered.
            Assert.DoesNotContain("fixture-password", receipt.GetRawText());
            Assert.DoesNotContain("fixture-password", await client.GetStringAsync("/api/execution/history"));
            var request = Assert.Single(transport.Requests);
            Assert.DoesNotContain("fixture-password", request.Body);
            Assert.DoesNotContain("fixture-password", request.Title);
            // The destination of a notifier is never part of the receipt either: the identity of
            // the notifier names the section and the ordinal of the notifier and nothing else.
            Assert.DoesNotContain("someone@example.com", receipt.GetRawText());
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("entries.0", delivery.GetProperty("identity").GetString());
            Assert.Equal("email", delivery.GetProperty("mechanism").GetString());
        }

        [Fact]
        public async Task ACancelledNotificationIsNeverReportedAsDelivered()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => throw new OperationCanceledException());
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            // The submission is unchanged and the cancelled delivery is not a delivery.
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("failed", delivery.GetProperty("status").GetString());
            Assert.Equal("notification-cancelled", delivery.GetProperty("code").GetString());
        }

        [Fact]
        public async Task TheReservationAndTheEntryOrderSurviveTheNotification()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var feed = new Feed { SecondEpisode = true };
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var acquire = new FakeAcquirer { Payload = url => TorrentMetainfo.Parse(TransmissionTests.Metainfo(url.EndsWith("second", StringComparison.Ordinal) ? "Show.S01E02.mkv" : "Show.S01E01.mkv")) };
            using var factory = Factory(f, rpc, feed, acquire, transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            // The order of the entries of the plan is the order of the execution.
            Assert.Equal(["E1", "E2"], receipt.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()));
            Assert.Equal(["E1", "E2"], transport.Requests.Select(request => request.EntryId));
            Assert.Equal(2, rpc.Adds);
            // The reservation of the first execution keeps the second one from submitting again.
            var next = await Plan(client);
            Assert.Equal(["native-receipt-present", "native-receipt-present"],
                next.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("status").GetString()));
        }

        [Fact]
        public async Task AnOutcomeThatCouldNotBePersistedIsNeverReportedAsDelivered()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport, failOutcome: true);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var receipt = await Confirm(client, await Plan(client));
            // The message reached the remote service and the submission is unchanged.
            Assert.Single(transport.Requests);
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("completed", receipt.GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            // The outcome of the delivery was not written, so it is not claimed: the attempt is
            // interrupted, never delivered and never definitely failed.
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("interrupted", delivery.GetProperty("status").GetString());
            Assert.Null(delivery.GetProperty("code").GetString());
        }

        [Fact]
        public async Task ARepeatedConfirmationNeverRepeatsTheSubmissionAfterAFailedOutcome()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport, failOutcome: true);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            var replay = await Confirm(client, plan);
            // The receipt of the first confirmation is returned unchanged and the interrupted
            // attempt is never retried: the submission and the delivery happen once.
            Assert.Equal(receipt.GetRawText(), replay.GetRawText());
            Assert.Equal(1, rpc.Adds);
            Assert.Single(transport.Requests);
            var delivery = Assert.Single(Deliveries(replay));
            Assert.Equal("interrupted", delivery.GetProperty("status").GetString());
        }

        [Fact]
        public async Task AnInterruptedNotificationRegistrationIsNeverReportedAsDelivered()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport, failRegistration: true);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            // The submission succeeded and it is never repeated.
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
            Assert.Equal("completed", receipt.GetProperty("status").GetString());
            Assert.Equal(1, rpc.Adds);
            // The notifier was never contacted: a registration that was not written is not a
            // delivery and its outcome is never claimed.
            Assert.Empty(transport.Requests);
            // The interruption of the registration is explicit on the receipt.
            var delivery = Assert.Single(Deliveries(receipt));
            Assert.Equal("entries.0", delivery.GetProperty("identity").GetString());
            Assert.Equal("interrupted", delivery.GetProperty("status").GetString());
            Assert.Equal("notification-registration-interrupted", delivery.GetProperty("code").GetString());
            // A repeated confirmation returns the same receipt and never contacts the notifier.
            var replay = await Confirm(client, plan);
            Assert.Equal(receipt.GetRawText(), replay.GetRawText());
            Assert.Equal(1, rpc.Adds);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task ALedgerThatCannotBeWrittenNeverLeavesACompletedExecutionWithoutItsNotifications()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            string owner, receiptId;
            using (var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport,
                failRegistration: true, failInterruptedRegistration: true))
            {
                using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
                owner = await NativeStateTests.OwnerId(factory);
                var plan = await Plan(client);
                receiptId = plan.GetProperty("id").GetString()!;
                using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = receiptId, confirm = true });
                // The ledger cannot be written at all: the failure is reported and never hidden.
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                // The submission happened once and the notifier was never contacted.
                Assert.Equal(1, rpc.Adds);
                Assert.Empty(transport.Requests);
                // A repeated confirmation returns the durable receipt of the execution and never
                // repeats the submission.
                using var replay = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = receiptId, confirm = true });
                Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
                Assert.Equal(1, rpc.Adds);
                Assert.Empty(transport.Requests);
            }
            // The process stops here. The next process recovers the ledger.
            using var restarted = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            var store = restarted.Services.GetRequiredService<ExecutionHistoryStore>();
            var receipt = store.Get(owner, receiptId)!;
            // The execution never completed: it is never reported as a completed execution.
            Assert.NotEqual("completed", receipt.Status);
            // The registration of its notifications was interrupted explicitly.
            var registration = store.Registration(owner, receiptId)!;
            Assert.Equal("interrupted", registration.State);
            // The interruption is reported on the receipt and it is never a delivery.
            var delivery = Assert.Single(receipt.Notifications!);
            Assert.Equal("interrupted", delivery.Status);
            Assert.Equal("notification-registration-interrupted", delivery.Code);
            // The submission was never repeated by the recovery.
            Assert.Equal(1, rpc.Adds);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task ANotificationNeverChangesTheDecisionOfAnEntry()
        {
            using var f = new ApiFixture(); Seed(f, EmailEntries);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var transport = new FakeTransport(_ => new NotificationTransportResult(NotificationStatus.Failed, "notification-smtp-connection-failed"));
            using var factory = Factory(f, rpc, new Feed(), new FakeAcquirer(), transport);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client);
            var receipt = await Confirm(client, plan);
            // The decision of the preview is the decision of the receipt: a failed
            // notification never rejects an entry and never changes its status.
            Assert.Equal("accepted", plan.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.Equal("accepted", receipt.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.Equal("submitted", receipt.GetProperty("entries")[0].GetProperty("status").GetString());
        }
    }
}
