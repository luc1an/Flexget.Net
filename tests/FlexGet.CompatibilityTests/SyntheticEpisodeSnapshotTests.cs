using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class SyntheticEpisodeSnapshotTests
    {
        [Fact]
        public void SnapshotRetainsEpisodeHistoryWithoutProductionEffects()
        {
            var records = new[] { new EpisodeHistoryRecord("r1", "S01E01", StatefulProbe.Quality("720p"), 0, true) };
            var snapshot = new SyntheticState("snapshot-v1", true, episodes: records);
            Assert.Single(snapshot.Episodes);
            Assert.Empty(snapshot.Releases);
            Assert.Empty(snapshot.Existing);
        }

        [Fact]
        public void EpisodeHistoryIsBoundedAtConstruction()
        {
            var records = Enumerable.Range(0, 5000)
                .Select(i => new EpisodeHistoryRecord("r" + i, "S01E01", StatefulProbe.Quality("720p"), 0, false));
            var snapshot = new SyntheticState("snapshot-v1", true, episodes: records);
            Assert.Equal(4097, snapshot.Episodes.Count);
        }
    }
}
