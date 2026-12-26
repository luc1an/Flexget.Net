using System.Reflection;
using System.Text;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Quality;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.TemplateCompiler;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>
    /// The offline pipeline must not let one unidentifiable candidate end the run. A title the
    /// parser refuses is scoped to that candidate: it is rejected, it is never accepted, and
    /// every other candidate is still evaluated. A configuration the parser refuses is not a
    /// candidate problem and still stops the run.
    /// </summary>
    public sealed class UnidentifiedCandidateTests
    {
        private const string NonAsciiTitle =
            "Los.encantos.del.sinverg" + "ñ" + "enza.S01.1080p.AMZN.WEB-DL.DD+2.0.H.264-playWEB";
        private static readonly DateOnly Date = new(2026, 10, 24);

        private static CompiledPipeline Plan(bool rules)
        {
            var plan = (CompiledPipeline)Activator.CreateInstance(typeof(CompiledPipeline), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object?[] { false, Array.Empty<QualityRequirements>(), rules ? null : "Show", new SeriesParseOptions(), null,
                    Array.Empty<CompilationEvent>(), "test", null, rules ? new[] {
                        new CompiledSeriesRule("Show", new(), null), new CompiledSeriesRule("Show", new(), null) } : null, false }, null)!;
            return plan;
        }

        private static RssEntry Metadata(string title)
        {
            string xml = "<rss version=\"2.0\"><channel><item><title>" + title + "</title><link>https://fixture.invalid/entry</link></item></channel></rss>";
            return OfflineRssParser.Parse(Encoding.UTF8.GetBytes(xml)).Entries.Single();
        }

        private static PipelineFeed Feed(params string[] titles) =>
            new("feed", Entries: titles.Select((t, i) => new PipelineSeed("E" + (i + 1), Metadata(t), EntryState.Accepted)).ToArray());

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnUnidentifiableCandidateIsRejectedWithoutEndingTheRun(bool rules)
        {
            var result = OfflineTaskPipeline.Run([Feed(NonAsciiTitle, "Show.S01E01.720p")], Plan(rules), Date);

            // The run completed: one bad title no longer invalidates the whole batch.
            Assert.Equal(PipelineStatus.Completed, result.Status);

            // The unidentifiable candidate is rejected and never accepted.
            var failed = result.Entries[0];
            Assert.Equal(EntryState.Rejected, failed.State);
            Assert.Equal(SeriesParseStatus.UnsupportedInput, failed.Series!.Status);
            Assert.Equal(PipelineReason.SeriesUnidentified, failed.Reason);

            // The other candidate is still evaluated: it was identified by the parser and
            // carries none of the unidentifiable candidate's outcome.
            Assert.Equal(2, result.Entries.Count);
            var evaluated = result.Entries[1];
            Assert.Equal(SeriesParseStatus.Success, evaluated.Series!.Status);
            Assert.NotEqual(PipelineReason.SeriesUnidentified, evaluated.Reason);
        }

        [Fact]
        public void AnUnidentifiableCandidateNeverBecomesAccepted()
        {
            var result = OfflineTaskPipeline.Run([Feed(NonAsciiTitle)], Plan(true), Date);
            Assert.Equal(PipelineStatus.Completed, result.Status);
            Assert.All(result.Entries, entry => Assert.NotEqual(EntryState.Accepted, entry.State));
        }

        [Fact]
        public void AnUnparseableConfigurationStillStopsTheRun()
        {
            // A configured series name that the parser refuses is a configuration problem:
            // it affects every candidate, so the run must still stop.
            var plan = (CompiledPipeline)Activator.CreateInstance(typeof(CompiledPipeline), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object?[] { false, Array.Empty<QualityRequirements>(), "Shów", new SeriesParseOptions(), null,
                    Array.Empty<CompilationEvent>(), "test", null, null, false }, null)!;
            var result = OfflineTaskPipeline.Run([Feed("Show.S01E01.720p")], plan, Date);
            Assert.Equal(PipelineStatus.Unsupported, result.Status);
            Assert.Empty(result.Entries);
        }

        [Fact]
        public void CancellationAndResourceLimitsStillStopTheRun()
        {
            Assert.Equal(PipelineStatus.Cancelled,
                OfflineTaskPipeline.Run([Feed("Show.S01E01.720p")], Plan(false), Date, cancellation: new CancellationToken(true)).Status);
            Assert.Equal(PipelineStatus.LimitExceeded,
                OfflineTaskPipeline.Run([Feed("Show.S01E01.720p")], Plan(false), Date, new(MaxOperations: 1)).Status);
        }
    }
}
