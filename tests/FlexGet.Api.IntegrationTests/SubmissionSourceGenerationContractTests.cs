using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Scheduling;
using Xunit;

// The source generation of a submission receipt has two legitimate producers, and the web
// client accepts exactly these two formats:
// * an interactive task plan and a manual submission record a prefixed source identifier
//   ("src-" and 16 lowercase hexadecimal digits);
// * a scheduled execution records the SHA-256 digest of the exact configuration bytes it was
//   authorized for (64 lowercase hexadecimal digits).
// The receipt is served exactly as stored, in the history list and in the details.

namespace FlexGet.Api.IntegrationTests
{
    public sealed partial class ScheduledExecutionTests
    {
        [Fact]
        public async Task SubmissionSourceGeneration_ScheduledReceiptKeepsConfigurationDigestAndInteractivePlanIsPrefixed()
        {
            await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
            using var client = await ManagedClient(h); string owner = await Account(h);
            string id = (await SendCreate(client, trigger: new { kind = "interval", intervalSeconds = 60, anchorUtc = h.Clock.Now })).GetProperty("id").GetString()!;
            await GrantManaged(client, id);
            h.Clock.Now += TimeSpan.FromSeconds(60);
            var claim = h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint);
            var occurrence = await h.Coordinator.ExecuteScheduled(new(owner), claim, default);
            Assert.Equal(ScheduleOccurrenceState.Finished, occurrence.State);

            var stored = h.Store.Get(owner, occurrence.ExecutionId!)!;
            Assert.Equal(h.Fingerprint, stored.SourceGeneration);
            Assert.Matches("^[a-f0-9]{64}$", stored.SourceGeneration);
            var listed = Assert.Single((await Response(await client.GetAsync("/api/execution/history"))).EnumerateArray());
            Assert.Equal(occurrence.ExecutionId, listed.GetProperty("id").GetString());
            Assert.Equal(h.Fingerprint, listed.GetProperty("sourceGeneration").GetString());
            var detail = await Response(await client.GetAsync("/api/execution/history/" + occurrence.ExecutionId));
            Assert.Equal(h.Fingerprint, detail.GetProperty("sourceGeneration").GetString());

            // An interactive plan of the same task records the prefixed source identifier.
            var plan = await Response(await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" }));
            Assert.Matches("^src-[a-f0-9]{16}$", plan.GetProperty("sourceGeneration").GetString());
        }
    }

    public sealed partial class ManualTorrentTests
    {
        [Fact]
        public async Task SubmissionSourceGeneration_ManualReceiptIsPrefixedAndServedUnchanged()
        {
            using var f = new ApiFixture(); await using var rpc = await ControlledExecutionTests.Rpc.Start();
            using var factory = Factory(f, rpc, new Acquire()); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);

            var receipt = await Confirm(client, await Inspect(client));

            string generation = receipt.GetProperty("sourceGeneration").GetString()!;
            Assert.Matches("^src-[a-f0-9]{16}$", generation);
            var history = JsonDocument.Parse(await client.GetStringAsync("/api/execution/history")).RootElement;
            Assert.Equal(generation, Assert.Single(history.EnumerateArray()).GetProperty("sourceGeneration").GetString());
            var detail = JsonDocument.Parse(await client.GetStringAsync("/api/execution/history/" + receipt.GetProperty("id").GetString())).RootElement;
            Assert.Equal(generation, detail.GetProperty("sourceGeneration").GetString());
        }
    }
}
