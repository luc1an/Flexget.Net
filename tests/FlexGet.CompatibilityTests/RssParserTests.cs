using System.Text;
using System.Text.Json;
using FlexGet.Rss;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class RssParserTests
    {
        public static IEnumerable<object[]> Corpus()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/rss-cases.json")));
            foreach (var item in document.RootElement.EnumerateArray()) yield return [item.GetProperty("id").GetString()!, item.Clone()];
        }

        [Theory]
        [MemberData(nameof(Corpus))]
        public void SharedSyntheticFeeds(string id, JsonElement fixture)
        {
            Assert.NotEmpty(id);
            var options = fixture.TryGetProperty("options", out var config) ? JsonSerializer.Deserialize<RssOptions>(config, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;
            var result = OfflineRssParser.Parse(Convert.FromBase64String(fixture.GetProperty("base64").GetString()!), options);
            Assert.Equal(fixture.GetProperty("status").GetString(), result.Status.ToString());
            if (result.Status != RssStatus.Success) Assert.Empty(result.Entries);
        }

        [Theory]
        [InlineData("0.91")]
        [InlineData("2.0")]
        public void RssChannelVersionsParseEquivalentTorrentEntries(string version)
        {
            var xml = $"<rss version='{version}'><channel><item>" +
                "<title>Example.Show.S03E04.1080p</title>" +
                "<link>https://fixture.invalid/download/123</link>" +
                "<description>Fixture description</description>" +
                "<pubDate>Sat, 24 Oct 2026 10:00:00 GMT</pubDate>" +
                "</item></channel></rss>";
            var result = Parse(xml);
            Assert.Equal(RssStatus.Success, result.Status);
            var entry = Assert.Single(result.Entries);
            Assert.Equal("Example.Show.S03E04.1080p", entry.Title);
            Assert.Equal("https://fixture.invalid/download/123", entry.Url);
            Assert.Equal("Fixture description", entry.Fields["description"].Text);
            Assert.Equal(DateTimeOffset.Parse("2026-10-24T10:00:00Z"), entry.Fields["rss_pubdate"].Timestamp);
        }

        [Theory]
        [InlineData("0.90")]
        [InlineData("0.92")]
        [InlineData("1.0")]
        public void UnverifiedRssVersionsRemainUnsupported(string version)
        {
            var result = Parse($"<rss version='{version}'><channel><item><title>Fixture</title><link>x</link></item></channel></rss>");
            Assert.Equal(RssStatus.Unsupported, result.Status);
            Assert.Equal(RssDiagnosticCode.UnsupportedFeed, Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void Rss091LiteralAmpersandInReleaseNameIsNotAnHtmlEntity()
        {
            var xml = "<rss version='0.91'><channel><item>" +
                "<title>Example.&amp;.Prophets.S01E01.1080p</title>" +
                "<link>https://fixture.invalid/download/1</link>" +
                "<description>Category: Fixture\\nSize: 1 GB</description>" +
                "</item></channel></rss>";
            var result = Parse(xml);
            Assert.Equal(RssStatus.Success, result.Status);
            Assert.Equal("Example.&.Prophets.S01E01.1080p", Assert.Single(result.Entries).Title);
        }

        [Fact]
        public void UnknownSemicolonTerminatedHtmlEntityRemainsUnsupported()
        {
            var xml = "<rss version='0.91'><channel><item>" +
                "<title>Example.&amp;DefinitelyNotAnEntity;</title>" +
                "<link>https://fixture.invalid/download/1</link>" +
                "</item></channel></rss>";
            var result = Parse(xml);
            Assert.Equal(RssStatus.Unsupported, result.Status);
            Assert.Equal(RssDiagnosticCode.UnsupportedHtml, Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void OriginalsAreCapturedBeforeCustomFieldOverrides()
        {
            var result = Parse(Feed("<title>Original</title><link>relative</link><new_title>Changed</new_title><new_url>new</new_url>"),
                new(OtherFields: [new("new_title", "title"), new("new_url", "url")]));
            var entry = Assert.Single(result.Entries);
            Assert.Equal("Changed", entry.Title); Assert.Equal("new", entry.Url);
            Assert.Equal("Original", entry.Fields["original_title"].Text);
            Assert.Equal("relative", entry.Fields["original_url"].Text);
        }

        [Fact]
        public void MultipleEnclosuresProduceOrderedEntriesWithTypedMetadata()
        {
            var result = Parse(Feed("<title>Item</title><enclosure url='a.torrent' length='3' type='application/x-bittorrent'/><enclosure url='b.torrent'/>"));
            Assert.Equal(["a.torrent", "b.torrent"], result.Entries.Select(e => e.Url));
            Assert.Equal(3, result.Entries[0].Fields["size"].Integer);
            Assert.Equal("b.torrent", result.Entries[1].Fields["filename"].Text);
        }

        [Fact]
        public void DuplicateItemsRemainAndNoQualitySeriesOrRuntimeFieldsAreInvented()
        {
            const string item = "<item><title>Fixture.S01E01.1080p</title><link>magnet:?xt=urn:btih:0123456789012345678901234567890123456789</link></item>";
            var result = Parse("<rss version='2.0'><channel>" + item + item + "</channel></rss>");
            Assert.Equal(2, result.Entries.Count);
            foreach (var entry in result.Entries)
            {
                Assert.DoesNotContain("quality", entry.Fields.Keys); Assert.DoesNotContain("series_name", entry.Fields.Keys);
                Assert.DoesNotContain("torrent_info_hash", entry.Fields.Keys); Assert.DoesNotContain("task", entry.Fields.Keys);
            }
        }

        [Fact]
        public void PublicationDateRetainsInstantAndOffsetWhileUpdatedIsNotPublished()
        {
            var result = Parse(Feed("<title>Item</title><link>x</link><pubDate>2026-10-24T12:00:00+02:00</pubDate>"));
            var time = Assert.Single(result.Entries).Fields["rss_pubdate"];
            Assert.Equal(RssValueKind.Timestamp, time.Kind);
            Assert.Equal(TimeSpan.FromHours(2), time.Timestamp!.Value.Offset);
            Assert.Equal(10, time.Timestamp.Value.UtcDateTime.Hour);
        }

        [Fact]
        public void HtmlAndContentAreDataWithoutRenderingOrDefaultContentFabrication()
        {
            var result = Parse(Feed("<title>Item</title><link>x</link><description><![CDATA[<P>Hello &amp; more<BR></P>]]></description>"));
            var entry = Assert.Single(result.Entries);
            Assert.Equal("<p>Hello & more<br /></p>", entry.Fields["description"].Text);
            Assert.DoesNotContain("content", entry.Fields.Keys);
        }

        [Fact]
        public void ReturnedCollectionsAreReadOnlyAndDetachedFromInputs()
        {
            var bytes = Encoding.UTF8.GetBytes(Feed("<title>Item</title><link>x</link><guid>g</guid>"));
            var links = new[] { "link", "guid" }; var options = new RssOptions(LinkFields: links);
            var result = OfflineRssParser.Parse(bytes, options);
            links[0] = "missing"; bytes.AsSpan().Fill(0);
            var entry = Assert.Single(result.Entries); Assert.Equal("x", entry.Url);
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, RssValue>)entry.Fields).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<string>)entry.Fields["urls"].Strings).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<RssEntry>)result.Entries).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<RssDiagnostic>)result.Diagnostics).Clear());
        }

        [Fact]
        public async Task ParallelParsesAreDeterministicAndIsolated()
        {
            var bytes = Encoding.UTF8.GetBytes(Feed("<title>Item</title><link>x</link>"));
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => OfflineRssParser.Parse(bytes))));
            Assert.All(results, r => Assert.Equal("Item", Assert.Single(r.Entries).Title));
            Assert.NotSame(results[0].Entries[0], results[1].Entries[0]);
        }

        [Fact]
        public void ErrorsAndSkippedItemDiagnosticsContainNoSourceContent()
        {
            var failed = Parse("<rss><channel><item>FIXTURE_SECRET");
            Assert.Equal(RssStatus.Invalid, failed.Status); Assert.Empty(failed.Entries);
            Assert.DoesNotContain("FIXTURE_SECRET", JsonSerializer.Serialize(failed.Diagnostics));
            var skipped = Parse(Feed("<description>FIXTURE_SECRET</description>"));
            Assert.Empty(skipped.Entries); Assert.Equal(RssDiagnosticCode.MissingTitle, Assert.Single(skipped.Diagnostics).Code);
            Assert.DoesNotContain("FIXTURE_SECRET", JsonSerializer.Serialize(skipped.Diagnostics));
        }

        [Theory]
        [InlineData("<!DOCTYPE rss [<!ENTITY x SYSTEM 'file:///FIXTURE_SECRET'>]>")]
        [InlineData("<!DOCTYPE rss SYSTEM 'https://fixture.invalid/never-fetch.dtd'>")]
        public void DtdAndExternalEntitiesAreRejectedBeforeExpansion(string dtd)
        {
            var result = Parse(dtd + Feed("<title>Item</title><link>x</link>"));
            Assert.Equal(RssStatus.Invalid, result.Status); Assert.Empty(result.Entries);
            Assert.Equal(RssDiagnosticCode.MalformedXml, Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void CancellationTakesPriorityBeforeParsingData()
        {
            using var source = new CancellationTokenSource(); source.Cancel();
            var result = OfflineRssParser.Parse(Encoding.UTF8.GetBytes("malformed"), cancellation: source.Token);
            Assert.Equal(RssStatus.Cancelled, result.Status); Assert.Empty(result.Entries);
            Assert.Equal(RssDiagnosticCode.Cancellation, Assert.Single(result.Diagnostics).Code);
        }

        public static IEnumerable<object[]> Limits()
        {
            yield return [new RssLimits(MaxBytes: 1)]; yield return [new RssLimits(MaxNodes: 1)];
            yield return [new RssLimits(MaxDepth: 1)]; yield return [new RssLimits(MaxItems: 0)];
            yield return [new RssLimits(MaxEntries: 0)]; yield return [new RssLimits(MaxTextLength: 1)];
            yield return [new RssLimits(MaxOperations: 1)]; yield return [new RssLimits(MaxOutputBytes: 1)];
        }

        [Theory]
        [MemberData(nameof(Limits))]
        public void ResourceCapsFailClosedWithoutPartialEntries(RssLimits limits)
        {
            var result = Parse(Feed("<title>Item</title><link>x</link>"), limits: limits);
            Assert.Equal(RssStatus.LimitExceeded, result.Status); Assert.Empty(result.Entries);
            Assert.Single(result.Diagnostics);
        }

        [Fact]
        public void DiagnosticCapAndHtmlNestingAreBounded()
        {
            var result = Parse(Feed("<description>missing fields</description>"), limits: new(MaxDiagnostics: 1));
            Assert.Equal(RssStatus.LimitExceeded, result.Status); Assert.Single(result.Diagnostics);
            var html = string.Concat(Enumerable.Repeat("<b>", 65)) + "text" + string.Concat(Enumerable.Repeat("</b>", 65));
            var deep = Parse(Feed("<title>Item</title><link>x</link><description><![CDATA[" + html + "]]></description>"));
            Assert.Equal(RssStatus.LimitExceeded, deep.Status);
            Assert.Equal(RssDiagnosticCode.DepthLimit, Assert.Single(deep.Diagnostics).Code);
        }

        [Fact]
        public void GroupLinkCandidateScansConsumeLogicalBudget()
        {
            var enclosures = string.Concat(Enumerable.Range(0, 400).Select(i => $"<enclosure url='file{i}'/>"));
            var result = Parse(Feed("<title>Item</title>" + enclosures), new(GroupLinks: true), new(MaxOperations: 20_000));
            Assert.Equal(RssStatus.LimitExceeded, result.Status);
            Assert.Equal(RssDiagnosticCode.WorkLimit, Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void ExpandedEnclosuresCannotBypassOutputBudget()
        {
            var enclosures = string.Concat(Enumerable.Range(0, 100).Select(i => $"<enclosure url='file{i}'/>"));
            var result = Parse(Feed("<title>Item</title><description>" + new string('x', 1000) + "</description>" + enclosures), limits: new(MaxOutputBytes: 5000));
            Assert.Equal(RssStatus.LimitExceeded, result.Status); Assert.Empty(result.Entries);
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 0)]
        [InlineData(1_048_577, 1024)]
        public void InvalidLimitsHaveSafeDiagnostics(int bytes, int diagnostics)
        {
            var result = OfflineRssParser.Parse([], limits: new(MaxBytes: bytes, MaxDiagnostics: diagnostics));
            Assert.Equal(RssStatus.Invalid, result.Status); Assert.Empty(result.Entries);
            Assert.Equal(RssDiagnosticCode.InvalidLimits, Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void LibraryHasNoApplicationReferencesOrExtensionInterfaces()
        {
            var assembly = typeof(OfflineRssParser).Assembly;
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name!.StartsWith("FlexGet.", StringComparison.Ordinal));
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name == "System.Net.Http");
            Assert.DoesNotContain(assembly.GetExportedTypes(), t => t.IsInterface);
        }

        private static string Feed(string inner) => "<rss version='2.0'><channel><item>" + inner + "</item></channel></rss>";
        private static RssResult Parse(string content, RssOptions? options = null, RssLimits? limits = null) =>
            OfflineRssParser.Parse(Encoding.UTF8.GetBytes(content), options, limits);
    }
}
