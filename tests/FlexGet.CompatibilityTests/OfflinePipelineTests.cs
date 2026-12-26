using System.Security;
using System.Text;
using System.Text.Json;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Rss;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class OfflinePipelineTests
    {
        public static IEnumerable<object[]> Cases()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "pipeline-cases.json")));
            return doc.RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()!, c.Clone() }).ToArray();
        }
        [Theory, MemberData(nameof(Cases))]
        public void SharedSelectedMethodCorpus(string id, JsonElement fixture)
            => Assert.True(JsonElement.DeepEquals(fixture.GetProperty("expected"), JsonSerializer.SerializeToElement(PipelineProbe.Evaluate(fixture))), id);

        public static CompiledPipeline Rules(string json = "{}") => Compile("{\"profile\":\"offline-pipeline-v1\"," + json.Trim()[1..^1] + "}").Configuration!;
        private static PipelineCompilation Compile(string json) => OfflineRuleCompiler.Compile("tasks:\n  fixture:\n    fixture_data: " + json, "fixture");
        private static RssEntry Metadata(string title = "Show.S01E01.720p", string? quality = null)
        {
            string xml = "<rss version=\"2.0\"><channel><item><title>" + SecurityElement.Escape(title) + "</title><link>https://fixture.invalid/entry</link>" +
                (quality is null ? "" : "<quality>" + SecurityElement.Escape(quality) + "</quality>") + "</item></channel></rss>";
            return OfflineRssParser.Parse(Encoding.UTF8.GetBytes(xml), quality is null ? null : new(OtherFields: [new("quality", "quality")])).Entries.Single();
        }
        private static PipelineResult Run(CompiledPipeline rules, PipelineSeed? seed = null, PipelineLimits? limits = null)
            => OfflineTaskPipeline.Run([new("feed", Entries: [seed ?? new("entry", Metadata())])], rules, new(2026, 10, 24), limits);

        [Theory]
        [InlineData("{\"profile\":\"wrong\"}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"seen\":true}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"transmission\":{}}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"quality\":[]}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"quality\":[\"=720p\"]}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"content\":{\"regexp_mode\":true}}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"content\":{\"require_mainfile\":true}}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"content\":{\"require\":[\"[abc]\"]}}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"content\":{\"require\":[]}}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"content\":{\"require\":{\"from\":[]}}}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"series\":[{\"name\":\"Show\",\"parse_only\":false}]}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"series\":[{\"name\":\"Show\",\"parse_only\":true,\"history\":true}]}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"series\":[{\"name\":\"Show\",\"parse_only\":true,\"allow_seasonless\":false}]}")]
        [InlineData("{\"profile\":\"offline-pipeline-v1\",\"series\":[{\"name\":\"A\",\"parse_only\":true},{\"name\":\"B\",\"parse_only\":true}]}")]
        public void UnsupportedRulesFailClosed(string json)
        { var result = Compile(json); Assert.Equal(PipelineStatus.InvalidConfiguration, result.Status); Assert.Null(result.Configuration); }

        [Fact]
        public void RuntimeYamlAndOtherFixtureKeysRemainUnsupported()
        {
            Assert.Null(OfflineRuleCompiler.Compile("tasks: {fixture: {rss: 'https://fixture.invalid'}}", "fixture").Configuration);
            Assert.Null(OfflineRuleCompiler.Compile("tasks: {fixture: {fixture_flag: true, fixture_data: {profile: offline-pipeline-v1}}}", "fixture").Configuration);
        }
        [Fact]
        public void SeriesMatchingAndQualityPassNeverAcceptEntries()
        {
            var result = Run(Rules("{\"series\":[{\"name\":\"Show\",\"parse_only\":true}],\"quality\":[\"720p\"]}"));
            var value = Assert.Single(result.Entries);
            Assert.Equal(EntryState.Undecided, value.State); Assert.Equal("Show", value.Series!.Value!.Name);
        }
        [Fact]
        public void QualityConflictsPreserveBothInputsAndUseUpstreamSeriesOverride()
        {
            var result = Run(Rules("{\"series\":[{\"name\":\"Show 720p\",\"parse_only\":true}],\"quality\":[\"720p\"]}"), new("entry", Metadata("Show.720p.S01E01", "1080p"), EntryState.Accepted));
            var value = Assert.Single(result.Entries);
            Assert.Equal("1080p", value.ExplicitQuality); Assert.Equal("1080p", value.DetectedQuality!.Name);
            Assert.Equal("unknown", value.EffectiveQuality!.Name); Assert.Equal(QualityOrigin.SeriesParser, value.QualityOrigin);
            Assert.Equal(EntryState.Rejected, value.State); Assert.Contains(result.Trace, e => e.Kind == PipelineEventKind.QualityConflict);
        }
        [Fact]
        public void PendingMissingAndUnknownQualityAreDifferent()
        {
            var pending = Assert.Single(Run(Rules()).Entries);
            Assert.Equal(QualityOrigin.PendingTitle, pending.QualityOrigin); Assert.Null(pending.EffectiveQuality);
            var missing = Assert.Single(Run(Rules("{\"metainfo_quality\":false,\"quality\":[\"any\"]}")).Entries);
            Assert.Equal(PipelineReason.QualityMissing, missing.Reason);
            var unknown = Assert.Single(Run(Rules("{\"quality\":[\"any\"]}"), new("entry", Metadata("Unknown"))).Entries);
            Assert.Equal("unknown", unknown.EffectiveQuality!.Name); Assert.Equal(EntryState.Undecided, unknown.State);
        }
        [Fact]
        public void ContentOnlyVisitsAcceptedAndRequestsDeferredReruns()
        {
            var rule = Rules("{\"content\":{\"strict\":true}}");
            Assert.Equal(PipelineStatus.Completed, Run(rule).Status);
            var result = Run(rule, new("entry", Metadata(), EntryState.Accepted));
            Assert.Equal(PipelineStatus.RerunRequired, result.Status); Assert.False(result.Entries[0].IsFinal);
            Assert.Equal(new[] { DeferredKind.RememberRejection, DeferredKind.TaskRerun }, result.Deferred.Select(d => d.Kind));
            var immortal = Run(rule, new("entry", Metadata(), EntryState.Accepted, true));
            Assert.Equal(EntryState.Accepted, immortal.Entries[0].State);
            Assert.Equal(DeferredKind.TaskRerun, Assert.Single(immortal.Deferred).Kind);
        }
        [Fact]
        public void UnsupportedParsingAndContentAreNotGuessed()
        {
            // Text only this candidate carries: it is withheld, and nothing else is.
            var unsupported = OfflineTaskPipeline.Run([new("feed", Entries: [new("entry", Metadata("Show.😀")), new("other", Metadata("Show.720p.HDTV"))])], Rules("{\"quality\":[\"any\"]}"), new(2026, 10, 24));
            Assert.Equal(PipelineStatus.Completed, unsupported.Status);
            Assert.Equal(PipelineReason.QualityUnidentified, unsupported.Entries[0].Reason);
            Assert.Equal(EntryState.Rejected, unsupported.Entries[0].State);
            Assert.NotEqual(EntryState.Rejected, unsupported.Entries[1].State);
            // A file name that is no text at all.
            var files = Run(Rules("{\"content\":{}}"), new("entry", Metadata(), EntryState.Accepted, ContentFiles: ["\ud800.mkv"]));
            Assert.Equal(PipelineStatus.Unsupported, files.Status); Assert.Empty(files.Entries);
        }
        [Fact]
        public void CancellationAndLimitsNeverReturnPartialEntries()
        {
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var result = OfflineTaskPipeline.Run([new("feed", Entries: [new("entry", Metadata())])], Rules(), new(2026, 10, 24), cancellation: cancellation.Token);
            Assert.Equal(PipelineStatus.Cancelled, result.Status); Assert.Empty(result.Entries);
            foreach (var limits in new[] { new PipelineLimits(MaxTrace: 1), new PipelineLimits(MaxOperations: 1), new PipelineLimits(MaxTextLength: 1) })
            { var limited = Run(Rules(), limits: limits); Assert.Equal(PipelineStatus.LimitExceeded, limited.Status); Assert.Empty(limited.Entries); Assert.True(limited.Trace.Count <= limits.MaxTrace); }
            Assert.Equal(PipelineStatus.Cancelled, OfflineRuleCompiler.Compile("tasks: {}", "fixture", cancellation.Token).Status);
        }
        [Theory]
        [InlineData(0)]
        [InlineData(33)]
        public void InvalidLimitsAreSafe(int feeds)
            => Assert.Equal(PipelineStatus.InvalidInput, Run(Rules(), limits: new(MaxFeeds: feeds)).Status);
        [Fact]
        public void IdentityIsOpaqueAndUniqueInsteadOfTitleDerived()
        {
            var same = Metadata(); var result = OfflineTaskPipeline.Run([new("feed", Entries: [new("a", same), new("b", same)])], Rules(), new(2026, 10, 24));
            Assert.Equal(2, result.Entries.Count); Assert.NotEqual(result.Entries[0].Id, result.Entries[1].Id);
            var duplicate = OfflineTaskPipeline.Run([new("feed", Entries: [new("a", same), new("a", same)])], Rules(), new(2026, 10, 24));
            Assert.Equal(PipelineStatus.InvalidInput, duplicate.Status); Assert.Empty(duplicate.Entries);
        }
        [Fact]
        public void ResultsAndCompiledDataAreImmutable()
        {
            var rules = Rules("{\"quality\":[\"720p\"],\"content\":{\"require\":[\"*.mkv\"]}}");
            var files = new[] { "file.mkv" }; var result = Run(rules, new("entry", Metadata(), EntryState.Accepted, ContentFiles: files)); files[0] = "changed";
            Assert.Equal("file.mkv", result.Entries[0].ContentFiles![0]);
            Assert.Throws<NotSupportedException>(() => ((IList<OfflineEntry>)result.Entries).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<string>)rules.Content!.Require).Clear());
        }
        [Fact]
        public async Task ParallelCallsAreDeterministicAndDoNotShareDecisions()
        {
            var config = Rules("{\"quality\":[\"720p\"]}"); var seed = new PipelineSeed("entry", Metadata());
            string expected = JsonSerializer.Serialize(PipelineProbe.View(Run(config, seed)));
            await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => Assert.Equal(expected, JsonSerializer.Serialize(PipelineProbe.View(Run(config, seed)))))));
        }
        [Fact]
        public void TracesAndDiagnosticsDoNotContainCallerData()
        {
            const string secret = "private_sentinel";
            var result = Run(Rules("{\"quality\":[\"1080p\"]}"), new(secret, Metadata(secret + ".720p"), EntryState.Accepted));
            Assert.DoesNotContain(secret, JsonSerializer.Serialize(result.Trace)); Assert.DoesNotContain(secret, result.ToString());
            Assert.Equal("OfflineEntry", result.Entries[0].ToString());
        }
        [Fact]
        public void PipelineDoesNotReferenceProductionOrSimulatorExecution()
        {
            var references = typeof(OfflineTaskPipeline).Assembly.GetReferencedAssemblies().Select(a => a.Name);
            Assert.DoesNotContain(references, n => n is "FlexGet.Api" or "FlexGet.Worker" or "FlexGet.Persistence" or "FlexGet.Simulation");
        }
        [Fact]
        public void ExternalXmlEntitiesAreRejectedWithoutPartialResults()
        {
            var bytes = Encoding.UTF8.GetBytes("<!DOCTYPE rss [<!ENTITY x SYSTEM 'https://fixture.invalid/private_sentinel'>]><rss version='2.0'><channel><item><title>&x;</title><link>https://fixture.invalid</link></item></channel></rss>");
            var result = OfflineTaskPipeline.Run([new("feed", bytes)], Rules(), new(2026, 10, 24));
            Assert.Equal(PipelineStatus.Unsupported, result.Status); Assert.Empty(result.Entries);
            Assert.DoesNotContain("private_sentinel", JsonSerializer.Serialize(result.Trace));
        }
    }
}
