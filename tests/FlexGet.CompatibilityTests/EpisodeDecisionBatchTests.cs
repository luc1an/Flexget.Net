using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EpisodeDecisionBatchTests
    {
        private static EpisodeDecisionCandidate Candidate(string id, string title, string quality = "720p", int proper = 0)
            => new(id, StatefulProbe.Parse(title, "Show")!, StatefulProbe.Quality(quality), proper);

        [Fact]
        public void DifferentEpisodesAreInspectedIndependently()
        {
            var candidates = new[]
            {
                Candidate("c1", "Show S01E01"),
                Candidate("c2", "Show S01E02")
            };
            var records = new[]
            {
                new EpisodeHistoryRecord("r1", "S01E01", StatefulProbe.Quality("720p"), 0, true)
            };
            var result = EpisodeDecisionBatch.Evaluate(candidates, records, true, false, true);
            Assert.Equal(EpisodeDecisionBatchStatus.Inspected, result.Status);
            Assert.Equal(EpisodeDownloadedStatus.RejectDownloadedQuality, result.Items[0].DownloadedBranch);
            Assert.Equal(EpisodeDownloadedStatus.TrackingRequired, result.Items[1].DownloadedBranch);
        }

        [Fact]
        public void MissingHistoryDoesNotEvaluateAnyCandidate()
        {
            var result = EpisodeDecisionBatch.Evaluate([Candidate("c1", "Show S01E01")],
                [], false, true, true);
            Assert.Equal(EpisodeDecisionBatchStatus.MissingHistory, result.Status);
            Assert.Empty(result.Items);
        }

        [Fact]
        public void DuplicateCandidateIdsAreInvalid()
        {
            var result = EpisodeDecisionBatch.Evaluate(
                [Candidate("c1", "Show S01E01"), Candidate("c1", "Show S01E02")],
                [], true, true, true);
            Assert.Equal(EpisodeDecisionBatchStatus.InvalidInput, result.Status);
        }

        [Fact]
        public void CancellationDoesNotReturnPartialEvidence()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var result = EpisodeDecisionBatch.Evaluate([Candidate("c1", "Show S01E01")],
                [], true, true, true, cancellation: cancellation.Token);
            Assert.Equal(EpisodeDecisionBatchStatus.Cancelled, result.Status);
            Assert.Empty(result.Items);
        }
    }
}
