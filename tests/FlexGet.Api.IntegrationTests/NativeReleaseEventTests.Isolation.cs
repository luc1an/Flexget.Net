using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed partial class NativeReleaseEventTests
    {
        /// <summary>
        /// Both entries are observed, and they are one release in the native order, as pinned
        /// FlexGet keeps one release row for a title seen twice (native-order-cases.json,
        /// duplicate-entries).
        /// </summary>
        [Fact]
        public async Task DuplicateEntriesAreOneReleaseInDiscoveryAndReplayWithoutChange()
        {
            await using var h = await Harness.Start();

            await h.Run([A, B, A]);

            Assert.Equal(3, h.Rows(h.Ledger, "SELECT * FROM release_observations").Length);
            Assert.Equal(Expected((A, true), (B, false)), h.Order());
            var events = h.Stored();
            await h.Restart();
            Assert.Equal(0, h.Events.Replay(h.Owner));
            Assert.Equal(events, h.Stored());
        }

        /// <summary>
        /// A series the library does not hold, beside one it does: an unconfirmed submission
        /// holds the episode through a restart, and reconciliation makes it a download.
        /// </summary>
        [Fact]
        public async Task ANewSeriesKeepsAnUnconfirmedEpisodeThroughRestartAndReconciliation()
        {
            const string fresh = "Fresh.S05E01.720p.HDTV.x264-AAA";
            await using var h = await Harness.Start(yaml: "[{Show: {identified_by: ep}}, Fresh]");
            var original = await h.Run([fresh], "response-lost");
            await h.Restart();

            var held = await h.Run([fresh]);
            Assert.Equal("native-receipt-present", Assert.Single(Statuses(held)).Item1);
            // Not yet a download: nothing is known about the seasons before it.
            Assert.Equal(1, Adds(h));

            await h.Reconcile(original);
            Assert.Equal(("filtered-out", "EpisodeQualityDownloaded"), Assert.Single(Statuses(await h.Run([fresh]))));
            Assert.Equal(("blocked", "series-new-baseline-unestablished"),
                Assert.Single(Statuses(await h.Run(["Fresh.S01E01.720p.HDTV.x264-AAA"]))));
            Assert.Equal(1, Adds(h));
        }
    }
}
