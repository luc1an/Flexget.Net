using System.Diagnostics;
using System.Text.Json;
using FlexGet.Api.Execution;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ExecutionLedgerOwnershipTests
    {
        private static IConfiguration Config(string path) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_EXECUTION_DB"] = path }).Build();

        private sealed class Child : IAsyncDisposable
        {
            private readonly Process process;
            internal Child(string path)
            {
                var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
                start.ArgumentList.Add("--ledger-process"); start.ArgumentList.Add(path);
                process = Process.Start(start)!;
            }
            internal async Task<JsonElement> Read()
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.NotNull(line);
                return JsonDocument.Parse(line).RootElement.Clone();
            }
            internal async Task<JsonElement> Command(string command)
            { await process.StandardInput.WriteLineAsync(command); await process.StandardInput.FlushAsync(); return await Read(); }
            internal async Task Kill()
            { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            internal async Task<JsonElement> WaitForOwnershipAfterOwnerExit()
            {
                // Observe actual OS ownership availability, not a delay after the exit notification.
                // Some Windows runs briefly retain a sharing conflict during handle teardown.
                var started = Stopwatch.GetTimestamp();
                while (true)
                {
                    var result = await Command("open");
                    if (result.GetProperty("status").GetString() == "owned") return result;
                    Status("execution-ledger-ownership-unavailable", result);
                    Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15), "The terminated owner's lock was not released.");
                }
            }
            public async ValueTask DisposeAsync()
            {
                if (!process.HasExited) await Kill();
                process.Dispose();
            }
        }
        private static void Status(string expected, JsonElement value) => Assert.Equal(expected, value.GetProperty("status").GetString());

        [Fact]
        public async Task AnotherProcessCannotRecoverOrSubmitWhileTheOwnerIsReserved()
        {
            using var fixture = new ApiFixture();
            var path = Path.Combine(fixture.DirectoryPath, "ledger.sqlite");
            await using var a = new Child(path); await using var b = new Child(path);
            Status("ready", await a.Read()); Status("ready", await b.Read());
            Status("owned", await a.Command("open"));
            Status("reserved", await a.Command("start")); // Explicit barrier after real Reserve, before Add.
            Status("execution-ledger-ownership-unavailable", await b.Command("open"));
            Status("reader", await b.Command("open-readonly"));
            var blocked = await b.Command("attempt");
            Status("execution-ledger-read-only", blocked);
            Assert.Equal(0, blocked.GetProperty("adds").GetInt32()); Assert.Equal(0, blocked.GetProperty("verifies").GetInt32());
            var active = await b.Command("state");
            Assert.True(active.GetProperty("movie").GetBoolean()); Assert.Equal("acquiring", active.GetProperty("entry").GetString());
            var completed = await a.Command("finish"); Status("submitted", completed); Assert.Equal(1, completed.GetProperty("adds").GetInt32());
            Status("seeded", await a.Command("seed-interrupted"));
            Status("released", await a.Command("dispose")); Status("released", await b.Command("dispose"));
            Status("owned", await b.Command("open"));
            var recovered = await b.Command("state");
            Assert.True(recovered.GetProperty("movie").GetBoolean()); Assert.False(recovered.GetProperty("interrupted").GetBoolean());
            Assert.Equal("submitted", recovered.GetProperty("entry").GetString());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AbruptOwnerDeathAllowsRecoveryWithoutReclaimingAnUncertainSubmission(bool uncertain)
        {
            using var fixture = new ApiFixture(); var path = Path.Combine(fixture.DirectoryPath, "ledger.sqlite");
            await using var a = new Child(path); await using var b = new Child(path);
            Status("ready", await a.Read()); Status("ready", await b.Read()); Status("owned", await a.Command("open"));
            Status("reserved", await a.Command(uncertain ? "start-uncertain" : "start"));
            if (uncertain) Status("reconciliation-required", await a.Command("finish"));
            await a.Kill();
            Status("owned", await b.WaitForOwnershipAfterOwnerExit());
            var state = await b.Command("state");
            Assert.Equal(uncertain, state.GetProperty("movie").GetBoolean());
            Assert.Equal(uncertain ? "reconciliation-required" : "failed", state.GetProperty("entry").GetString());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AKilledProcessLeavesAnIntentThatRecoveryCanOnlyResolveAsFarAsItKnows(bool adding)
        {
            using var fixture = new ApiFixture(); var path = Path.Combine(fixture.DirectoryPath, "ledger.sqlite");
            await using var a = new Child(path); await using var b = new Child(path);
            Status("ready", await a.Read()); Status("ready", await b.Read()); Status("owned", await a.Command("open"));
            Status("reserved", await a.Command(adding ? "start-hang" : "start"));
            if (adding) Status("adding", await a.Command("send"));
            await a.Kill();
            Status("owned", await b.WaitForOwnershipAfterOwnerExit());
            var state = await b.Command("state");
            // Killed inside the add: the reservation stays and the outcome is unknown.
            Assert.Equal(adding, state.GetProperty("movie").GetBoolean());
            Assert.Equal(adding ? "reconciliation-required" : "failed", state.GetProperty("entry").GetString());
            Status("released", await b.Command("dispose"));
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT state||'/'||kind FROM submission_intents";
            Assert.Equal(adding ? "uncertain/task" : "not-submitted/task", command.ExecuteScalar());
        }

        [Fact]
        public void IndependentLedgersAndReadOnlyAccessDoNotCompeteForOwnership()
        {
            using var fixture = new ApiFixture(); var config = Config(Path.Combine(fixture.DirectoryPath, "one.sqlite"));
            using var first = new ExecutionHistoryStore(config);
            using var other = new ExecutionHistoryStore(Config(Path.Combine(fixture.DirectoryPath, "two.sqlite")));
            Assert.Equal("execution-ledger-ownership-unavailable", Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(config)).Message);
            using var read = new ExecutionHistoryStore(config, readOnly: true);
            Assert.Empty(read.List("owner"));
            Assert.Throws<ExecutionProblem>(() => read.Reserve(["key"], "e", "E1", "hash", "endpoint"));
            first.Dispose();
            Assert.Throws<ExecutionProblem>(() => first.AcquireExecutionLease());
            Assert.Throws<ExecutionProblem>(() => first.Reserve(["key"], "e", "E1", "hash", "endpoint"));
            using var next = new ExecutionHistoryStore(config);
        }

        [Fact]
        public async Task DisposalWaitsForAnActiveExecutionBeforeReleasingTheOperatingSystemLock()
        {
            using var fixture = new ApiFixture(); var config = Config(Path.Combine(fixture.DirectoryPath, "ledger.sqlite"));
            using var store = new ExecutionHistoryStore(config);
            using var active = store.AcquireExecutionLease();
            using var disposing = new ManualResetEventSlim();
            var shutdown = Task.Run(() => { disposing.Set(); store.Dispose(); });
            try
            {
                Assert.True(disposing.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(SpinWait.SpinUntil(() => store.IsStopping, TimeSpan.FromSeconds(10)));
                Assert.False(shutdown.IsCompleted);
                Assert.Throws<ExecutionProblem>(() => store.AcquireExecutionLease());
                Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(config));
                // The active execution may still persist its final receipt while shutdown waits.
                store.Save("owner", new("e", "task", "fixture", "execute", "completed", DateTimeOffset.UtcNow, null, []));
            }
            finally { active.Dispose(); await shutdown.WaitAsync(TimeSpan.FromSeconds(15)); }
            using var next = new ExecutionHistoryStore(config);
            Assert.Equal("completed", next.Get("owner", "e")!.Status);
        }

        [Fact]
        public void CanonicalAliasesCannotAcquireIndependentOwnership()
        {
            using var fixture = new ApiFixture(); var folder = Path.Combine(fixture.DirectoryPath, "store"); Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "ledger.sqlite");
            using var store = new ExecutionHistoryStore(Config(path));
            Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(Config(Path.Combine(folder, ".", "ledger.sqlite"))));
            if (OperatingSystem.IsWindows())
                Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(Config(path.ToUpperInvariant())));
            else
            {
                var alias = Path.Combine(fixture.DirectoryPath, "alias"); Directory.CreateSymbolicLink(alias, folder);
                Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(Config(Path.Combine(alias, "ledger.sqlite"))));
                var fileAlias = Path.Combine(fixture.DirectoryPath, "alias.sqlite"); File.CreateSymbolicLink(fileAlias, path);
                Assert.Throws<ExecutionProblem>(() => new ExecutionHistoryStore(Config(fileAlias)));
            }
        }

        [Fact]
        public async Task SeparateProcessesWithDifferentLedgersCanBothExecute()
        {
            using var fixture = new ApiFixture();
            await using var a = new Child(Path.Combine(fixture.DirectoryPath, "a.sqlite"));
            await using var b = new Child(Path.Combine(fixture.DirectoryPath, "b.sqlite"));
            Status("ready", await a.Read()); Status("ready", await b.Read());
            Status("owned", await a.Command("open")); Status("owned", await b.Command("open"));
            Status("reserved", await a.Command("start")); Status("reserved", await b.Command("start"));
            Status("submitted", await a.Command("finish")); Status("submitted", await b.Command("finish"));
        }

        [Fact]
        public void DisposedOwnershipCannotReachAnyTransmissionOperation()
        {
            using var fixture = new ApiFixture(); var config = Config(Path.Combine(fixture.DirectoryPath, "ledger.sqlite"));
            using var store = new ExecutionHistoryStore(config);
            var rpc = new ForbiddenRpc(); var service = new TransmissionSubmissionService(rpc, store, config);
            store.Dispose();
            var record = new ExecutionRecord("e", "task", "fixture", "execute", "running", DateTimeOffset.UtcNow, null,
                [new("E1", "Movie", "accepted", "acquiring", "fixture")]);
            Assert.Throws<ExecutionProblem>(() => service.Submit("owner", record, 0,
                TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('a', 40)),
                new(new Uri("http://127.0.0.1:9091/transmission/rpc"), null, null, 3), [], () => { }, default));
            Assert.Equal(0, rpc.Calls);
        }

        private sealed class ForbiddenRpc : ITransmissionClient
        {
            internal int Calls;
            public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation)
            { Calls++; throw new InvalidOperationException("Ownership must be checked before RPC."); }
            public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation)
            { Calls++; throw new InvalidOperationException("Ownership must be checked before RPC."); }
            public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
            { Calls++; throw new InvalidOperationException("Ownership must be checked before RPC."); }
        }

        [Fact]
        public void InitializationFailureReleasesOwnership()
        {
            using var fixture = new ApiFixture(); var path = Path.Combine(fixture.DirectoryPath, "ledger.sqlite");
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            { db.Open(); using var command = db.CreateCommand(); command.CommandText = "CREATE TABLE unrelated(id INTEGER)"; command.ExecuteNonQuery(); }
            Assert.Throws<InvalidOperationException>(() => new ExecutionHistoryStore(Config(path)));
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            { db.Open(); using var command = db.CreateCommand(); command.CommandText = "DROP TABLE unrelated"; command.ExecuteNonQuery(); }
            using var next = new ExecutionHistoryStore(Config(path));
            Assert.True(next.Reserve(["key"], "e", "E1", "hash", "endpoint"));
        }

        [Fact]
        public void RecoveryFailureAlsoReleasesOwnership()
        {
            using var fixture = new ApiFixture(); var path = Path.Combine(fixture.DirectoryPath, "ledger.sqlite");
            using (var initial = new ExecutionHistoryStore(Config(path))) { }
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            { db.Open(); using var command = db.CreateCommand(); command.CommandText = "INSERT INTO executions VALUES('e','owner','invalid json','fixture')"; command.ExecuteNonQuery(); }
            Assert.Throws<JsonException>(() => new ExecutionHistoryStore(Config(path)));
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            { db.Open(); using var command = db.CreateCommand(); command.CommandText = "DELETE FROM executions"; command.ExecuteNonQuery(); }
            using var recovered = new ExecutionHistoryStore(Config(path));
            Assert.Empty(recovered.List("owner"));
        }
    }
}
