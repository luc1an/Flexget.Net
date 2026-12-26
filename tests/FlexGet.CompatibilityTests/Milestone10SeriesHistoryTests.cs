using FlexGet.Core.Execution;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>
    /// Milestone 10 entry gate: source-verified date-only history is the only
    /// series acceptance profile currently authorized. No filesystem or DB access.
    /// </summary>
    public sealed class Milestone10SeriesHistoryTests
    {
        private static readonly DateTimeOffset Clock = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

        private static CompiledStateRules DateRules() =>
            StateRuleCompiler.Compile("""
                {"profile":"synthetic-state-v1","task":"task","early_order":"seen-first",
                 "series_date":{"series_key":"show","upgrade":false,"propers":false}}
                """).Rules!;

        private static StateEntry DateEntry(string id, string title, EntryState state = EntryState.Undecided) =>
            new(id, new Dictionary<string, StateAtom>
            {
                ["title"] = StateAtom.From(title),
                ["url"] = StateAtom.From("fixture-current"),
                ["original_url"] = StateAtom.From("fixture-original")
            }, state, seriesKey: "show", parsed: StatefulProbe.Parse(title, "Show"),
               quality: StatefulProbe.Quality("720p"));

        [Fact]
        public void CompleteEmptyHistoryAllowsFirstDateCandidateWithoutMutatingSnapshot()
        {
            var state = new SyntheticState("v1", true);
            var entry = DateEntry("e1", "Show.2026.10.20.720p");
            Assert.NotNull(entry.Parsed);
            var first = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(), state, [entry], Clock);
            var again = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(), state, [entry], Clock);
            Assert.Equal(StateStatus.Completed, first.Status);
            Assert.Equal(EntryState.Accepted, Assert.Single(first.Decisions).After);
            Assert.Equal(StateReason.FirstMatch, first.Decisions[0].Reason);
            Assert.Equal(first.Decisions, again.Decisions);
            Assert.Empty(first.Intents);
            Assert.Empty(state.Releases);
        }

        [Fact]
        public void MissingHistoryNeverBecomesEmptyHistory()
        {
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                new SyntheticState("v1", false), [DateEntry("e1", "Show.2026.10.20.720p")], Clock);
            Assert.Equal(StateStatus.MissingState, result.Status);
            Assert.Empty(result.Decisions);
            Assert.Empty(result.Intents);
        }

        [Theory]
        [InlineData("Show.S01E01.720p")]
        [InlineData("Show.S01.720p")]
        public void EpisodeAndSeasonCandidatesStayUnsupported(string title)
        {
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                new SyntheticState("v1", true), [DateEntry("e1", title)], Clock);
            Assert.Equal(StateStatus.Unsupported, result.Status);
            Assert.Empty(result.Decisions);
            Assert.Empty(result.Intents);
        }
        [Fact]
        public void MatchingSeriesWithMissingParserMetadataFailsClosed()
        {
            var incomplete = new StateEntry("e1", new Dictionary<string, StateAtom>
            {
                ["title"] = StateAtom.From("unparsed"),
                ["url"] = StateAtom.From("fixture-current"),
                ["original_url"] = StateAtom.From("fixture-original")
            }, seriesKey: "show", quality: StatefulProbe.Quality("720p"));
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                new SyntheticState("v1", true), [incomplete], Clock);
            Assert.Equal(StateStatus.Unsupported, result.Status);
            Assert.Empty(result.Decisions);
            Assert.Empty(result.Intents);
        }

        [Fact]
        public void MissingParserMetadataDoesNotEraseOtherScopedDecisions()
        {
            var incomplete = new StateEntry("e2", new Dictionary<string, StateAtom>
            {
                ["title"] = StateAtom.From("unparsed"),
                ["url"] = StateAtom.From("fixture-current"),
                ["original_url"] = StateAtom.From("fixture-original")
            }, seriesKey: "show", quality: StatefulProbe.Quality("720p"));
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                new SyntheticState("v1", true),
                [DateEntry("e1", "Show.2026.10.20.720p"), incomplete], Clock);
            Assert.Equal(StateStatus.Unsupported, result.Status);
            Assert.Empty(result.Decisions);
            Assert.Empty(result.Intents);
        }

        [Fact]
        public void RejectedCandidateWithMissingMetadataDoesNotBlockActiveSeries()
        {
            var rejected = new StateEntry("e2", new Dictionary<string, StateAtom>
            {
                ["title"] = StateAtom.From("rejected"),
                ["url"] = StateAtom.From("fixture-current"),
                ["original_url"] = StateAtom.From("fixture-original")
            }, EntryState.Rejected, seriesKey: "show", quality: StatefulProbe.Quality("720p"));
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                new SyntheticState("v1", true),
                [DateEntry("e1", "Show.2026.10.20.720p"), rejected], Clock);
            Assert.Equal(StateStatus.Completed, result.Status);
            Assert.Equal(EntryState.Accepted, result.Decisions[0].After);
            Assert.Equal(EntryState.Rejected, result.Decisions[1].After);
            Assert.Empty(result.Intents);
        }

        [Fact]
        public void DownloadedDateQualityRejectsDuplicateWithoutLearningOrWrites()
        {
            var history = new SeriesReleaseRecord("r1", "show", new DateOnly(2026, 10, 20),
                StatefulProbe.Quality("720p"), 0, true);
            var snapshot = new SyntheticState("v1", true, releases: [history]);
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                snapshot, [DateEntry("e1", "Show.2026.10.20.720p")], Clock);
            Assert.Equal(StateStatus.Completed, result.Status);
            var decision = Assert.Single(result.Decisions);
            Assert.Equal(EntryState.Rejected, decision.After);
            Assert.Equal(StateReason.QualityDownloaded, decision.Reason);
            Assert.Contains("r1", decision.Consulted);
            Assert.Empty(result.Intents);
            Assert.Single(snapshot.Releases);
        }

        [Fact]
        public void ConflictingDownloadedHistoryCannotProduceAnAcceptance()
        {
            var quality = StatefulProbe.Quality("720p");
            var snapshot = new SyntheticState("v1", true, releases:
            [
                new SeriesReleaseRecord("r1", "show", new DateOnly(2026, 10, 20), quality, 0, true),
                new SeriesReleaseRecord("r2", "show", new DateOnly(2026, 10, 20), quality, 1, true)
            ]);
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, DateRules(),
                snapshot, [DateEntry("e1", "Show.2026.10.20.720p")], Clock);
            Assert.Equal(StateStatus.AmbiguousState, result.Status);
            Assert.Empty(result.Decisions);
            Assert.Empty(result.Intents);
        }

    }
}
