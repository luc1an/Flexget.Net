using FlexGet.DecisionPreview;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EpisodeHistoryPreviewTests
    {
        [Fact]
        public void EvidenceIsProjectedWithoutPrivateIdsOrFinalAcceptance()
        {
            var candidate = new EpisodeDecisionCandidate("private-candidate-id",
                StatefulProbe.Parse("Show S01E01", "Show")!, StatefulProbe.Quality("1080p"), 0);
            var record = new EpisodeHistoryRecord("private-history-id", "S01E01",
                StatefulProbe.Quality("720p"), 0, true);
            var report = EpisodeHistoryPreview.Inspect([candidate], [record], true, true, true);
            Assert.Equal(EpisodeDecisionBatchStatus.Inspected, report.Status);
            var entry = Assert.Single(report.Entries);
            Assert.Equal("E1", entry.EntryId);
            Assert.Equal(EpisodeDownloadedStatus.AcceptUpgrade, entry.DownloadedBranch);
            Assert.False(entry.FinalTaskDecision);
            var serialized = System.Text.Json.JsonSerializer.Serialize(report);
            Assert.DoesNotContain("private-candidate-id", serialized);
            Assert.DoesNotContain("private-history-id", serialized);
        }

        [Fact]
        public void IncompleteHistoryNeverReturnsDecisions()
        {
            var candidate = new EpisodeDecisionCandidate("private",
                StatefulProbe.Parse("Show S01E01", "Show")!, StatefulProbe.Quality("720p"), 0);
            var report = EpisodeHistoryPreview.Inspect([candidate], [], false, true, true);
            Assert.Equal(EpisodeDecisionBatchStatus.MissingHistory, report.Status);
            Assert.Empty(report.Entries);
        }
    }
}
