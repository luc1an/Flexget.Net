using System.Text.Json;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using FlexGet.Quality;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>
    /// The ordering modes of the release candidates. The source order is the order of the
    /// Python FlexGet 3.22.6 compatible pipeline; the quality-first order is the
    /// presentation order of the upstream best_quality comparison.
    /// </summary>
    public sealed class CandidateOrderingTests
    {
        private static SimulationEntry Entry(int source, string? quality = null) =>
            new("E" + source, "Entry " + source, null, null, quality, null, "undecided", "no-accepting-rule",
                [], [], false, false) { SourceIndex = source };

        private static CandidateOrdering.Rank Rank(string? title, int properCount = 0) =>
            new(title is null ? null : OfflineQuality.ParseTitle(title).Value, properCount);

        [Fact]
        public void OnlyTheTwoSupportedModesAreAccepted()
        {
            Assert.Equal("python-compatible", CandidateOrdering.Resolve(null));
            Assert.Equal("python-compatible", CandidateOrdering.Resolve(""));
            Assert.Equal("python-compatible", CandidateOrdering.Resolve("python-compatible"));
            Assert.Equal("quality-first", CandidateOrdering.Resolve("quality-first"));
            Assert.True(CandidateOrdering.IsKnown("python-compatible"));
            Assert.True(CandidateOrdering.IsKnown("quality-first"));
            Assert.False(CandidateOrdering.IsKnown("latest"));
            var problem = Assert.Throws<SimulationProblem>(() => CandidateOrdering.Resolve("latest"));
            Assert.Equal(400, problem.Status);
            Assert.Equal("ordering-mode-not-supported", problem.Message);
            Assert.Throws<ArgumentException>(() => CandidateOrdering.Order([], [], "latest"));
        }

        [Fact]
        public void ThePythonCompatibleModeKeepsTheSourceOrder()
        {
            var entries = new[] { Entry(1, "720p"), Entry(2, "1080p"), Entry(3, "720p") };
            var ranks = new[] { Rank("720p"), Rank("1080p"), Rank("720p") };
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.PythonCompatible);
            Assert.Equal(new[] { "E1", "E2", "E3" }, ordered.Select(e => e.Id));
            Assert.Equal(new[] { 1, 2, 3 }, ordered.Select(e => e.SourceIndex));
        }

        [Fact]
        public void TheQualityFirstModeRanksByQualityThenProperCountThenSourcePosition()
        {
            var entries = new[] { Entry(1, "720p"), Entry(2, "1080p"), Entry(3, "1080p") };
            var ranks = new[] { Rank("720p"), Rank("1080p", 1), Rank("1080p", 0) };
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.QualityFirst);
            // The better proper count wins, and the equal quality keeps the source order.
            Assert.Equal(new[] { "E2", "E3", "E1" }, ordered.Select(e => e.Id));
        }

        [Fact]
        public void EqualRankingValuesKeepTheRelativeSourceOrder()
        {
            var entries = new[] { Entry(1, "720p"), Entry(2, "720p"), Entry(3, "720p"), Entry(4, "720p") };
            var ranks = new[] { Rank("720p"), Rank("720p"), Rank("720p"), Rank("720p") };
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.QualityFirst);
            Assert.Equal(new[] { "E1", "E2", "E3", "E4" }, ordered.Select(e => e.Id));
        }

        [Fact]
        public void TheProperCountBreaksTheTieOfEqualQualities()
        {
            var entries = new[] { Entry(1, "720p"), Entry(2, "720p") };
            var ranks = new[] { Rank("720p"), Rank("720p", 1) };
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.QualityFirst);
            // The candidate with the proper count of its parsed identity is ranked first.
            Assert.Equal(new[] { "E2", "E1" }, ordered.Select(e => e.Id));
        }

        [Fact]
        public void TheOrderingNeverChangesTheSourcePositionOfACandidate()
        {
            // Twelve candidates, so a string order of the identifiers would put the
            // twelfth candidate before the second one.
            var entries = Enumerable.Range(1, 12).Select(i => Entry(i, "720p")).ToArray();
            var ranks = Enumerable.Range(1, 12).Select(_ => Rank("720p")).ToArray();
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.QualityFirst);
            Assert.Equal(Enumerable.Range(1, 12), ordered.Select(e => e.SourceIndex));
            Assert.Equal(Enumerable.Range(1, 12).Select(i => "E" + i), ordered.Select(e => e.Id));
        }

        [Fact]
        public void UnrankedCandidatesStayVisibleAtTheEnd()
        {
            // A candidate without a parsed quality and a candidate with an unknown quality
            // are unranked. Both keep their relative source order and stay listed.
            var entries = new[] { Entry(1, "720p"), Entry(2), Entry(3, "unknown"), Entry(4, "1080p") };
            var ranks = new[] { Rank("720p"), Rank(null), Rank("Show S01E01"), Rank("1080p") };
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.QualityFirst);
            Assert.Equal(new[] { "E4", "E1", "E2", "E3" }, ordered.Select(e => e.Id));
        }

        [Fact]
        public void EveryCandidateSurvivesTheOrdering()
        {
            var entries = Enumerable.Range(1, 25).Select(i => Entry(i, i % 3 == 0 ? "1080p" : "720p")).ToArray();
            var ranks = Enumerable.Range(1, 25).Select(i => Rank(i % 3 == 0 ? "1080p" : "720p")).ToArray();
            foreach (var mode in new[] { CandidateOrdering.PythonCompatible, CandidateOrdering.QualityFirst })
            {
                var ordered = CandidateOrdering.Order(entries, ranks, mode);
                Assert.Equal(25, ordered.Length);
                Assert.Equal(entries.Select(e => e.Id).OrderBy(id => id, StringComparer.Ordinal),
                    ordered.Select(e => e.Id).OrderBy(id => id, StringComparer.Ordinal));
                Assert.Equal(Enumerable.Range(1, 25), ordered.Select(e => e.SourceIndex).OrderBy(index => index));
            }
        }

        [Fact]
        public void TheOrderingNeverChangesACandidateIdentity()
        {
            var entries = new[] { Entry(1, "720p"), Entry(2, "1080p") };
            var ranks = new[] { Rank("720p"), Rank("1080p") };
            var ordered = CandidateOrdering.Order(entries, ranks, CandidateOrdering.QualityFirst);
            Assert.Equal("E2", ordered[0].Id);
            Assert.Equal(2, ordered[0].SourceIndex);
            Assert.Equal("E1", ordered[1].Id);
            Assert.Equal(1, ordered[1].SourceIndex);
        }

        public static IEnumerable<object[]> UpstreamCases() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/multi-series-cases.json")))
            .RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()!, c.GetRawText() });

        [Theory, MemberData(nameof(UpstreamCases))]
        public void ThePreviewKeepsTheUpstreamSuppliedOrderOfTheCandidates(string id, string json)
        {
            _ = id; var c = JsonDocument.Parse(json).RootElement;
            var supplied = c.GetProperty("input").GetProperty("entries").EnumerateArray().ToArray();
            var request = new DecisionPreviewRequest("T1", PreviewInputJson.ReadInput(c.GetProperty("input").GetRawText()),
                PreviewInputJson.ReadState(c.GetProperty("state").GetRawText()), PreviewInputJson.Clock(c.GetProperty("clock").GetString()!), "seen-first", preferBestSeriesRelease: true);
            var result = DecisionPreviewEngine.Preview(c.GetProperty("yaml").GetString()!, request);
            Assert.Equal(PreviewStatus.Completed, result.Status);
            // The candidates keep the order in which the upstream supplied them.
            Assert.Equal(supplied.Length, result.Entries.Count);
            Assert.Equal(Enumerable.Range(1, supplied.Length).Select(i => "E" + i), result.Entries.Select(e => e.EntryId));
        }

        [Theory, MemberData(nameof(UpstreamCases))]
        public void TheUpstreamFixtureRecordsBothOrdersOfTheSameCandidates(string id, string json)
        {
            _ = id; var c = JsonDocument.Parse(json).RootElement;
            var expected = c.GetProperty("expected");
            var supplied = c.GetProperty("input").GetProperty("entries").EnumerateArray().ToArray();
            // The upstream decisions and the preview policy describe the same candidates. The
            // difference between them is the documented selection policy of the preview, not
            // an ordering of the report.
            Assert.Equal(supplied.Length, expected.GetProperty("upstreamSuppliedOrder").GetArrayLength());
            Assert.Equal(supplied.Length, expected.GetProperty("previewPolicy").GetArrayLength());
        }
    }
}
