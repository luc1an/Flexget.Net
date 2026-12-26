using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Quality;
using Microsoft.Extensions.Configuration;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Acceptance over the releases this application itself handed off.</summary>
    public sealed partial class NativeReleaseEventTests
    {
        /// <summary>Every way a handoff becomes confirmed leaves the proper selectable behind another quality.</summary>
        [Theory]
        [InlineData("added")]
        [InlineData("duplicate")]
        [InlineData("present-before-add")]
        [InlineData("reconciled")]
        public async Task EveryConfirmedHandoffCountsAsHeld(string provenance)
        {
            await using var h = await Harness.Start();
            if (provenance == "present-before-add") h.Daemon.Torrents.Add(TorrentMetainfo.Magnet(Magnet(A)).Hash);
            var first = await h.Run([A], provenance switch { "duplicate" => "duplicate", "reconciled" => "response-lost", _ => "ok" });
            if (provenance == "reconciled") await h.Reconcile(first);
            Assert.Equal(provenance, Assert.Single(h.History.SubmissionIntents(h.Owner)).Provenance);
            await h.Restart();
            var adds = Adds(h);

            var record = await h.Run([HigherQuality, Proper]);

            Assert.Equal(["filtered-out", "submitted"], Statuses(record).Select(s => s.Item1));
            Assert.Equal(adds + 1, Adds(h));
            Assert.Equal(1, h.History.SubmissionIntents(h.Owner).Last().ProperCount);
        }

        /// <summary>What is not a confirmed, identified handoff is no evidence, and the reservation still holds.</summary>
        [Theory]
        [InlineData("uncertain")]
        [InlineData("no-intent")]
        public async Task AnUnconfirmedOrUnidentifiedHoldIsNoEvidenceAndStillBlocks(string held)
        {
            await using var h = await Harness.Start();
            await h.Run([A], held == "uncertain" ? "response-lost" : "ok");
            if (held == "no-intent") h.Sql(h.Ledger, "DELETE FROM submission_intents");

            var record = await h.Run([HigherQuality, Proper]);

            // The other quality is selected, as before, and refused; nothing is submitted.
            Assert.Equal(["native-receipt-present", "filtered-out"], Statuses(record).Select(s => s.Item1));
            Assert.Equal(1, Adds(h));
        }

        /// <summary>A handoff whose release is not established is never read as no handoff.</summary>
        [Fact]
        public async Task AnIncompleteHandoffLeavesItsEpisodeUndecided()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            h.Sql(h.Ledger, """
                INSERT INTO submission_intents(execution_id,entry_id,owner,kind,configured_series,canonical_series,episode,quality,
                    proper_count,title_digest,endpoint,hash,state,provenance,created,resolved)
                SELECT 'other',entry_id,owner,kind,configured_series,canonical_series,'S01E02',NULL,NULL,title_digest,endpoint,hash,
                    state,provenance,created,resolved FROM submission_intents
                """);

            var record = await h.Run([Second]);

            Assert.Equal("blocked", Assert.Single(Statuses(record)).Item1);
            Assert.Equal("undecided", record.GetProperty("entries")[0].GetProperty("decision").GetString());
            Assert.Equal(1, Adds(h));
        }

        [Fact]
        public async Task AStalePlanFollowsTheHandoffMadeSinceAndTheNextRunTakesTheProper()
        {
            await using var h = await Harness.Start();
            var stale = await Plan(h, HigherQuality, Proper);
            Assert.Equal(["eligible", "filtered-out"], Statuses(stale).Select(s => s.Item1));
            await h.Run([A]);
            h.Feed.Titles = [HigherQuality, Proper];

            var result = await Confirm(h, stale);

            Assert.Equal(["native-receipt-present", "filtered-out"], Statuses(result).Select(s => s.Item1));
            Assert.Equal(1, Adds(h));
            Assert.Equal(["filtered-out", "submitted"], Statuses(await h.Run([HigherQuality, Proper])).Select(s => s.Item1));
        }

        /// <summary>The evidence is the ledger's intents, not the native events projected from them.</summary>
        [Fact]
        public async Task AnInterruptedProjectionDoesNotChangeWhatIsHeld()
        {
            await using var h = await Harness.Start();
            h.Events.Observe = (_, _) => throw new IOException("stopped");
            await h.Run([A]);

            var record = await h.Run([HigherQuality, Proper]);

            Assert.Equal(["filtered-out", "submitted"], Statuses(record).Select(s => s.Item1));
            await h.Restart();
            h.Events.Replay(h.Owner);
            Assert.Equal(2, Adds(h));
        }

        /// <summary>
        /// Pinned FlexGet takes both (native-order-cases.json, propers-of-two-downloaded-qualities).
        /// Here only the imported history can hold two qualities.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PropersOfTwoDownloadedQualitiesAreBothSubmitted(bool handedOffProperFirst)
        {
            const string highProper = "Show.S01E01.PROPER.1080p.HDTV.x264-AAA";
            await using var h = await Harness.Start(releases: [(A, true)], import: false);
            h.Sql(h.Fixture.DatabasePath, $"INSERT INTO episode_releases VALUES(2,1,'1080p hdtv h264',0,1,'{HigherQuality}','2020')");
            h.Import();
            if (handedOffProperFirst) await h.Run([Proper]);

            var record = await h.Run(handedOffProperFirst ? [highProper] : [Proper, highProper]);

            Assert.All(Statuses(record), s => Assert.Equal("submitted", s.Item1));
            Assert.Equal(2, Adds(h));
            Assert.All(Statuses(await h.Run([Proper, highProper])), s => Assert.Equal("filtered-out", s.Item1));
            Assert.Equal(2, Adds(h));
        }

        [Fact]
        public void OnlyTheOwnersConfirmedTaskHandoffsToTheEndpointAreProjected()
        {
            var folder = Path.Combine(Path.GetTempPath(), "flexget-evidence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["FLEXGET_EXECUTION_DB"] = Path.Combine(folder, "executions.sqlite") }).Build();
            using (var store = new ExecutionHistoryStore(configuration))
            {
                void Intent(string execution, string owner, string kind, string endpoint, IntentOutcome? outcome)
                {
                    var record = new ExecutionRecord(execution, "t", "s", "execute", "completed", DateTimeOffset.UtcNow, null,
                        [new("E1", "title", "accepted", "submitted", "r", "ab")]);
                    Assert.True(store.Reserve([execution], execution, "E1", "ab", endpoint,
                        new(owner, kind, new("Show", "Show", "S01E01", "720p hdtv h264", 0, Sha(execution)))));
                    if (outcome is not null) store.SaveOutcome(owner, record, "E1", outcome);
                }
                Intent("added", "me", "task", "here", IntentOutcome.Added);
                Intent("reserved", "me", "task", "here", null);
                Intent("uncertain", "me", "task", "here", IntentOutcome.Uncertain);
                Intent("refused", "me", "task", "here", IntentOutcome.NotSubmitted);
                Intent("manual", "me", "manual", "here", IntentOutcome.Added);
                Intent("theirs", "them", "task", "here", IntentOutcome.Added);
                Intent("elsewhere", "me", "task", "there", IntentOutcome.Added);

                var projected = ((IExecutionEvidence)store).ConfirmedHandoffs("me", "here", 100);

                Assert.Equal(Sha("added"), Assert.Single(projected).TitleDigest);
            }
            Directory.Delete(folder, recursive: true);
        }

        private static readonly LegacySeriesIdentities.Resolution TwoSeries = new(new Dictionary<string, LegacySeriesIdentities.Row>
        {
            ["Show"] = new(1, "Show", "ep", "ep", null, false),
            ["Alias"] = new(1, "Show", "ep", "ep", null, true),
            ["Other"] = new(2, "Other", "ep", "ep", null, false)
        }, new HashSet<string>());

        private static SyntheticState Histories(params string[] names) => new("legacy-snapshot", true,
            seriesHistories: names.Select(name => new EpisodeAcceptanceSnapshot(name, true, true, true, [])));

        private static ConfirmedHandoff Handoff(string? configured, string? canonical) =>
            new(1, configured, canonical, "S01E01", "720p hdtv h264", 0, new string('a', 64));

        /// <summary>Held and unestablished episodes per history.</summary>
        private static (int, int)[] Projected(SyntheticState state, ConfirmedHandoff handoff) =>
            LedgerEvidence.WithHandoffs(state, [handoff], TwoSeries).SeriesHistories.Select(h => (h.Handoffs.Count, h.Unestablished.Count)).ToArray();

        [Fact]
        public void AHandoffBelongsToTheSeriesItWasRecordedForOrTheEpisodeIsUnestablished()
        {
            // Every configured name of one library series is that series.
            Assert.Equal([(1, 0), (1, 0), (0, 0)], Projected(Histories("Show", "Alias", "Other"), Handoff("Show", "Show")));
            // Recorded for another library series than the one the shared name resolves to now.
            Assert.Equal([(0, 1), (0, 0)], Projected(Histories("Show", "Other"), Handoff("Show", "Show Renamed")));
            // Nothing to do with these.
            Assert.Equal([(0, 0), (0, 0)], Projected(Histories("Show", "Other"), Handoff("Third", "Third")));
        }

        /// <summary>A handoff has no position among the history releases, and none is needed.</summary>
        [Theory]
        [InlineData(1, 0, 1, false)]
        [InlineData(1, 0, 2, true)]
        [InlineData(0, 1, 1, false)]
        [InlineData(0, 1, 2, true)]
        [InlineData(3, 2, 3, false)]
        [InlineData(null, 1, 1, false)]
        [InlineData(null, 1, 2, true)]
        public void AProperHasToExceedBothTheHistoryAndTheHandoffs(int? history, int handoff, int candidate, bool accepted)
        {
            var quality = LegacyHistory.StoredQuality("720p hdtv h264")!;
            var releases = history is { } count ? new[] { new EpisodeHistoryRecord("H1", "S01E01", quality, count, true) } : [];
            var snapshot = new EpisodeAcceptanceSnapshot("Show", true, true, true, releases)
                .With([new("L1", "S01E01", quality, handoff, true)], []);
            var parsed = FlexGet.SeriesParsing.OfflineSeriesParser.Parse("Show.S01E01.720p.HDTV.x264-AAA", "Show", new()).Value!;

            var result = EpisodeAcceptanceEvaluator.Evaluate([new("E1", parsed, quality, candidate)], snapshot, new());

            Assert.Equal(accepted, result.Items.Single().Decision == FlexGet.Core.Execution.EntryState.Accepted);
        }
    }
}
