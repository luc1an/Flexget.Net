using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Pinned native ordering through uncertainty and replay (architecture §42).</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static JsonElement[] WriteCases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "native-write-cases.json")));
            return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        public static TheoryData<string, string> WriteCaseNames()
        {
            var data = new TheoryData<string, string>();
            foreach (var item in WriteCases())
                foreach (var resolution in new[] { "reconciled", "attested" })
                    data.Add(item.GetProperty("name").GetString()!, resolution);
            return data;
        }

        /// <summary>
        /// Positions are those pinned FlexGet stored, whatever became of each submission, and
        /// are the same after a restart replays the projection. Where a response was lost,
        /// Python holds nothing and this application holds the release once it is established.
        /// </summary>
        [Theory, MemberData(nameof(WriteCaseNames))]
        public async Task NativeWritesKeepThePinnedOrderThroughUncertaintyAndReplay(string name, string resolution)
        {
            var item = WriteCases().Single(c => c.GetProperty("name").GetString() == name);
            await using var h = await Harness.Start();
            Grant(h);
            var lost = false;
            // Said with a failure: why each entry of each run was decided as it was.
            var reasons = new List<string>();
            foreach (var step in item.GetProperty("runs").EnumerateArray())
            {
                var output = step.GetProperty("output").GetString()!;
                var record = await h.Run(step.GetProperty("titles").EnumerateArray().Select(t => t.GetString()!).ToArray(), output);
                reasons.AddRange(record.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("status") + ":" + e.GetProperty("reason")));
                if (output != "response-lost" || !record.GetProperty("entries").EnumerateArray()
                        .Any(e => e.GetProperty("status").GetString() == "reconciliation-required")) continue;
                lost = true;
                // Open uncertainty refuses the order altogether.
                Assert.Contains("submission-uncertain", h.Refusals());
                h.Daemon.Mode = "ok";
                if (resolution == "reconciled") await h.Reconcile(record);
                else
                    foreach (var conflict in (await Conflicts(h)).Where(c => c.GetProperty("type").GetString() == "uncertain-submission" &&
                                 !c.GetProperty("resolved").GetBoolean()))
                        Assert.Equal(HttpStatusCode.OK, (await Send(h, Request(conflict, "happened"))).Status);
            }

            var python = item.GetProperty("python").EnumerateArray()
                .Select(row => (row[1].GetString()!, (string?)Sha(row[2].GetString()!), row[3].GetInt32(), row[4].GetInt32() == 1)).ToArray();
            (string, string?, int, bool)[] Native()
            {
                var history = h.Unified();
                Assert.True(history.Refusals.Count == 0, string.Join(',', history.Refusals.Select(r => r.Code)) + " | " + string.Join(", ", reasons));
                return history.Releases.Select(r => (r.Episode, r.TitleDigest, r.ProperCount, r.Held)).ToArray();
            }
            var native = Native();

            Assert.Equal(python.Select(r => (r.Item1, r.Item2, r.Item3)), native.Select(r => (r.Item1, r.Item2, r.Item3)));
            // Never held by Python and not here.
            Assert.All(python.Zip(native), pair => Assert.True(!pair.First.Item4 || pair.Second.Item4));
            if (!lost) Assert.Equal(python, native);

            await h.Restart();
            h.Events.Replay(h.Owner);
            Assert.Equal(native, Native());
        }

    }
}
