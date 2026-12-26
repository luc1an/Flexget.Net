using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EpisodeCandidateSelectionTests
    {
        private static EpisodeDecisionCandidate Candidate(string id, string episode, string quality, int proper = 0)
            => new(id, StatefulProbe.Parse("Show " + episode, "Show")!, StatefulProbe.Quality(quality), proper);

        [Fact]
        public void HigherQualityIsOnlyProvisionalWinnerForSameEpisode()
        {
            var rows = new[]
            {
                Candidate("a", "S01E01", "720p"),
                Candidate("b", "S01E01", "1080p")
            };
            var history = new[] { new EpisodeHistoryRecord("r1", "S01E01", StatefulProbe.Quality("480p"), 0, true) };
            var result = EpisodeCandidateSelection.Inspect(rows, history, true, true, true);
            Assert.Equal(EpisodeDecisionBatchStatus.Inspected, result.Status);
            Assert.Equal(EpisodeCandidateSelectionStatus.CompetingCandidate, result.Items[0].Selection);
            Assert.Equal(EpisodeCandidateSelectionStatus.ProvisionalWinner, result.Items[1].Selection);
        }

        [Fact]
        public void DifferentEpisodesDoNotCompete()
        {
            var rows = new[] { Candidate("a", "S01E01", "720p"), Candidate("b", "S01E02", "1080p") };
            var history = new[]
            {
                new EpisodeHistoryRecord("r1", "S01E01", StatefulProbe.Quality("480p"), 0, true),
                new EpisodeHistoryRecord("r2", "S01E02", StatefulProbe.Quality("480p"), 0, true)
            };
            var result = EpisodeCandidateSelection.Inspect(rows, history, true, true, true);
            Assert.All(result.Items, item => Assert.Equal(EpisodeCandidateSelectionStatus.ProvisionalWinner, item.Selection));
        }

        [Fact]
        public void MissingHistoryProducesNoSelection()
        {
            var result = EpisodeCandidateSelection.Inspect([Candidate("a", "S01E01", "720p")],
                [], false, true, true);
            Assert.Equal(EpisodeDecisionBatchStatus.MissingHistory, result.Status);
            Assert.Empty(result.Items);
        }
    }
}
