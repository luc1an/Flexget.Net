using System.Diagnostics;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// A second operating system process runs the application over disposable databases and is
    /// killed while it stands at a boundary (architecture §45.8). Nothing is thrown, rolled back
    /// or disposed in it: whatever is on disk is what a killed process left.
    /// </summary>
    public sealed partial class NativeReleaseEventTests
    {
        /// <summary>The killed process. Reached through <see cref="LedgerProcess"/>.</summary>
        internal static async Task<int> CrashChild(string directory, string action, string point)
        {
            void Reached(string at)
            {
                if (at != point) return;
                Console.WriteLine("@reached");
                Console.Out.Flush();
                Thread.Sleep(Timeout.Infinite);
            }
            var h = new Harness(new ApiFixture(directory));
            if (action == "pair")
            {
                // Pairing is begun offline (S4B.2), over the stores as they are.
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["FLEXGET_EXECUTION_DB"] = h.Ledger, ["FLEXGET_STATE_DB"] = h.State }).Build();
                using var ledger = new ExecutionHistoryStore(configuration);
                new StorePairing(ledger, new NativeStateStore(configuration, TimeProvider.System), TimeProvider.System,
                    NullLogger<StorePairing>.Instance) { Observe = Reached }.Verify();
                return 3;
            }
            await h.Boot();
            Grant(h);
            if (action == "submit")
            {
                Pairing(h).Observe = Reached;
                h.Daemon.At = Reached;
                await h.Run([Second]);
            }
            if (action is "sequence" or "sequence-proper")
            {
                Pairing(h).Observe = Reached;
                h.Daemon.At = Reached;
                await Acquire(h, KilledReceipt, action == "sequence" ? Numeric : NumericProper, settled: () => Reached("settled"));
            }
            if (action is "sequence-run" or "sequence-run-proper")
            {
                // The whole execution of a confirmed plan, as an operator starts it.
                Pairing(h).Observe = Reached;
                h.Daemon.At = Reached;
                h.Events.Observe = (stage, kind) => Reached(stage + ":" + kind);
                await h.Run([action == "sequence-run" ? Numeric : NumericProper]);
            }
            // The boundary was never reached: the parent sees the process end.
            return 3;
        }

        private static async Task KillAt(Harness h, string action, string point)
        {
            // The ledger has one owner: this process lets go before the other opens it.
            h.Client.Dispose();
            h.Factory.Dispose();
            SqliteConnection.ClearAllPools();
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            };
            foreach (var argument in new[] { typeof(LedgerProcess).Assembly.Location, "--authority-crash", h.Fixture.DirectoryPath, action, point })
                start.ArgumentList.Add(argument);
            using var child = Process.Start(start)!;
            var errors = child.StandardError.ReadToEndAsync();
            var output = new List<string>();
            try
            {
                while (true)
                {
                    var line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));
                    Assert.True(line is not null, "the process ended before the boundary: " + string.Join('\n', output.TakeLast(15)) +
                        (line is null ? await errors : ""));
                    if (line == "@reached") break;
                    output.Add(line!);
                }
                Assert.False(child.HasExited);
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        /// <summary>A killed owner's lock is released by the operating system, not always at once.</summary>
        private static async Task Reopen(Harness h)
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                try { await h.Restart(); break; }
                catch (Exception) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30)) { await Task.Delay(200); }
            }
            Grant(h);
        }

        [Theory]
        [InlineData("checkpoint-pending-written")]
        [InlineData("checkpoint-state-written")]
        // The daemon accepted the torrent and the process died before it could say so.
        [InlineData("added")]
        public async Task AKilledSubmissionIsUncertainKeepsItsReservationAndIsNotRepeated(string point)
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            await h.Run([A]);
            var adds = Sends(h);

            await KillAt(h, "submit", point);
            await Reopen(h);

            Assert.Equal("paired", Pairing(h).Inspect().State);
            // Whether it was sent cannot be known from the ledger, so it never reads as unsent.
            Assert.Equal("uncertain", h.Rows(h.Ledger,
                "SELECT state FROM submission_intents ORDER BY sequence DESC LIMIT 1").Single());
            var plan = await PlanOnly(h, Second);
            using var confirm = await ConfirmPlan(h, plan);
            Assert.Equal(adds, Sends(h));
            Assert.NotEmpty(h.Rows(h.Ledger, "SELECT identity FROM submission_reservations"));
        }

        [Theory]
        [InlineData("pairing-begun")]
        [InlineData("pairing-state-written")]
        public async Task AKilledFirstPairingIsCompleted(string point)
        {
            await using var h = await Used();
            Unpair(h);

            await KillAt(h, "pair", point);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["FLEXGET_EXECUTION_DB"] = h.Ledger, ["FLEXGET_STATE_DB"] = h.State }).Build();
            var started = Stopwatch.GetTimestamp();
            ExecutionHistoryStore? ledger = null;
            while (ledger is null)
                try { ledger = new(configuration); }
                catch (ExecutionProblem) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30)) { await Task.Delay(200); }
            using (ledger)
                Assert.Equal("paired", new StorePairing(ledger, new NativeStateStore(configuration, TimeProvider.System), TimeProvider.System,
                    NullLogger<StorePairing>.Instance).Verify().State);
            Assert.Equal("paired", Assert.Single(PairingRows(h)).Split('|')[3]);
        }
    }
}
