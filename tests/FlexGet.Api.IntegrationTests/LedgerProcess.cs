using System.Globalization;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Notifications;
using Microsoft.Extensions.Configuration;

namespace FlexGet.Api.IntegrationTests
{
    // A real independent process with a stdin/stdout barrier protocol. Never deployed with the API.
    internal static class LedgerProcess
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Length == 3 && args[0] == "--aspire-initialize") return AspireInitializationTests.Run(args[1], args[2]);
            if (args.Length >= 1 && args[0] == "--aspire-api")
            {
                // A storage refusal is never turned into an exit code here: only the application's own
                // process decides that, and the tests of refusals start that process (S4D).
                try { await Program.Main(args[1..]); return Environment.ExitCode; }
                catch (Exception error) when (error is not (FlexGet.Api.Authority.InstallationStorageException or FlexGet.Api.Configuration.SourceStorageException))
                { Console.Error.WriteLine(error.GetType().Name + ": " + error.Message); return 1; }
            }
            if (args.Length == 3 && args[0] == "--provision-crash") return InstallationStorageTests.Crash(args[1], args[2]);
            if (args.Length == 4 && args[0] == "--source-crash") return SourceStorageProtectionTests.Crash(args[1], args[2], args[3]);
            if (args.Length == 3 && args[0] == "--shutdown-ownership") return await ShutdownOwnershipProcess.Run(args[1], bool.Parse(args[2]));
            if (args.Length == 3 && args[0] == "--hosted-scheduler-crash") return await HostedSchedulerTests.RunCrash(args[1], args[2]);
            if (args.Length == 3 && args[0] == "--schedule-dispatch-crash") return ScheduleLedgerProcess.DispatchCrash(args[1], args[2]);
            if (args.Length == 2 && args[0] == "--schedule-claim-crash") return ScheduleLedgerProcess.Run(args[1]);
            if (args.Length > 0 && args[0] == "--notification-crash") return await Crash(args);
            if (args.Length == 4 && args[0] == "--authority-crash") return await NativeReleaseEventTests.CrashChild(args[1], args[2], args[3]);
            if (YamlRecursionRegressionTests.Handles(args)) return YamlRecursionRegressionTests.Child(args[1], args[2]);
            if (args.Length != 2 || args[0] != "--ledger-process") return 2;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["FLEXGET_EXECUTION_DB"] = args[1], ["FLEXGET_TRANSMISSION_ENABLED"] = "true",
                ["FLEXGET_TRANSMISSION_RPC_URL"] = "http://127.0.0.1:9091/transmission/rpc" }).Build();
            ExecutionHistoryStore? store = null;
            var rpc = new Rpc();
            using var proceed = new ManualResetEventSlim();
            Task<ExecutionEntry>? submission = null;
            Say(new { status = "ready" });
            try
            {
                while (Console.ReadLine() is { } command)
                {
                    try
                    {
                        switch (command)
                        {
                            case "open": case "open-readonly":
                                store = new(config, readOnly: command == "open-readonly");
                                Say(new { status = command == "open" ? "owned" : "reader" }); break;
                            case "start": case "start-uncertain": case "start-hang":
                                rpc.Uncertain = command == "start-uncertain";
                                rpc.Hang = command == "start-hang";
                                var record = Record("live", "acquiring");
                                store!.Save("owner", record);
                                store.SaveStateKeys("owner", "live", "E1", ["tmdb_id=42"]);
                                var service = new TransmissionSubmissionService(rpc, store, config);
                                submission = Task.Run(() => service.Submit("owner", record, 0,
                                    TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('a', 40)), TransmissionSettings.Read(config),
                                    [store.Identity("tmdb_id=42")], () => { Say(new { status = "reserved" }); proceed.Wait(); }, default));
                                break;
                            case "send": proceed.Set(); break; // The add itself answers.
                            case "finish":
                                proceed.Set();
                                var entry = await submission!;
                                Say(new { status = entry.Status, adds = rpc.Adds }); break;
                            case "attempt":
                                var attempt = new TransmissionSubmissionService(rpc, store!, config);
                                attempt.Submit("owner", Record("other", "acquiring"), 0,
                                    TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('b', 40)), TransmissionSettings.Read(config),
                                    [store!.Identity("tmdb_id=42")], () => { }, default);
                                Say(new { status = "attempted", adds = rpc.Adds }); break;
                            case "seed-interrupted":
                                store!.Save("owner", Record("interrupted", "acquiring"));
                                if (!store.Reserve([store.Identity("tmdb_id=99")], "interrupted", "E1", new string('c', 40), "fixture")) return 3;
                                Say(new { status = "seeded" }); break;
                            case "state":
                                Say(new { status = "state", movie = store!.HasIdentity(store.Identity("tmdb_id=42")),
                                    interrupted = store.HasIdentity(store.Identity("tmdb_id=99")),
                                    entry = store.Get("owner", "live")?.Entries[0].Status, adds = rpc.Adds, verifies = rpc.Verifies }); break;
                            case "dispose":
                                store?.Dispose(); store = null; Say(new { status = "released" }); break;
                            case "exit": return 0;
                            default: return 2;
                        }
                    }
                    catch (ExecutionProblem e) { Say(new { status = e.Message, adds = rpc.Adds, verifies = rpc.Verifies }); }
                }
                return 0;
            }
            finally { proceed.Set(); if (submission is not null) await submission; store?.Dispose(); }
        }

        private static ExecutionRecord Record(string id, string status) => new(id, "fixture_task", "fixture", "execute", "running",
            DateTimeOffset.UtcNow, null, [new("E1", "Movie", "accepted", status, "fixture", new string('a', 40))]);

        /// <summary>
        /// A process that stops in the middle of a notification delivery. The intent of the
        /// notifier is persisted, and depending on its mode the process stops before the notifier
        /// is contacted or after the remote service accepted the message. The outcome of the
        /// attempt is never persisted, so the ledger the parent process opens is the ledger of an
        /// interrupted delivery.
        /// </summary>
        private static async Task<int> Crash(string[] args)
        {
            // The mode is "before" when the process stops before the notifier is contacted and
            // "after" when it stops after the remote service accepted the message.
            if (args.Length != 4) return 2;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["FLEXGET_EXECUTION_DB"] = args[1] }).Build();
            using var store = new ExecutionHistoryStore(config);
            if (args[2] == "registration")
            {
                // The process stops after the registration of the notifications was opened and
                // before the completion of the execution. The registration of the notifications
                // is therefore interrupted, and the expected set of the notifications is
                // unknown: no notifier is contacted and no outcome is claimed.
                var running = new ExecutionRecord("exec-interrupted", "fixture_task", "fixture", "execute", "running",
                    DateTimeOffset.UtcNow, null,
                    [new("E1", "Show S01E01 1080p", "accepted", "submitted", "fixture")]);
                store.BeginRegistration("owner", "exec-interrupted");
                store.Save("owner", running);
                Say(new { status = "interrupted-before-registration" });
                await Task.Delay(Timeout.InfiniteTimeSpan);
                return 0;
            }
            var record = new ExecutionRecord("exec-interrupted", "fixture_task", "fixture", "execute", "completed",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [new("E1", "Show S01E01 1080p", "accepted", "submitted", "fixture")]);
            store.Save("owner", record);
            store.SaveIntent("owner", new NotificationIntent("exec-interrupted", "entries.0", "email", "E1", DateTimeOffset.UtcNow));
            if (args[2] == "before")
            {
                // The process stops after the intent was persisted and before the notifier was
                // contacted. The remote service never saw a message.
                Say(new { status = "interrupted-before-delivery" });
                await Task.Delay(Timeout.InfiniteTimeSpan);
                return 0;
            }
            store.SaveAttempt("owner", new NotificationAttempt("exec-interrupted", "entries.0", "email", "E1",
                NotificationAttempt.InProgressStatus, StartedAt: DateTimeOffset.UtcNow));
            var settings = new EmailNotificationSettings(["someone@example.com"], EmailNotificationSettings.DefaultFrom,
                "127.0.0.1", int.Parse(args[3], CultureInfo.InvariantCulture), null, null, false, false, false);
            var transport = new SmtpNotificationTransport(settings);
            NotificationTransportResult result = await transport.Deliver(
                new NotificationRequest("Show S01E01 1080p", "The body of the message.", false, "fixture_task", "E1"), default);
            // The remote service accepted the message and the process stops before the outcome
            // is persisted. The outcome of this attempt is unknown.
            Say(new { status = result.Status == NotificationStatus.Delivered ? "accepted-before-persistence" : "not-accepted", code = result.Code });
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 0;
        }
        private static void Say(object value) { Console.WriteLine(JsonSerializer.Serialize(value)); Console.Out.Flush(); }
        private sealed class Rpc : ITransmissionClient
        {
            internal int Adds, Verifies;
            internal bool Uncertain, Hang;
            public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation)
            { Verifies++; return Task.FromResult(new TransmissionSession(16, true)); }
            public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation) => Task.FromResult<TorrentSubmission?>(null);
            public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
            { Adds++; if (Hang) { Say(new { status = "adding" }); Thread.Sleep(Timeout.Infinite); } if (Uncertain) throw new IOException("simulated uncertain add"); return Task.FromResult(new TorrentSubmission(7, payload.Hash, false)); }
        }
    }
}
