using System.Text;
using System.Text.Json;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Rss;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class StatefulCompatibilityTests
    {
        private static readonly DateTimeOffset Clock = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        public static IEnumerable<object[]> Cases()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "stateful-cases.json")));
            return doc.RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()!, c.Clone() }).ToArray();
        }
        [Theory, MemberData(nameof(Cases))]
        public void ExactSelectedSourceMethods(string id, JsonElement fixture)
            => Assert.True(JsonElement.DeepEquals(fixture.GetProperty("expected"), JsonSerializer.SerializeToElement(StatefulProbe.Evaluate(fixture))), id);
        private static CompiledStateRules Rules(string extra = "") => StateRuleCompiler.Compile("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"seen-first\"" + extra + "}").Rules!;
        private static StateEntry Entry(EntryState state = EntryState.Undecided) => new("entry-1", new Dictionary<string, StateAtom> { ["title"] = StateAtom.From("synthetic"), ["url"] = StateAtom.From("fixture-url"), ["original_url"] = StateAtom.From("fixture-url") }, state);
        private static StateResult Eval(StatePlugin plugin, CompiledStateRules? rules = null, SyntheticState? state = null, StateLimits? limits = null, CancellationToken token = default)
            => SyntheticStateEvaluator.Evaluate(plugin, rules ?? Rules(",\"seen\":{}"), state ?? new("v1", true), [Entry(EntryState.Accepted)], Clock, limits, token);
        [Theory]
        [InlineData("{\"profile\":\"wrong\"}")]
        [InlineData("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"seen-first\",\"database\":\"private\"}")]
        [InlineData("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"seen-first\",\"retry_failed\":true}")]
        [InlineData("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"seen-first\",\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":1}}")]
        [InlineData("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"seen-first\",\"seen\":{\"fields\":[\"content_files\"]}}")]
        public void InvalidConfigurationCannotBecomeRules(string json) => Assert.Null(StateRuleCompiler.Compile(json).Rules);
        [Fact] public void MissingStateIsNotAnEmptyDatabase() { var r = Eval(StatePlugin.Seen, state: new("v1", false)); Assert.Equal(StateStatus.MissingState, r.Status); Assert.Empty(r.Decisions); Assert.Empty(r.Intents); }
        /// <summary>Pinned FlexGet takes whichever row matches first; every order rejects.</summary>
        [Fact]
        public void SeveralSeenMatchesRejectAsOne()
        {
            var rows = new[] { new SeenRecord("s1", "o1", "fixture", false, "url", "synthetic", Clock), new SeenRecord("s2", "o2", "other", null, "title", "synthetic", Clock) };
            var r = Eval(StatePlugin.Seen, state: new("v1", true, rows));
            Assert.Equal(StateStatus.Completed, r.Status);
            Assert.Equal(StateReason.PreviouslySeen, Assert.Single(r.Decisions).Reason);
            Assert.Equal(new[] { "s1", "s2" }, r.Evidence);
        }
        [Fact]
        public void DuplicateFailureLookupIsDeclined()
        {
            var rows = new[] { new FailureRecord("f1", "synthetic", "fixture-url", 0, null), new FailureRecord("f2", "synthetic", "fixture-url", 0, null) };
            Assert.Equal(StateStatus.AmbiguousState, Eval(StatePlugin.RetryFailed, Rules(",\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":1,\"exponential_backoff\":true}"), new("v1", true, failures: rows)).Status);
        }
        [Fact] public void DuplicateRecordIdentifiersAreInvalid() => Assert.Equal(StateStatus.InvalidInput, Eval(StatePlugin.Seen, state: new("v1", true, [new("s1", "o1", null, false, "title", "synthetic", Clock), new("s1", "o1", null, false, "url", "fixture-url", Clock)])).Status);
        [Fact] public void NullSeenTimestampCannotInventAReason() => Assert.Equal(StateStatus.Unsupported, Eval(StatePlugin.Seen, state: new("v1", true, [new("s1", "o1", null, false, "title", "synthetic")])).Status);
        [Fact]
        public void CancellationAndBoundsReturnNoPartialDecisions()
        {
            foreach (var r in new[] { Eval(StatePlugin.Seen, token: new(true)), Eval(StatePlugin.Seen, limits: new(MaxEntries: 0)), Eval(StatePlugin.Seen, limits: new(MaxWork: 1)) })
            { Assert.Contains(r.Status, new[] { StateStatus.Cancelled, StateStatus.LimitExceeded }); Assert.Empty(r.Decisions); Assert.Empty(r.Intents); }
        }
        [Fact]
        public void LearningIsProposedAndNeverApplied()
        {
            var snapshot = new SyntheticState("v1", true); var rules = Rules(",\"seen\":{},\"propose_learning\":true");
            var first = Eval(StatePlugin.LearnSeen, rules, snapshot); var second = Eval(StatePlugin.LearnSeen, rules, snapshot);
            var intent = Assert.Single(first.Intents); Assert.Equal(IntentDisposition.Proposed, intent.Disposition); Assert.Equal(IntentPrecondition.AcceptedAtLearnSnapshot, intent.Precondition);
            Assert.Equal("v1", intent.SnapshotVersion); Assert.Empty(snapshot.Seen); Assert.Equal(JsonSerializer.Serialize(StatefulProbe.View(first)), JsonSerializer.Serialize(StatefulProbe.View(second)));
        }
        [Fact]
        public void FailureRequiresExplicitObservationAndNeverRetries()
        {
            var rules = Rules(",\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":60,\"exponential_backoff\":true}"); var snapshot = new SyntheticState("v1", true);
            Assert.Empty(Eval(StatePlugin.RetryFailed, rules, snapshot).Intents);
            var observed = Eval(StatePlugin.ObserveFailure, rules, snapshot); Assert.Equal(new[] { IntentKind.UpsertFailure, IntentKind.AddBacklog, IntentKind.RequestTaskRerun }, observed.Intents.Select(i => i.Kind));
            Assert.Equal(Clock.AddSeconds(60), observed.Intents[0].RetryAt); Assert.Empty(snapshot.Failures);
        }
        [Fact]
        public void IntentLimitDiscardsPartialProposals()
        { var r = Eval(StatePlugin.ObserveFailure, Rules(",\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":1,\"exponential_backoff\":false}"), limits: new(MaxIntents: 1)); Assert.Equal(StateStatus.LimitExceeded, r.Status); Assert.Empty(r.Intents); Assert.Empty(r.Decisions); }
        [Fact]
        public void SnapshotsCopyTheirInputs()
        { var rows = new List<SeenRecord>(); var state = new SyntheticState("v1", true, rows); rows.Add(new("s1", "o1", null, false, "title", "synthetic", Clock)); Assert.Empty(state.Seen); var fields = new Dictionary<string, StateAtom> { { "title", StateAtom.From("before") } }; var entry = new StateEntry("e", fields); fields["title"] = StateAtom.From("after"); Assert.Equal("before", entry.Fields["title"].Text); }
        [Fact]
        public async Task ConcurrentCallsHaveNoSharedState()
        { var snapshot = new SyntheticState("v1", true); var rules = Rules(",\"seen\":{},\"propose_learning\":true"); var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => JsonSerializer.Serialize(StatefulProbe.View(Eval(StatePlugin.LearnSeen, rules, snapshot)))))); Assert.Single(results.Distinct()); Assert.Empty(snapshot.Seen); }
        [Fact]
        public void DiagnosticsDoNotContainEntryValues()
        { var r = Eval(StatePlugin.LearnSeen, Rules(",\"seen\":{},\"propose_learning\":true")); Assert.DoesNotContain("synthetic", r.ToString()); Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(r.Trace)); Assert.DoesNotContain("fixture-url", r.Intents[0].ToString()); }
        private static PipelineResult Pipeline(StatefulContext context, EntryState state = EntryState.Accepted)
        {
            var rss = OfflineRssParser.Parse(Encoding.UTF8.GetBytes("<rss version=\"2.0\"><channel><item><title>synthetic</title><link>fixture-url</link></item></channel></rss>"));
            return OfflineTaskPipeline.Run([new("feed", Entries: [new("entry", rss.Entries.Single(), state)])], OfflinePipelineTests.Rules(), new(2026, 10, 24), stateful: context);
        }
        [Fact]
        public void PipelineLearningIsNonfinalAndOrdered()
        { var result = Pipeline(new(Rules(",\"seen\":{},\"propose_learning\":true"), new("v1", true), Clock)); Assert.Equal(PipelineStatus.Completed, result.Status); Assert.False(result.Entries.Single().IsFinal); Assert.Single(result.Stateful!.Proposals); Assert.Equal(new[] { StatePlugin.Validate, StatePlugin.Seen, StatePlugin.LearnSeen }, result.Stateful.Batches.Select(b => b.Plugin)); }
        [Fact]
        public void PipelineMissingStateFailsClosed()
        { var result = Pipeline(new(Rules(",\"seen\":{}"), new("v1", false), Clock)); Assert.Equal(PipelineStatus.UnevaluableState, result.Status); Assert.Empty(result.Entries); Assert.Empty(result.Stateful!.Proposals); }
        [Fact]
        public void PipelineFailureObservationOnlyProposesRerun()
        { var result = Pipeline(new(Rules(",\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":60,\"exponential_backoff\":true}"), new("v1", true), Clock, ["entry-1"])); Assert.Equal(PipelineStatus.RerunRequired, result.Status); Assert.Equal(EntryState.Failed, result.Entries.Single().State); Assert.Equal(3, result.Stateful!.Proposals.Count); Assert.Equal(new[] { 1, 2, 3 }, result.Stateful.Proposals.Select(p => p.Sequence)); }
        [Fact]
        public void PipelineClockMismatchCannotInventToday()
        { var result = Pipeline(new(Rules(), new("v1", true), Clock.AddDays(1))); Assert.Empty(result.Entries); Assert.NotEqual(PipelineStatus.Completed, result.Status); }
        [Theory]
        [InlineData("seen-first", StatePlugin.Seen)]
        [InlineData("retry-first", StatePlugin.RetryFailed)]
        public void PipelineExplicitTieOrderControlsFirstRejection(string order, StatePlugin first)
        {
            var compiled = StateRuleCompiler.Compile("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"" + order + "\",\"seen\":{},\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":1,\"exponential_backoff\":false}}").Rules!;
            var result = Pipeline(new(compiled, new("v1", true, [new("s1", "o1", null, false, "title", "synthetic", Clock)], [new("f1", "synthetic", "fixture-url", 4, null)]), Clock));
            Assert.Equal(EntryState.Rejected, result.Entries.Single().State); Assert.Equal(first, result.Stateful!.Batches[1].Plugin);
            Assert.Equal(StateReason.None, result.Stateful.Batches[2].Result.Decisions.Single().Reason);
        }
        [Fact]
        public void PipelineDoesNotLearnAFailedEntry()
        { var result = Pipeline(new(Rules(",\"seen\":{},\"propose_learning\":true"), new("v1", true), Clock, ["entry-1"])); Assert.Equal(EntryState.Failed, result.Entries.Single().State); Assert.Empty(result.Stateful!.Proposals); }
        [Fact]
        public void PipelineUnknownFailureIdentifierFailsClosed()
        { var result = Pipeline(new(Rules(), new("v1", true), Clock, ["not-an-entry"])); Assert.Equal(PipelineStatus.InvalidInput, result.Status); Assert.Empty(result.Entries); Assert.Empty(result.Stateful!.Proposals); }
        [Theory]
        [InlineData(-1, 1)]
        [InlineData(1, 0)]
        [InlineData(4097, 1)]
        public void InvalidLimitsCannotExpandCapabilities(int records, int work) => Assert.Equal(StateStatus.InvalidInput, Eval(StatePlugin.Seen, limits: new(MaxRecords: records, MaxWork: work)).Status);
        [Fact]
        public void TraceLimitDiscardsDecisions()
        {
            var entries = new[] { Entry(EntryState.Accepted), new StateEntry("entry-2", Entry().Fields, EntryState.Accepted) };
            var r = SyntheticStateEvaluator.Evaluate(StatePlugin.Seen, Rules(",\"seen\":{}"), new("v1", true, [new("s1", "o1", null, false, "title", "synthetic", Clock)]), entries, Clock, new(MaxTrace: 1));
            Assert.Equal(StateStatus.LimitExceeded, r.Status); Assert.Single(r.Trace); Assert.Empty(r.Decisions);
        }
        [Fact]
        public void OversizedSnapshotCopyStopsAtHardLimit()
        { int read = 0; IEnumerable<SeenRecord> Rows() { while (true) { read++; yield return new("s" + read, "o1", null, false, "title", "value", Clock); } } var snapshot = new SyntheticState("v1", true, Rows()); Assert.Equal(4097, read); Assert.Equal(StateStatus.LimitExceeded, Eval(StatePlugin.Seen, state: snapshot).Status); }
        [Fact]
        public void TimestampPrecisionIsExplicit()
        { var r = SyntheticStateEvaluator.Evaluate(StatePlugin.Seen, Rules(",\"seen\":{}"), new("v1", true), [Entry()], Clock.AddTicks(1)); Assert.Equal(StateStatus.Unsupported, r.Status); }
        [Fact] public void DuplicateJsonPropertiesAreRejected() => Assert.Null(StateRuleCompiler.Compile("{\"profile\":\"synthetic-state-v1\",\"task\":\"fixture\",\"early_order\":\"seen-first\",\"seen\":{},\"seen\":null}").Rules);
        [Fact]
        public void RepeatedFailureCallbacksCannotAssumeSessionWriteVisibility()
        {
            var entries = new[] { Entry(), new StateEntry("entry-2", Entry().Fields) };
            var r = SyntheticStateEvaluator.Evaluate(StatePlugin.ObserveFailure, Rules(",\"retry_failed\":{\"max_retries\":3,\"retry_seconds\":1,\"exponential_backoff\":true}"), new("v1", true), entries, Clock);
            Assert.Equal(StateStatus.AmbiguousState, r.Status); Assert.Empty(r.Intents); Assert.Empty(r.Decisions);
        }
        [Theory]
        [InlineData("Show.S01E01.720p")]
        [InlineData("Show.S01.720p")]
        public void EpisodeAndSeasonHistoryAreNotApproximated(string title)
        {
            var parsed = StatefulProbe.Parse(title, "Show"); Assert.NotNull(parsed);
            var e = new StateEntry("entry-1", Entry().Fields, seriesKey: "show", parsed: parsed, quality: StatefulProbe.Quality("720p"));
            var r = SyntheticStateEvaluator.Evaluate(StatePlugin.SeriesDate, Rules(",\"series_date\":{\"series_key\":\"show\"}"), new("v1", true), [e], Clock);
            Assert.Equal(StateStatus.Unsupported, r.Status); Assert.Empty(r.Decisions);
        }
    }
}
