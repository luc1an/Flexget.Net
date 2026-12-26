using System.Text.Json;
using FlexGet.Api.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>A proper after an earlier handoff, through the confirmed execution path.</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private const string Proper = "Show.S01E01.PROPER.720p.HDTV.x264-AAA";
        private const string HigherQuality = "Show.S01E01.1080p.HDTV.x264-AAA";

        private static (string?, string?)[] Statuses(JsonElement record) => record.GetProperty("entries").EnumerateArray()
            .Select(entry => (entry.GetProperty("status").GetString(), entry.GetProperty("reason").GetString())).ToArray();
        private static int Adds(Harness h) => h.Daemon.Calls.Count(call => call.StartsWith("add:"));

        private static async Task<JsonElement> Plan(Harness h, params string[] titles)
        {
            h.Feed.Titles = titles;
            using var response = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(h.Client, "/api/execution/plan", new { task = "fixture_task" });
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        private static async Task<JsonElement> Confirm(Harness h, JsonElement plan)
        {
            using var response = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(h.Client, "/api/execution/confirm",
                new { planId = plan.GetProperty("id").GetString(), confirm = true });
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        [Fact]
        public async Task AProperIsSubmittedOnceAndItsEventsReplayWithoutChange()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            var plan = await Plan(h, Proper);
            Assert.Equal("eligible", Assert.Single(Statuses(plan)).Item1);
            Assert.Equal("submitted", Assert.Single(Statuses(await Confirm(h, plan))).Item1);
            var events = h.Stored();

            await h.Restart();
            Assert.Equal(0, h.Events.Replay(h.Owner));
            Assert.Equal(events, h.Stored());
            var again = await h.Run([Proper]);
            var original = await h.Run([A]);

            // Handed off here counts as downloaded, so acceptance rejects it itself.
            Assert.Equal(("filtered-out", "EpisodeQualityDownloaded"), Assert.Single(Statuses(again)));
            Assert.NotEqual("submitted", Assert.Single(Statuses(original)).Item1);
            Assert.Equal(2, Adds(h));
            Assert.Equal(Expected((A, true), (Proper, true)), h.Order());
            Assert.Equal([0, 1], h.History.SubmissionIntents(h.Owner).Select(intent => intent.ProperCount!.Value));
        }

        [Fact]
        public async Task AnUnconfirmedOriginalHoldsTheProperUntilReconciliationConfirmsIt()
        {
            await using var h = await Harness.Start();
            var original = await h.Run([A], "response-lost");

            var blocked = await h.Run([Proper]);
            Assert.Equal(("native-receipt-present", "proper-awaits-confirmed-submission"), Assert.Single(Statuses(blocked)));
            await h.Restart();
            Assert.Equal("native-receipt-present", Assert.Single(Statuses(await h.Run([Proper]))).Item1);
            Assert.Equal(1, Adds(h));

            await h.Reconcile(original);
            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([Proper]))).Item1);
            Assert.Equal(2, Adds(h));
        }

        /// <summary>The plan saw nothing held; what happens between it and the confirmation decides.</summary>
        [Theory]
        [InlineData("ok", "submitted")]
        [InlineData("response-lost", "native-receipt-present")]
        public async Task AStalePlanIsDecidedAgainWhenItReserves(string original, string outcome)
        {
            await using var h = await Harness.Start();
            var stale = await Plan(h, Proper);
            await h.Run([A], original);
            h.Daemon.Mode = "ok";
            h.Feed.Titles = [Proper];

            var result = await Confirm(h, stale);

            var entry = Assert.Single(Statuses(result));
            Assert.Equal(outcome, entry.Item1);
            if (original != "ok") Assert.Equal("proper-awaits-confirmed-submission", entry.Item2);
        }

        [Fact]
        public async Task AStalePlanOfTheOriginalCannotFollowItsProper()
        {
            await using var h = await Harness.Start();
            var stale = await Plan(h, A);
            await h.Run([Proper]);
            h.Feed.Titles = [A];

            Assert.Equal("native-receipt-present", Assert.Single(Statuses(await Confirm(h, stale))).Item1);
            Assert.Equal(1, Adds(h));
        }

        [Fact]
        public async Task AProperOfAReleasePythonDownloadedNeedsNoClaim()
        {
            await using var h = await Harness.Start(releases: [(A, true)]);

            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([Proper]))).Item1);

            Assert.Empty(h.Rows(h.Ledger, "SELECT * FROM episode_proper_claims"));
            Assert.Equal("filtered-out", Assert.Single(Statuses(await h.Run([Proper]))).Item1);
            Assert.Equal(1, Adds(h));
        }

        [Fact]
        public async Task AReservationMadeBeforeIntentsStillHoldsTheEpisode()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            // What a ledger from before submission intents holds: the reservation alone.
            h.Sql(h.Ledger, "DELETE FROM submission_intents");
            var reservations = h.Rows(h.Ledger, "SELECT * FROM submission_reservations");
            await h.Restart();

            var blocked = await h.Run([Proper]);

            Assert.Equal(("native-receipt-present", "proper-blocked-unidentified-reservation"), Assert.Single(Statuses(blocked)));
            Assert.Equal(reservations, h.Rows(h.Ledger, "SELECT * FROM submission_reservations"));
            Assert.Equal(1, Adds(h));
        }

        [Fact]
        public async Task ARuleWithoutPropersKeepsTheEpisodeHeld()
        {
            await using var h = await Harness.Start(yaml: "[{Show: {identified_by: ep, propers: false}}]");
            await h.Run([A]);

            Assert.Equal(("filtered-out", "EpisodeQualityDownloaded"), Assert.Single(Statuses(await h.Run([Proper]))));
            Assert.Equal(1, Adds(h));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheRepeatedDownloadSettingStillWithholdsAProper(bool enabled)
        {
            // One quality of an episode downloaded twice: the task the setting is about.
            await using var h = await Harness.Start(releases: [(A, true), (B, true)]);
            var setting = h.Factory.Services.GetRequiredService<IConfiguration>();
            setting[RepeatedDownloadExecution.Setting] = "true";
            await h.Run([Second]);
            setting[RepeatedDownloadExecution.Setting] = enabled ? "true" : "false";

            var record = await h.Run(["Show.S01E02.PROPER.720p.HDTV.x264-AAA"]);

            Assert.Equal(enabled ? "submitted" : "blocked", Assert.Single(Statuses(record)).Item1);
            if (!enabled) Assert.Equal(RepeatedDownloadExecution.WithheldReason, Assert.Single(Statuses(record)).Item2);
            Assert.Equal(enabled ? 2 : 1, Adds(h));
        }

        /// <summary>The imported library does not know of the handoff; acceptance does.</summary>
        [Fact]
        public async Task AProperListedBehindAnotherQualityIsSelected()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);

            var record = await h.Run([HigherQuality, Proper]);

            Assert.Equal(["filtered-out", "submitted"], Statuses(record).Select(status => status.Item1));
            Assert.Equal(2, Adds(h));
        }
    }
}
