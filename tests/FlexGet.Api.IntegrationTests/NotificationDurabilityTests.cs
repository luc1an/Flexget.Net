using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Notifications;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The durable lifecycle of a notification. A process that stops in the middle of a delivery
    /// leaves a trace in the ledger, and the next process recovers that trace as an interrupted
    /// attempt: an attempt whose outcome is unknown is never reported as delivered and never as
    /// definitely failed, and it is never retried automatically.
    /// <para>
    /// The interruptions are produced by a real independent process that is terminated while it is
    /// in the middle of a delivery, and by a local SMTP server that counts the messages it
    /// received. No real SMTP server and no public endpoint is ever contacted.
    /// </para>
    /// </summary>
    public sealed class NotificationDurabilityTests
    {
        private const string Owner = "owner";
        private const string ExecutionId = "exec-interrupted";

        private static IConfiguration Config(string path) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_EXECUTION_DB"] = path }).Build();

        /// <summary>
        /// A real independent process that stops in the middle of a notification delivery. The
        /// process is terminated by the test, so the ledger it leaves behind is the ledger of an
        /// interrupted delivery.
        /// </summary>
        private sealed class Child : IAsyncDisposable
        {
            private readonly Process process;

            internal Child(string path, string mode, int port)
            {
                var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
                start.ArgumentList.Add("--notification-crash");
                start.ArgumentList.Add(path);
                start.ArgumentList.Add(mode);
                start.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
                process = Process.Start(start)!;
            }

            /// <summary>Reads the single line of status the process reports.</summary>
            internal async Task<JsonElement> Read()
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
                Assert.NotNull(line);
                return JsonDocument.Parse(line).RootElement.Clone();
            }

            /// <summary>Terminates the process without a graceful shutdown.</summary>
            internal async Task Kill()
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            public async ValueTask DisposeAsync()
            {
                if (!process.HasExited) await Kill();
                process.Dispose();
            }
        }

        [Fact]
        public async Task AnAttemptThatWasInterruptedBeforeItsDeliveryIsRecoveredAsInterrupted()
        {
            using var fixture = new ApiFixture();
            string path = Path.Combine(fixture.DirectoryPath, "executions.sqlite");
            await using var child = new Child(path, "before", 0);
            Assert.Equal("interrupted-before-delivery", (await child.Read()).GetProperty("status").GetString());
            // The process is terminated while its intent is durable and its delivery never began.
            await child.Kill();

            using var store = new ExecutionHistoryStore(Config(path));
            var attempt = Assert.Single(store.Attempts(Owner, ExecutionId));
            // The recovery reports the attempt as interrupted: its outcome is unknown.
            Assert.Equal(NotificationAttempt.InterruptedStatus, attempt.Status);
            Assert.True(attempt.IsInterrupted);
            var delivery = Assert.Single(store.Get(Owner, ExecutionId)!.Notifications!);
            Assert.Equal("interrupted", delivery.Status);
            Assert.NotEqual("delivered", delivery.Status);
            Assert.NotEqual("failed", delivery.Status);
        }

        [Fact]
        public async Task AnAttemptThatWasInterruptedAfterTheRemoteAcceptedIsRecoveredAsInterruptedAndIsNeverSentAgain()
        {
            using var fixture = new ApiFixture();
            string path = Path.Combine(fixture.DirectoryPath, "executions.sqlite");
            await using var server = new LocalSmtp();
            await using var child = new Child(path, "after", server.Port);
            // The remote service accepted the message and the process stops before the outcome of
            // the attempt is persisted.
            Assert.Equal("accepted-before-persistence", (await child.Read()).GetProperty("status").GetString());
            Assert.Equal(1, server.Messages);
            await child.Kill();

            using (var store = new ExecutionHistoryStore(Config(path)))
            {
                var attempt = Assert.Single(store.Attempts(Owner, ExecutionId));
                // The message reached the remote service, but the outcome of the attempt was
                // never persisted: the attempt is interrupted and never reported as delivered.
                Assert.Equal(NotificationAttempt.InterruptedStatus, attempt.Status);
                Assert.True(attempt.IsInterrupted);
                var delivery = Assert.Single(store.Get(Owner, ExecutionId)!.Notifications!);
                Assert.Equal("interrupted", delivery.Status);
                Assert.NotEqual("delivered", delivery.Status);
                Assert.NotEqual("failed", delivery.Status);
            }

            // A restart never repeats the delivery of an interrupted attempt: the remote service
            // received exactly one message and the ledger holds exactly one attempt.
            using var restarted = new ExecutionHistoryStore(Config(path));
            Assert.Single(restarted.Attempts(Owner, ExecutionId));
            Assert.Equal("interrupted", Assert.Single(restarted.Get(Owner, ExecutionId)!.Notifications!).Status);
            Assert.Equal(1, server.Messages);
        }

        [Fact]
        public async Task ARegistrationThatWasInterruptedBeforeTheCompletionIsRecoveredAsInterrupted()
        {
            using var fixture = new ApiFixture();
            string path = Path.Combine(fixture.DirectoryPath, "executions.sqlite");
            await using var child = new Child(path, "registration", 0);
            Assert.Equal("interrupted-before-registration", (await child.Read()).GetProperty("status").GetString());
            // The process is terminated after the registration was opened and before the
            // completion of the execution was written.
            await child.Kill();

            using (var store = new ExecutionHistoryStore(Config(path)))
            {
                // The registration of the notifications is explicitly interrupted.
                var registration = store.Registration(Owner, ExecutionId)!;
                Assert.Equal("interrupted", registration.State);
                // The execution never completed: it is never reported as a completed execution.
                var receipt = store.Get(Owner, ExecutionId)!;
                Assert.NotEqual("completed", receipt.Status);
                // The interruption is reported on the receipt: a missing notification is never
                // read as a delivered one and never as a definitely failed one.
                var delivery = Assert.Single(receipt.Notifications!);
                Assert.Equal("interrupted", delivery.Status);
                Assert.Equal("notification-registration-interrupted", delivery.Code);
            }
            // A restart never repeats the registration and never contacts a notifier.
            using var restarted = new ExecutionHistoryStore(Config(path));
            Assert.Equal("interrupted", restarted.Registration(Owner, ExecutionId)!.State);
            Assert.Equal("interrupted", Assert.Single(restarted.Get(Owner, ExecutionId)!.Notifications!).Status);
        }

        [Fact]
        public void APartialRegistrationIsCompletedWithAnInterruptedNotifier()
        {
            using var fixture = new ApiFixture();
            string path = Path.Combine(fixture.DirectoryPath, "executions.sqlite");
            var record = new ExecutionRecord("exec-partial", "fixture_task", "fixture", "execute", "completed",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                [new("E1", "Show S01E01 1080p", "accepted", "submitted", "fixture")]);
            using (var store = new ExecutionHistoryStore(Config(path)))
            {
                store.Complete(Owner, record, [
                    new NotificationIntent("exec-partial", "entries.0", "email", "E1", DateTimeOffset.UtcNow),
                    new NotificationIntent("exec-partial", "task.0", "email", null, DateTimeOffset.UtcNow)]);
            }
            // The second notifier of the expected set was never registered: the registration of
            // the execution is partial.
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "DELETE FROM notification_attempts WHERE execution_id=@execution AND identity=@identity";
                command.Parameters.AddWithValue("@execution", "exec-partial");
                command.Parameters.AddWithValue("@identity", "task.0");
                command.ExecuteNonQuery();
            }

            // The next process completes the incomplete registration with an interrupted
            // attempt: the notifier is never contacted and its outcome is never claimed.
            using var restarted = new ExecutionHistoryStore(Config(path));
            var receipt = restarted.Get(Owner, "exec-partial")!;
            Assert.Equal(2, receipt.Notifications!.Length);
            var missing = receipt.Notifications!.Single(delivery => delivery.Identity == "task.0");
            Assert.Equal("interrupted", missing.Status);
            Assert.Equal("notification-registration-interrupted", missing.Code);
            // The notifier that was registered keeps its own outcome: it was never delivered
            // either, but its interruption is not the interruption of the registration.
            var registered = receipt.Notifications!.Single(delivery => delivery.Identity == "entries.0");
            Assert.Equal("interrupted", registered.Status);
            Assert.Null(registered.Code);
        }

        /// <summary>
        /// The recovery of a registration is atomic: the transition of its state and the
        /// creation of the interrupted attempt that reports it are written in one transaction.
        /// <para>
        /// The failure between the two operations is produced by the database itself: a trigger
        /// refuses the creation of the attempt, so the recovery of that registration fails while
        /// the process starts. The registration keeps its state, because the transition and the
        /// attempt are one transaction, and the next process repeats the recovery and repairs
        /// the registration.
        /// </para>
        /// </summary>
        [Fact]
        public void AFailedRecoveryTransactionIsRepeatableAndKeepsTheInterruptionVisible()
        {
            using var fixture = new ApiFixture();
            string path = Path.Combine(fixture.DirectoryPath, "executions.sqlite");
            OpenRegistration(path);
            // The recovery of the registration cannot write its attempt.
            Execute(path, """
                CREATE TRIGGER refuse_attempts BEFORE INSERT ON notification_attempts
                WHEN NEW.execution_id = 'exec-recovery'
                BEGIN SELECT RAISE(ABORT, 'the attempt cannot be written'); END;
                """);

            // The process that starts fails: the failure is never hidden.
            Assert.Throws<SqliteException>(() => new ExecutionHistoryStore(Config(path)));
            // The transition of the state was rolled back with the attempt that reports it: the
            // registration is not interrupted yet, so the next process recovers it again.
            Assert.Equal("pending", RegistrationState(path, "exec-recovery"));
            Assert.Empty(Attempts(path, "exec-recovery"));

            // The next process repeats the recovery and repairs the registration.
            Execute(path, "DROP TRIGGER IF EXISTS refuse_attempts;");
            using (var repaired = new ExecutionHistoryStore(Config(path)))
            {
                Assert.Equal("interrupted", repaired.Registration(Owner, "exec-recovery")!.State);
                var delivery = Assert.Single(repaired.Get(Owner, "exec-recovery")!.Notifications!);
                Assert.Equal("interrupted", delivery.Status);
                Assert.Equal("notification-registration-interrupted", delivery.Code);
                Assert.Single(repaired.Attempts(Owner, "exec-recovery"));
            }
            // A further restart neither repeats the attempt nor changes the outcome.
            using var restarted = new ExecutionHistoryStore(Config(path));
            Assert.Equal("interrupted", restarted.Registration(Owner, "exec-recovery")!.State);
            Assert.Single(restarted.Attempts(Owner, "exec-recovery"));
            Assert.Single(restarted.Get(Owner, "exec-recovery")!.Notifications!);
        }

        /// <summary>
        /// An interrupted registration whose interrupted attempt is missing is repaired by the next
        /// process: the interruption of the registration stays visible on the receipt.
        /// </summary>
        [Fact]
        public void AnInterruptedRegistrationWithoutItsAttemptIsRepairedByTheNextProcess()
        {
            using var fixture = new ApiFixture();
            string path = Path.Combine(fixture.DirectoryPath, "executions.sqlite");
            OpenRegistration(path);
            // The registration was interrupted, but the attempt that reports it was never written:
            // the registration is the only trace of the interruption.
            Execute(path, "UPDATE notification_registrations SET state='interrupted' WHERE execution_id='exec-repair'");
            Execute(path, "DELETE FROM notification_attempts WHERE execution_id='exec-repair'");

            using (var repaired = new ExecutionHistoryStore(Config(path)))
            {
                Assert.Equal("interrupted", repaired.Registration(Owner, "exec-repair")!.State);
                // The interruption is reported on the receipt again.
                var delivery = Assert.Single(repaired.Get(Owner, "exec-repair")!.Notifications!);
                Assert.Equal("interrupted", delivery.Status);
                Assert.Equal("notification-registration-interrupted", delivery.Code);
                Assert.Single(repaired.Attempts(Owner, "exec-repair"));
            }
            // The repair is idempotent: a further restart neither duplicates the attempt nor
            // changes the outcome that is already durable.
            using (var restarted = new ExecutionHistoryStore(Config(path)))
            {
                Assert.Single(restarted.Attempts(Owner, "exec-repair"));
                Assert.Single(restarted.Get(Owner, "exec-repair")!.Notifications!);
            }
            using (var again = new ExecutionHistoryStore(Config(path)))
            {
                Assert.Single(again.Attempts(Owner, "exec-repair"));
                Assert.Single(again.Get(Owner, "exec-repair")!.Notifications!);
            }
        }

        [Theory]
        [InlineData("[null]")]
        [InlineData("[{}]")]
        [InlineData("[{\"Identity\":\"entries.0\"}]")]
        [InlineData("[{\"Identity\":\"entries.0\",\"Mechanism\":null}]")]
        [InlineData("[{\"Identity\":\"\",\"Mechanism\":\"email\"}]")]
        [InlineData("[{\"Identity\":\"invalid\",\"Mechanism\":\"email\"}]")]
        [InlineData("[{\"Identity\":\"entries.0\",\"Mechanism\":\"bad@notifier\"}]")]
        [InlineData("[{\"Identity\":\"entries.0\",\"Mechanism\":\"email\",\"EntryId\":\"not-an-entry\"}]")]
        [InlineData("[{\"Identity\":\"entries.0\",\"Mechanism\":\"email\",\"EntryId\":\"E001\"}]")]
        [InlineData("null")]
        [InlineData("{")]
        [InlineData("{}")]
        public void MalformedExpectedSetsRecoverWithoutLosingTerminalOutcomes(string expected)
        {
            using var fixture = new ApiFixture();
            foreach (string registrationState in new[] { "pending", "registered", "interrupted" })
            {
                string path = Path.Combine(fixture.DirectoryPath, registrationState + ".sqlite");
                var record = new ExecutionRecord("exec-malformed", "fixture_task", "fixture", "execute", "completed",
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    [new("E1", "Show S01E01", "accepted", "submitted", "fixture")]);
                using (var store = new ExecutionHistoryStore(Config(path)))
                {
                    store.Complete(Owner, record, [new(record.Id, "entries.0", "email", "E1", DateTimeOffset.UtcNow)]);
                    store.SaveAttempt(Owner, new(record.Id, "entries.0", "email", "E1", "delivered"));
                }
                using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    db.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = "UPDATE notification_registrations SET expected=@expected,state=@state";
                    command.Parameters.AddWithValue("@expected", expected);
                    command.Parameters.AddWithValue("@state", registrationState);
                    command.ExecuteNonQuery();
                }
                for (int restart = 0; restart < 2; restart++)
                {
                    using var recovered = new ExecutionHistoryStore(Config(path));
                    Assert.Equal("interrupted", recovered.Registration(Owner, record.Id)!.State);
                    var receipt = recovered.Get(Owner, record.Id)!;
                    Assert.Equal("completed", receipt.Status);
                    Assert.Equal(2, receipt.Notifications!.Length);
                    Assert.Equal("delivered", receipt.Notifications.Single(n => n.Identity == "entries.0").Status);
                    var unknown = receipt.Notifications.Single(n => n.Identity == "notify");
                    Assert.Equal("interrupted", unknown.Status);
                    Assert.Equal("notification-registration-interrupted", unknown.Code);
                }
            }
        }

        /// <summary>
        /// A registration of an execution that never completed, together with the receipt of that
        /// execution. The registration is open when the process stops.
        /// </summary>
        private static void OpenRegistration(string path)
        {
            using var store = new ExecutionHistoryStore(Config(path));
            store.BeginRegistration(Owner, "exec-recovery");
            store.BeginRegistration(Owner, "exec-repair");
            foreach (string id in new[] { "exec-recovery", "exec-repair" })
                store.Save(Owner, new ExecutionRecord(id, "fixture_task", "fixture", "execute", "running",
                    DateTimeOffset.UtcNow, null,
                    [new("E1", "Show S01E01 1080p", "accepted", "submitting", "fixture")]));
        }

        /// <summary>Runs one statement against the ledger of the execution.</summary>
        private static void Execute(string path, string command)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var statement = db.CreateCommand();
            statement.CommandText = command;
            statement.ExecuteNonQuery();
        }

        /// <summary>The durable state of the registration of one execution.</summary>
        private static string RegistrationState(string path, string executionId)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT state FROM notification_registrations WHERE execution_id=@execution";
            command.Parameters.AddWithValue("@execution", executionId);
            return (string)command.ExecuteScalar()!;
        }

        /// <summary>The attempts of one execution that the ledger holds.</summary>
        private static string[] Attempts(string path, string executionId)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT identity FROM notification_attempts WHERE execution_id=@execution";
            command.Parameters.AddWithValue("@execution", executionId);
            var identities = new List<string>();
            using var rows = command.ExecuteReader();
            while (rows.Read()) identities.Add(rows.GetString(0));
            return [.. identities];
        }

        /// <summary>
        /// A local SMTP server. It speaks just enough of the protocol for one message and counts
        /// the messages it accepted.
        /// </summary>
        private sealed class LocalSmtp : IAsyncDisposable
        {
            private readonly TcpListener listener;
            private readonly CancellationTokenSource stop = new();
            private int messages;

            public int Port { get; }

            /// <summary>The number of messages the server accepted.</summary>
            public int Messages { get { lock (this) return messages; } }

            public LocalSmtp()
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _ = Task.Run(Accept);
            }

            private async Task Accept()
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                        _ = Task.Run(() => Converse(client));
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
            }

            private async Task Converse(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var reader = new StreamReader(client.GetStream(), Encoding.UTF8, false, 1024, true);
                        var writer = new StreamWriter(client.GetStream(), Encoding.ASCII, 1024, true) { AutoFlush = true, NewLine = "\r\n" };
                        await writer.WriteLineAsync("220 localhost ESMTP fixture");
                        string? line;
                        while ((line = await reader.ReadLineAsync(stop.Token)) is not null)
                        {
                            string command = line.ToUpperInvariant();
                            if (command.StartsWith("EHLO", StringComparison.Ordinal)) await writer.WriteLineAsync("250 localhost greets you");
                            else if (command.StartsWith("HELO", StringComparison.Ordinal)) await writer.WriteLineAsync("250 localhost");
                            else if (command.StartsWith("MAIL FROM", StringComparison.Ordinal) || command.StartsWith("RCPT TO", StringComparison.Ordinal))
                                await writer.WriteLineAsync("250 OK");
                            else if (command == "DATA")
                            {
                                await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                                while (await reader.ReadLineAsync(stop.Token) is { } body && body != ".") { }
                                lock (this) messages++;
                                await writer.WriteLineAsync("250 OK message accepted");
                            }
                            else if (command == "QUIT") { await writer.WriteLineAsync("221 Bye"); return; }
                            else await writer.WriteLineAsync("500 Unknown command");
                        }
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                }
            }

            public async ValueTask DisposeAsync()
            {
                await stop.CancelAsync();
                listener.Stop();
                stop.Dispose();
            }
        }
    }
}
