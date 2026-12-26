using System.Text;
using FlexGet.Rss;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>The budget of a task feed: what refuses the feed, and what only one item.</summary>
    public sealed class RssFeedBudgetTests
    {
        private static string Item(int i, string extra = "") =>
            $"<item><title>Show.S01E{i:000}.720p</title><link>https://fixture.invalid/{i}</link>{extra}</item>";
        private static string Feed(IEnumerable<string> items) =>
            "<rss version='2.0'><channel><title>Fixture</title>" + string.Concat(items) + "</channel></rss>";
        private static RssResult Parse(string xml, CancellationToken cancellation = default) =>
            OfflineRssParser.Parse(Encoding.UTF8.GetBytes(xml), new RssOptions(), RssLimits.Feed, cancellation);

        [Theory]
        [InlineData(100, RssStatus.Success)]
        [InlineData(101, RssStatus.Success)]
        [InlineData(250, RssStatus.Success)]
        [InlineData(500, RssStatus.Success)]
        [InlineData(501, RssStatus.LimitExceeded)]
        [InlineData(1000, RssStatus.LimitExceeded)]
        public void EveryItemIsReadOrTheFeedIsRefused(int items, RssStatus status)
        {
            var result = Parse(Feed(Enumerable.Range(1, items).Select(i => Item(i, "<description>" + new string('d', 600) + "</description>"))));

            Assert.Equal(status, result.Status);
            // Never a shortened list.
            Assert.Equal(status == RssStatus.Success ? items : 0, result.Entries.Count);
        }

        [Fact]
        public void ALongDescriptionIsKeptWholeAndALongerOneLeftOutWhole()
        {
            var kept = new string('a', RssLimits.Feed.MaxDescriptiveLength);
            var over = new string('b', RssLimits.Feed.MaxDescriptiveLength + 1);

            var result = Parse(Feed([Item(1, "<description>" + kept + "</description>"), Item(2, "<description>" + over + "</description>")]));

            Assert.Equal(RssStatus.Success, result.Status);
            Assert.Equal(kept, result.Entries[0].Fields["description"].Text);
            Assert.All(result.Entries, entry => Assert.Null(entry.Defect));
            Assert.False(result.Entries[1].Fields.ContainsKey("description"));
        }

        /// <summary>Markup the sanitizer does not know, and a date it cannot read, decide nothing.</summary>
        [Theory]
        [InlineData("<description>&lt;a href='https://fixture.invalid/x'&gt;details&lt;/a&gt; &lt;img src='y'&gt;</description>")]
        [InlineData("<pubDate>Tue, 3 Jun 2026 08:00:00 EEST</pubDate>")]
        public void UnsupportedDescriptiveContentDoesNotWithholdTheItem(string extra)
        {
            var result = Parse(Feed([Item(1, extra), Item(2)]));

            Assert.Equal(RssStatus.Success, result.Status);
            Assert.All(result.Entries, entry => Assert.Null(entry.Defect));
        }

        [Theory]
        [InlineData("<item><link>https://fixture.invalid/x</link></item>", "entry-title-missing")]
        [InlineData("<item><title>Show.S01E01</title></item>", "entry-url-missing")]
        [InlineData("<item><title>LONG</title><link>https://fixture.invalid/x</link></item>", "entry-field-too-long")]
        [InlineData("<item><title>Show.S01E01</title><link>https://fixture.invalid/LONG</link></item>", "entry-field-too-long")]
        [InlineData("<item><title>Show.S01E01</title><link>https://fixture.invalid/x</link><guid>LONG</guid></item>", "entry-field-too-long")]
        [InlineData("<item><title>&lt;script&gt;Show&lt;/script&gt;</title><link>https://fixture.invalid/x</link></item>", "entry-metadata-unsupported")]
        [InlineData("<item><title>Show.S01E01</title><link>https://fixture.invalid/x</link><link>https://fixture.invalid/y</link></item>", "entry-metadata-unsupported")]
        public void AnUnusableItemKeepsItsPositionAndNothingElseMoves(string item, string defect)
        {
            var bad = item.Replace("LONG", new string('x', 1100), StringComparison.Ordinal);

            var result = Parse(Feed([Item(1), bad, Item(3), bad, Item(5)]));

            Assert.Equal(RssStatus.Success, result.Status);
            Assert.Equal([null, defect, null, defect, null], result.Entries.Select(entry => entry.Defect));
            Assert.Equal([1, 2, 3, 4, 5], result.Entries.Select(entry => entry.Id));
            Assert.Equal(["Show.S01E001.720p", "Show.S01E003.720p", "Show.S01E005.720p"],
                result.Entries.Where(entry => entry.Defect is null).Select(entry => entry.Title));
            // No title and no address is made up, and nothing long is cut.
            Assert.All(result.Entries.Where(entry => entry.Defect is not null), entry =>
            {
                Assert.Empty(entry.Url);
                Assert.True(entry.Title.Length <= 1024);
                Assert.DoesNotContain("xxxx", entry.Title);
            });
        }

        [Theory]
        [InlineData("<rss version='2.0'><channel><item><title>a</title>")]
        [InlineData("<!DOCTYPE rss SYSTEM 'http://127.0.0.1/x'><rss version='2.0'><channel/></rss>")]
        [InlineData("<html/>")]
        public void ADocumentThatCannotBeReadIsRefused(string xml)
        {
            var result = Parse(xml);

            Assert.NotEqual(RssStatus.Success, result.Status);
            Assert.Empty(result.Entries);
        }

        [Fact]
        public void TheDocumentBoundsHoldAndCancellationStops()
        {
            var big = Feed([Item(1, "<description>" + new string('d', RssLimits.FeedBytes) + "</description>")]);
            Assert.Equal(RssStatus.LimitExceeded, Parse(big).Status);
            var deep = Feed(["<item>" + string.Concat(Enumerable.Repeat("<a>", 80)) + string.Concat(Enumerable.Repeat("</a>", 80)) + "</item>"]);
            Assert.Equal(RssStatus.LimitExceeded, Parse(deep).Status);
            var nodes = Feed([Item(1, string.Concat(Enumerable.Repeat("<category/>", 60_000)))]);
            Assert.Equal(RssStatus.LimitExceeded, Parse(nodes).Status);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Equal(RssStatus.Cancelled, Parse(Feed([Item(1)]), cancelled.Token).Status);
        }

        /// <summary>The profile the offline tools use is unchanged.</summary>
        [Fact]
        public void WithoutIsolationOneItemStillRefusesTheFeed()
        {
            var result = OfflineRssParser.Parse(Encoding.UTF8.GetBytes(Feed([Item(1), Item(2, "<link>https://fixture.invalid/again</link>")])));

            Assert.Equal(RssStatus.Unsupported, result.Status);
        }
    }
}
