using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EpisodeDownloadedDecisionTests
    {
        private static EpisodeHistoryReport History(string quality = "720p", int proper = 0)
            => new(EpisodeHistoryStatus.Inspected, ["S01E01"],
                [new EpisodeHistoryMatch("r1", true, proper, StatefulProbe.Quality(quality))]);

        [Fact]
        public void NewerProperIsAcceptedBeforeDownloadedQualityRejection()
        {
            var result = EpisodeDownloadedDecision.Evaluate(History(proper: 0),
                StatefulProbe.Quality("720p"), 1, upgrade: false, propers: true);
            Assert.Equal(EpisodeDownloadedStatus.AcceptProper, result.Status);
        }

        [Fact]
        public void DisabledPropersRejectsAlreadyDownloadedQuality()
        {
            var result = EpisodeDownloadedDecision.Evaluate(History(),
                StatefulProbe.Quality("720p"), 2, upgrade: true, propers: false);
            Assert.Equal(EpisodeDownloadedStatus.RejectDownloadedQuality, result.Status);
        }

        [Fact]
        public void UpgradeRejectsLowerQuality()
        {
            var result = EpisodeDownloadedDecision.Evaluate(History("1080p"),
                StatefulProbe.Quality("720p"), 0, upgrade: true, propers: true);
            Assert.Equal(EpisodeDownloadedStatus.RejectWorseQuality, result.Status);
        }

        [Fact]
        public void UpgradeAcceptsHigherQuality()
        {
            var result = EpisodeDownloadedDecision.Evaluate(History("720p"),
                StatefulProbe.Quality("1080p"), 0, upgrade: true, propers: true);
            Assert.Equal(EpisodeDownloadedStatus.AcceptUpgrade, result.Status);
        }

        [Fact]
        public void NoDownloadedHistoryRequiresTrackingRatherThanAssumedAcceptance()
        {
            var history = new EpisodeHistoryReport(EpisodeHistoryStatus.Inspected, ["S01E01"], []);
            Assert.Equal(EpisodeDownloadedStatus.TrackingRequired,
                EpisodeDownloadedDecision.Evaluate(history, StatefulProbe.Quality("720p"), 0, false, true).Status);
        }

        [Fact]
        public void IncompleteHistoryIsNeverEvaluatedAsDownloaded()
        {
            var history = new EpisodeHistoryReport(EpisodeHistoryStatus.MissingHistory, [], []);
            Assert.Equal(EpisodeDownloadedStatus.Unsupported,
                EpisodeDownloadedDecision.Evaluate(history, StatefulProbe.Quality("720p"), 0, true, true).Status);
        }
        [Fact]
        public void DuplicateRecordIdentifiersCannotProduceUpgradeAcceptance()
        {
            var quality = StatefulProbe.Quality("720p");
            var history = new EpisodeHistoryReport(EpisodeHistoryStatus.Inspected, ["S01E01"],
            [
                new EpisodeHistoryMatch("r1", true, 0, quality),
                new EpisodeHistoryMatch("r1", false, 0, quality)
            ]);
            var result = EpisodeDownloadedDecision.Evaluate(history, StatefulProbe.Quality("1080p"), 0, true, true);
            Assert.Equal(EpisodeDownloadedStatus.AmbiguousHistory, result.Status);
        }

        [Fact]
        public void InvalidProperEvidenceCannotProduceAcceptance()
        {
            var history = new EpisodeHistoryReport(EpisodeHistoryStatus.Inspected, ["S01E01"],
                [new EpisodeHistoryMatch("r1", true, -1, StatefulProbe.Quality("720p"))]);
            var result = EpisodeDownloadedDecision.Evaluate(history, StatefulProbe.Quality("720p"), 1, false, true);
            Assert.Equal(EpisodeDownloadedStatus.Unsupported, result.Status);
        }

        [Fact]
        public void InvalidHistoryRecordIdCannotProduceUpgradeAcceptance()
        {
            var history = new EpisodeHistoryReport(EpisodeHistoryStatus.Inspected, ["S01E01"],
                [new EpisodeHistoryMatch("not a valid id", true, 0, StatefulProbe.Quality("720p"))]);
            var result = EpisodeDownloadedDecision.Evaluate(history, StatefulProbe.Quality("1080p"), 0, true, true);
            Assert.Equal(EpisodeDownloadedStatus.Unsupported, result.Status);
        }

    }
}
