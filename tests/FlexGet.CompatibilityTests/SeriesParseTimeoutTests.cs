using System;
using System.Collections.Generic;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.Quality;
using FlexGet.TemplateCompiler;
using System.Reflection;
using Xunit;

namespace FlexGet.CompatibilityTests;

public class SeriesParseTimeoutTests
{
    [Fact]
    public void OperationLimitIsIsolatedPerCandidate()
    {
        int calls = 0;
        Func<string?, string?, SeriesParseOptions?, SeriesParseLimits?, CancellationToken, SeriesParseResult> mockParser = (title, configured, opts, lim, ct) =>
            ++calls == 1 ? new(SeriesParseStatus.OperationLimit, null) : OfflineSeriesParser.Parse(title, configured, opts, lim, ct);
        try
        {
            // Build a simple RSS feed with two items.
            string rssXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?> <rss version=\"2.0\"><channel><item><title>ValidSeries S01E02</title><link>http://example.com/force</link></item><item><title>ValidSeries S01E01</title><link>http://example.com/valid</link></item></channel></rss>";
            var rssOptions = new RssOptions();
            var parsed = OfflineRssParser.Parse(System.Text.Encoding.UTF8.GetBytes(rssXml), rssOptions,
                new RssLimits(), CancellationToken.None);
            Assert.Equal(RssStatus.Success, parsed.Status);
            var seeds = new List<PipelineSeed>();
            int ordinal = 1;
            foreach (var entry in parsed.Entries)
            {
                seeds.Add(new PipelineSeed($"E{ordinal}", entry));
                ordinal++;
            }
            var feed = new PipelineFeed("feed", Entries: seeds.ToArray());

            // Build a compiled pipeline with a series name that matches the second entry.
            var compiledPipeline = (CompiledPipeline)Activator.CreateInstance(
                typeof(CompiledPipeline),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new object?[]
                {
                    false, // metadataQuality
                    Array.Empty<QualityRequirements>(),
                    "ValidSeries", // seriesName
                    new SeriesParseOptions(),
                    null, // content
                    Array.Empty<CompilationEvent>(),
                    "digest",
                    null, // episodeAcceptance
                    null, // seriesRules
                    false // preferBestSeriesRelease
                },
                null)!;

            var limits = new PipelineLimits(); // default limits

            var result = OfflineTaskPipeline.Run(
                new[] { feed },
                compiledPipeline,
                DateOnly.FromDateTime(DateTime.UtcNow),
                limits,
                CancellationToken.None,
                null,
                mockParser);

            Assert.Equal(PipelineStatus.Completed, result.Status);
            Assert.Equal(2, result.Entries.Count);

            var entry1 = result.Entries[0];
            var entry2 = result.Entries[1];

            // First entry should have OperationLimit status and be unmatched.
            Assert.NotNull(entry1.Series);
            Assert.Equal(SeriesParseStatus.OperationLimit, entry1.Series.Status);
            // It should not be accepted.
            Assert.NotEqual(EntryState.Accepted, entry1.State);

            // Second entry should parse successfully and be matched.
            Assert.NotNull(entry2.Series);
            Assert.Equal(SeriesParseStatus.Success, entry2.Series.Status);
            // Assuming quality and rules allow acceptance, state may be Undecided or Accepted based on pipeline defaults.
            // At minimum it should not be rejected due to the first entry's timeout.
            Assert.NotEqual(EntryState.Rejected, entry2.State);
        }
        finally
        {
            // Reset the test seam.
        }
    }
}
