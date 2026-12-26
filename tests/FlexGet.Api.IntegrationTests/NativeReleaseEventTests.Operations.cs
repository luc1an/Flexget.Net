using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.Observability;
using FlexGet.Api.Operations;
using FlexGet.Api.Configuration;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>OV1 through the running application: structured logs and metrics without duplicate persistence.</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static Dictionary<string, string> Logged(params (string, string)[] more)
        {
            var settings = new Dictionary<string, string> { ["FLEXGET_LOG_JSON_FILE"] = "true" };
            foreach (var (k, v) in more) settings[k] = v;
            return settings;
        }

        /// <summary>The structured log the application wrote, parsed.</summary>
        private static JsonElement[] Events(Harness h)
        {
            var folder = Path.Combine(h.Fixture.DirectoryPath, "logs");
            if (!Directory.Exists(folder)) return [];
            var events = new List<JsonElement>();
            foreach (var file in Directory.GetFiles(folder, "*.json"))
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                    if (line.Length > 0) events.Add(JsonDocument.Parse(line).RootElement.Clone());
            }
            return [.. events];
        }

        private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString() : null;
        private static JsonElement[] Coded(Harness h, string code) => [.. Events(h).Where(e => Text(e, "EventCode") == code)];
        // ---------- events and correlation ----------

        [Fact]
        public async Task AnExecutionIsLoggedCorrelatedAndSummarized()
        {
            await using var h = await Harness.Start(releases: [(B, false)], settings: Logged());
            Grant(h);

            var record = await h.Run([A, Second]);

            var id = record.GetProperty("id").GetString()!;
            var started = Assert.Single(Coded(h, "Task.Started"));
            Assert.Equal((id, "fixture_task", "confirmed"), (Text(started, "ExecutionId"), Text(started, "Task"), Text(started, "Origin")));
            var completed = Assert.Single(Coded(h, "Task.Completed"));
            Assert.Equal(id, Text(completed, "ExecutionId"));
            Assert.Equal("2", Text(completed, "Submitted"));
            var submission = Coded(h, "Submission.Confirmed")[0];
            Assert.Equal((id, "fixture_task"), (Text(submission, "ExecutionId"), Text(submission, "Task")));
            var feed = Assert.Single(Coded(h, "Feed.Captured"));
            Assert.Equal((id, "2"), (Text(feed, "ExecutionId"), Text(feed, "Entries")));
            Assert.Contains(Events(h), e => Text(e, "EventCode") == "Application.Started");

            var summary = OperationalRecorder.Summarize(h.Owner, h.History.Get(h.Owner, id)!, new("confirmed", null, 0, 0, 0, "not-applicable", false));
            Assert.Equal(("completed", 2, 2, 2, 0), (summary.Outcome, summary.Entries, summary.Accepted, summary.Confirmed, summary.Uncertain));
            Assert.Equal(FlexGet.Api.Simulation.FilesystemProvenance.NotApplicable, summary.Filesystem);
        }

        [Theory]
        [InlineData("nothing", "completed")]
        [InlineData("add-refused", "partial")]
        [InlineData("response-lost", "uncertain")]
        [InlineData("again", "completed")]
        public async Task EveryOutcomeIsSummarizedAsItWas(string situation, string outcome)
        {
            await using var h = await Harness.Start(releases: [(B, false)], settings: Logged());
            Grant(h);
            if (situation == "again") await h.Run([Second]);

            // Nothing accepted is still a completed execution.
            var record = await h.Run(situation == "nothing" ? ["Unrelated.Programme.S01E01.720p"] : [Second],
                situation is "add-refused" or "response-lost" ? situation : "ok");

            var summary = OperationalRecorder.Summarize(h.Owner, h.History.Get(h.Owner, record.GetProperty("id").GetString()!)!, new("confirmed", null, 0, 0, 0, "not-applicable", false));
            Assert.Equal(outcome, summary.Outcome);
            if (situation == "nothing") Assert.Equal((0, 0), (summary.Accepted, summary.Confirmed));
            // Already handed off: the history rejects it before any guard is needed.
            if (situation == "again") Assert.Equal((0, 1), (summary.Confirmed, summary.Rejected));
            if (situation == "response-lost") Assert.Single(Coded(h, "Submission.Uncertain"));
            if (situation == "add-refused") Assert.Single(Coded(h, "Submission.DefinitelyNotSubmitted"));
        }

        [Fact]
        public async Task AFeedThatCannotBeCapturedIsRecordedWithoutItsAddress()
        {
            var secret = "SYNTHETICPASSKEY0123456789abcdef";
            await using var h = await Harness.Start(releases: [(B, false)], settings: Logged());
            Grant(h);
            File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath)
                .Replace("https://fixture.invalid/PRIVATE_FEED_TOKEN", "https://fixture.invalid/rss?passkey=" + secret));
            h.Feed.Fail = true;

            using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });

            Assert.False(response.IsSuccessStatusCode);
            var failed = Assert.Single(Coded(h, "Feed.FetchFailed"));
            Assert.Equal("fixture_task", Text(failed, "Task"));
            var logs = string.Concat(Directory.GetFiles(Path.Combine(h.Fixture.DirectoryPath, "logs")).Select(f =>
            {
                using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new StreamReader(stream).ReadToEnd();
            }));
            Assert.DoesNotContain(secret, logs);
        }

        [Fact]
        public async Task MetricsAndActivitiesOfAnExecutionAreBoundedAndNested()
        {
            var tags = new List<(string, string, object?)>();
            using var meters = new MeterListener();
            meters.InstrumentPublished = (i, l) => { if (i.Meter.Name == OperationalTelemetry.Name) l.EnableMeasurementEvents(i); };
            meters.SetMeasurementEventCallback<long>((i, _, t, _) => { lock (tags) foreach (var tag in t) tags.Add((i.Name, tag.Key, tag.Value)); });
            meters.SetMeasurementEventCallback<double>((i, _, t, _) => { lock (tags) foreach (var tag in t) tags.Add((i.Name, tag.Key, tag.Value)); });
            meters.Start();
            var activities = new List<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == OperationalTelemetry.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (activities) activities.Add(a); }
            };
            ActivitySource.AddActivityListener(listener);
            await using var h = await Harness.Start(releases: [(B, false)]);
            Grant(h);

            await h.Run([Second]);

            lock (tags)
            {
                Assert.Contains(tags, t => t.Item1 == "flexget.task.executions");
                Assert.Contains(tags, t => t.Item1 == "flexget.submissions" && t.Item3 as string == "confirmed");
                Assert.All(tags, t => Assert.True(OperationalTelemetry.IsBounded(t.Item2, t.Item3), t.ToString()));
            }
            lock (activities)
            {
                var task = activities.Last(a => a.OperationName == "task.execute");
                var submission = activities.Last(a => a.OperationName == "submission");
                Assert.Equal(task.TraceId, submission.TraceId);
                Assert.All(activities.SelectMany(a => a.TagObjects), t => Assert.True(OperationalTelemetry.IsBounded(t.Key, t.Value), t.ToString()));
            }
        }

        [Fact]
        public async Task DebugLoggingChangesNoDecision()
        {
            await using var quiet = await Harness.Start(releases: [(B, false)]);
            await using var verbose = await Harness.Start(releases: [(B, false)], settings: Logged(("Serilog:MinimumLevel:Default", "Debug")));

            var a = await PlanOnly(quiet, A, Second, "Other.S01E01.720p");
            var b = await PlanOnly(verbose, A, Second, "Other.S01E01.720p");

            string Decisions(JsonElement plan) => string.Join(";", plan.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("status").GetString() + "/" + e.GetProperty("reason").GetString() + "/" + e.GetProperty("decision").GetString()));
            Assert.Equal(Decisions(a), Decisions(b));
            Assert.NotEmpty(Coded(verbose, "Candidate.Decided"));
        }

        // ---------- sessions and assessment ----------

    }
}
