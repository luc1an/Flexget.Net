using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>The management log page's contract (version 2) over events the running application emitted.</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static async Task<JsonElement> LogPage(Harness h, string query = "")
        {
            using var response = await h.Client.GetAsync("/api/management/logs?perPage=100" + query);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static JsonElement[] Items(JsonElement page) => [.. page.GetProperty("items").EnumerateArray()];

        [Fact]
        public async Task OperationalEventsReachTheLogPageWithTheirCodeTaskAndExecution()
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            var record = await h.Run([A]);
            var id = record.GetProperty("id").GetString()!;

            var page = await LogPage(h);
            Assert.Equal((2, "safe-operational-events"), (page.GetProperty("contract").GetInt32(), page.GetProperty("dataset").GetString()));
            var components = page.GetProperty("components").EnumerateArray().Select(c => c.GetString()).ToArray();
            Assert.Contains("HTTP", components);
            Assert.Contains("task", components);
            Assert.Contains("transmission", components);
            var completed = Assert.Single(Items(page), e => Text(e, "eventCode") == "Task.Completed");
            Assert.Equal(("task", "fixture_task", id), (Text(completed, "component"), Text(completed, "task"), Text(completed, "executionId")));
            Assert.Contains("1 submitted of 1 entries", Text(completed, "message"));
            Assert.Contains(Items(page), e => Text(e, "eventCode") == "Submission.Confirmed" && Text(e, "executionId") == id);
            // Earlier API events are there too, with no code.
            Assert.Contains(Items(page), e => Text(e, "component") == "HTTP" && e.GetProperty("eventCode").ValueKind == JsonValueKind.Null);
            // The owner never leaves the server.
            Assert.DoesNotContain(h.Owner, page.ToString());

            // Filters: by catalogue component, by severity, by execution, and an unknown component is refused.
            Assert.All(Items(await LogPage(h, "&component=transmission")), e => Assert.Equal("transmission", Text(e, "component")));
            Assert.All(Items(await LogPage(h, "&search=" + id)), e => Assert.Equal(id, Text(e, "executionId")));
            Assert.Empty(Items(await LogPage(h, "&severity=Fatal")));
            using var refused = await h.Client.GetAsync("/api/management/logs?component=nonsense");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            // Pagination over the same set.
            var first = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/logs?perPage=2&page=1");
            var second = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/logs?perPage=2&page=2");
            Assert.Equal(first.GetProperty("total").GetInt32(), second.GetProperty("total").GetInt32());
            Assert.Empty(Items(first).Select(e => e.GetProperty("id").GetInt64()).Intersect(Items(second).Select(e => e.GetProperty("id").GetInt64())));
        }

        [Fact]
        public async Task AnotherOwnersEventsAreNotShownAndEventsAreRedactedAndBounded()
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            var logger = h.Factory.Services.GetRequiredService<ILogger<NativeReleaseEventTests>>();
            const string secret = "SYNTHETICPASSKEY0123456789abcdef";
            var theirs = "exec-" + new string('a', 32);
            var mine = "exec-" + new string('b', 32);
            using (OperationalLog.Scope(("Task", "their_task"), ("ExecutionId", theirs), ("Owner", "another-owner")))
                logger.Write(OperationalEvents.TaskCompleted, ("ExecutionId", theirs), ("Outcome", "completed"), ("DurationMs", 1L), ("Submitted", 1), ("Entries", 1));
            using (OperationalLog.Scope(("Task", "my_task"), ("ExecutionId", mine), ("Owner", h.Owner)))
                logger.Write(OperationalEvents.FeedFetchFailed, ("Origin", "scheduled"), ("ReasonCode", "https://tracker.invalid/rss?passkey=" + secret));
            // An execution without a known owner is shown without its execution.
            using (OperationalLog.Scope(("Task", "unowned_task"), ("ExecutionId", theirs)))
                logger.Write(OperationalEvents.TaskStarted, ("ExecutionId", theirs), ("Origin", "confirmed"));
            // Debug events stay in the log files.
            logger.Write(OperationalEvents.CandidateDecision, ("EntryId", "E1"), ("Title", "Private.Title"), ("Outcome", "accepted"), ("ReasonCode", "x"));

            var page = await LogPage(h);
            var text = page.ToString();

            Assert.DoesNotContain(theirs, text);
            Assert.DoesNotContain("their_task", text);
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain("Private.Title", text);
            var failed = Assert.Single(Items(page), e => Text(e, "eventCode") == "Feed.FetchFailed");
            Assert.Equal(("my_task", mine, "Warning", "rss"), (Text(failed, "task"), Text(failed, "executionId"), Text(failed, "severity"), Text(failed, "component")));
            Assert.Contains("passkey=***", Text(failed, "message"));
            var started = Assert.Single(Items(page), e => Text(e, "eventCode") == "Task.Started");
            Assert.Equal(JsonValueKind.Null, started.GetProperty("executionId").ValueKind);
            Assert.Equal(page.GetProperty("retained").GetInt32(), Items(await LogPage(h)).Length);

            for (var i = 0; i < 600; i++) logger.Write(OperationalEvents.ApplicationStopping, ("InstanceId", "api-x"));
            var full = await LogPage(h);
            Assert.True(full.GetProperty("retained").GetInt32() <= 500);
            Assert.True(full.GetProperty("dropped").GetInt64() >= 100);
        }

        [Fact]
        public async Task AnRssSimulationLeavesItsExactSafeMessage()
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            // A plan captures the configured feed through the simulation, as the deployed installation did.
            await PlanOnly(h, A);
            var page = await LogPage(h, "&component=Simulation");
            Assert.Contains(Items(page), e => Text(e, "message") == "RSS simulation completed; effects disabled.");
        }
    }
}
