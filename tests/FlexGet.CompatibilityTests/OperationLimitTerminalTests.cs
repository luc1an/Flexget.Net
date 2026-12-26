using System.Reflection;
using System.Text;
using FlexGet.Core.Execution;
using FlexGet.DecisionPreview;
using FlexGet.OfflinePipeline;
using FlexGet.Quality;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.TemplateCompiler;
using Xunit;

namespace FlexGet.CompatibilityTests;

public sealed class OperationLimitTerminalTests
{
    private static readonly DateTimeOffset Clock = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 10, 26);
    private const string Xml = "<rss version='2.0'><channel><item><title>SeriesA S01E01 720p</title><link>https://example.invalid/1</link><imdb_id>tt1234567</imdb_id></item><item><title>SeriesA S01E02 1080p</title><link>https://example.invalid/2</link><imdb_id>tt1234567</imdb_id></item></channel></rss>";

    private static CompiledPipeline Plan(bool rules, bool watchlist = false)
    {
        var plan = (CompiledPipeline)Activator.CreateInstance(typeof(CompiledPipeline), BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object?[] { false, Array.Empty<QualityRequirements>(), rules ? null : "SeriesA", new SeriesParseOptions(), null,
                Array.Empty<CompilationEvent>(), "test", null, rules ? new[] {
                    new CompiledSeriesRule("SeriesA", new(), null), new CompiledSeriesRule("SeriesA", new(), null) } : null, false }, null)!;
        return watchlist ? WithWatchlist(plan) : plan;
    }

    private static CompiledPipeline WithWatchlist(CompiledPipeline plan)
    {
        // Init properties are immutable in production; reflection only constructs this test plan.
        typeof(CompiledPipeline).GetProperty(nameof(CompiledPipeline.ImdbWatchlistIds))!.SetValue(plan, new HashSet<string> { "tt1234567" });
        typeof(CompiledPipeline).GetProperty(nameof(CompiledPipeline.WatchlistAction))!.SetValue(plan, "accept");
        return plan;
    }

    private static PipelineFeed Feed(EntryState initial, bool immortal)
    {
        var rss = OfflineRssParser.Parse(Encoding.UTF8.GetBytes(Xml), new(OtherFields: [new("imdb_id", "imdb_id")]));
        Assert.Equal(RssStatus.Success, rss.Status);
        return new("feed", Entries: rss.Entries.Select((e, i) => new PipelineSeed("E" + (i + 1), e,
            i == 0 ? initial : EntryState.Accepted, immortal)).ToArray());
    }

    [Theory]
    [InlineData(false, false, EntryState.Undecided)]
    [InlineData(false, true, EntryState.Undecided)]
    [InlineData(false, false, EntryState.Accepted)]
    [InlineData(false, true, EntryState.Accepted)]
    [InlineData(true, false, EntryState.Undecided)]
    [InlineData(true, true, EntryState.Undecided)]
    [InlineData(true, false, EntryState.Accepted)]
    [InlineData(true, true, EntryState.Accepted)]
    public void TimeoutIsTerminalAcrossRulesAndWatchlist(bool rules, bool immortal, EntryState initial)
    {
        var calls = new List<int>();
        var result = OfflineTaskPipeline.Run([Feed(initial, immortal)], Plan(rules, true), Date,
            candidateParser: (ordinal, title, name, options, limits, token) => {
                calls.Add(ordinal);
                return ordinal == 1 && calls.Count(i => i == 1) == 1 ? new(SeriesParseStatus.OperationLimit, null) : OfflineSeriesParser.Parse(title, name, options, limits, token);
            });
        Assert.Equal(PipelineStatus.Completed, result.Status);
        var failed = result.Entries[0];
        Assert.Equal(EntryState.Rejected, failed.State);
        Assert.Equal(SeriesParseStatus.OperationLimit, failed.Series!.Status);
        Assert.Equal(PipelineReason.SeriesTimeout, failed.Reason);
        Assert.Equal(EntryState.Accepted, result.Entries[1].State);
        Assert.Equal(SeriesParseStatus.Success, result.Entries[1].Series!.Status);
        Assert.Equal(1, calls.Count(i => i == 1));
        var transition = Assert.Single(result.Trace, e => e.Entry == 1 && e.Kind == PipelineEventKind.DecisionChanged);
        Assert.Equal(initial, transition.Before);
        Assert.Equal(EntryState.Rejected, transition.After);
        Assert.Equal(PipelineReason.SeriesTimeout, transition.Reason);
        Assert.Single(result.Trace, e => e.Entry == 1 && e.Kind == PipelineEventKind.SeriesUnmatched);
        Assert.DoesNotContain(result.Trace, e => e.Entry == 1 && e.Reason == PipelineReason.ImdbWatchlistMatch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewEmitsSeriesTimeoutDiagnostic(bool rules)
    {
        var yaml = rules ? "tasks: {task: {series: [SeriesA]}}" : "tasks: {task: {series: [{SeriesA: {parse_only: true}}]}}";
        var request = new DecisionPreviewRequest("T1", new(entries: [new CapturedEntry("SeriesA S01E01", "https://example.invalid/1", initialDecision: EntryState.Accepted, immortal: true)]), null, Clock,
            preferBestSeriesRelease: rules) { Parser = (_, _, _, _, _) => new(SeriesParseStatus.OperationLimit, null) };
        var report = DecisionPreviewEngine.Preview(yaml, request);
        var entry = Assert.Single(report.Entries);
        Assert.Equal(PreviewStatus.Partial, report.Status);
        Assert.Equal(PreviewDecision.Blocked, entry.Decision);
        Assert.Equal(PreviewDecision.Rejected, entry.ObservedDecision);
        Assert.Contains(entry.Blockers, b => b.Code == "series-timeout" && b.BlocksDecision);
        var evidence = Assert.Single(entry.Provenance, e => e.Plugin == "series" && e.Phase == "Metainfo");
        Assert.Equal("series-timeout", evidence.Code);
        Assert.Equal(PreviewDecision.Accepted, evidence.Before);
        Assert.Equal(PreviewDecision.Rejected, evidence.After);
        Assert.DoesNotContain(entry.Provenance, e => e.Plugin == "series" && e.Phase == "Filter" && e.Evaluated);
    }

    [Fact]
    public void GlobalLimitsAndCancellationStillStopTheTask()
    {
        var calls = 0;
        SeriesCandidateParser parser = (_, _, _, _, _, _) => { calls++; return new(SeriesParseStatus.OperationLimit, null); };
        Assert.Equal(PipelineStatus.LimitExceeded, OfflineTaskPipeline.Run([Feed(EntryState.Accepted, false)], Plan(false), Date,
            new(MaxOperations: 1), candidateParser: parser).Status);
        Assert.Equal(PipelineStatus.Cancelled, OfflineTaskPipeline.Run([Feed(EntryState.Accepted, false)], Plan(false), Date,
            cancellation: new CancellationToken(true), candidateParser: parser).Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ReleaseTitleWordsDoNotCreateSyntheticTimeouts()
    {
        var report = DecisionPreviewEngine.Preview("tasks: {task: {seen: false, retry_failed: false, series: [{TIMEOUT: {parse_only: true}}]}}",
            new("T1", new(entries: [new CapturedEntry("TIMEOUT S01E01", "https://example.invalid/1")]), null, Clock, "seen-first"));
        Assert.Single(report.Entries);
        Assert.DoesNotContain(report.Entries[0].Provenance, e => e.Code == "series-timeout");
        Assert.Empty(report.Entries[0].Blockers);
    }
}
