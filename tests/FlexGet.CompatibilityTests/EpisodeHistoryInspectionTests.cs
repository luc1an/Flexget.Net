using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EpisodeHistoryInspectionTests
    {
        private static EpisodeHistoryRecord Release(string id, string identifier = "S01E01", bool downloaded = true)
            => new(id, identifier, StatefulProbe.Quality("720p"), 0, downloaded);

        [Fact]
        public void ExactEpisodeEvidenceIsReadOnlyAndDoesNotDecideAcceptance()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            Assert.NotNull(candidate);
            var rows = new[] { Release("r1"), Release("r2", "S01E02") };
            var report = EpisodeHistoryInspection.Inspect(candidate, rows, true);
            Assert.Equal(EpisodeHistoryStatus.Inspected, report.Status);
            Assert.Equal(new[] { "S01E01" }, report.Identifiers);
            Assert.Equal("r1", Assert.Single(report.Matches).RecordId);
            Assert.Equal(2, rows.Length);
        }

        [Fact]
        public void IncompleteHistoryCannotBeInterpretedAsNoDownloads()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var report = EpisodeHistoryInspection.Inspect(candidate, [], false);
            Assert.Equal(EpisodeHistoryStatus.MissingHistory, report.Status);
            Assert.Empty(report.Matches);
        }

        [Theory]
        [InlineData("Show.S01.720p")]
        [InlineData("Show.2026.10.20.720p")]
        public void PackAndDateIdentityDoNotEnterSingleEpisodeProfile(string title)
        {
            var candidate = StatefulProbe.Parse(title, "Show");
            Assert.Equal(EpisodeHistoryStatus.UnsupportedIdentity,
                EpisodeHistoryInspection.Inspect(candidate, [], true).Status);
        }

        [Fact]
        public void DuplicateDownloadedQualityIsAmbiguous()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var report = EpisodeHistoryInspection.Inspect(candidate, [Release("r1"), Release("r2")], true);
            Assert.Equal(EpisodeHistoryStatus.AmbiguousHistory, report.Status);
            Assert.Empty(report.Matches);
        }

        [Fact]
        public void CancellationDoesNotLeakPartialMatches()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var report = EpisodeHistoryInspection.Inspect(candidate, [Release("r1")], true, cancellation: new CancellationToken(true));
            Assert.Equal(EpisodeHistoryStatus.Cancelled, report.Status);
            Assert.Empty(report.Matches);
        }
        [Fact]
        public void MatchingHistoryRetainsQualityAndProperEvidence()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var quality = StatefulProbe.Quality("1080p");
            var rows = new[] { new EpisodeHistoryRecord("r1", "S01E01", quality, 2, true) };
            var report = EpisodeHistoryInspection.Inspect(candidate, rows, true);
            Assert.Equal(EpisodeHistoryStatus.Inspected, report.Status);
            var match = Assert.Single(report.Matches);
            Assert.Equal(quality, match.Quality);
            Assert.Equal(2, match.ProperCount);
            Assert.True(match.Downloaded);
        }

        [Fact]
        public void MissingHistoryNeverExposesQualityEvidence()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var report = EpisodeHistoryInspection.Inspect(candidate,
                [new EpisodeHistoryRecord("r1", "S01E01", StatefulProbe.Quality("1080p"), 1, true)], false);
            Assert.Equal(EpisodeHistoryStatus.MissingHistory, report.Status);
            Assert.Empty(report.Matches);
        }

        [Theory]
        [InlineData("S1E")]
        [InlineData("s01e01")]
        [InlineData("S01E01-S01E02")]
        [InlineData("2026-10-20")]
        public void NoncanonicalSyntheticHistoryIdentifiersAreRejected(string identifier)
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var report = EpisodeHistoryInspection.Inspect(candidate, [Release("r1", identifier)], true);
            Assert.Equal(EpisodeHistoryStatus.InvalidInput, report.Status);
            Assert.Empty(report.Matches);
        }

        [Fact]
        public void UnrelatedValidEpisodeHistoryIsNotMistakenForCurrentEpisode()
        {
            var candidate = StatefulProbe.Parse("Show.S01E01.720p", "Show");
            var report = EpisodeHistoryInspection.Inspect(candidate, [Release("r1", "S01E02")], true);
            Assert.Equal(EpisodeHistoryStatus.Inspected, report.Status);
            Assert.Empty(report.Matches);
        }

    }
}
