using System.Text.Json;
using FlexGet.SeriesParsing;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class SeriesParsingCompatibilityTests
    {
        public static IEnumerable<object[]> Cases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "series-parsing-cases.json")));
            return document.RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()!, c.Clone() }).ToArray();
        }
        [Theory, MemberData(nameof(Cases))]
        public void SharedExactSourceCorpus(string id, JsonElement fixture)
            => Assert.True(JsonElement.DeepEquals(fixture.GetProperty("expected"), JsonSerializer.SerializeToElement(SeriesParsingProbe.Evaluate(fixture))), id);

        [Theory]
        [InlineData("Shöw.S01E01")]
        [InlineData("Show.😀.S01E01")]
        [InlineData("Show\u001cS01E01")]
        public void UnsupportedCharactersFailWithoutPartialIdentification(string title)
        {
            var result = OfflineSeriesParser.Parse(title);
            Assert.Equal(SeriesParseStatus.UnsupportedInput, result.Status);
            Assert.Null(result.Value);
        }
        [Fact]
        public void InvalidOrMissingDataHasNoPartialValue()
        {
            Assert.Equal(SeriesParseStatus.InvalidInput, OfflineSeriesParser.Parse(null).Status);
            Assert.Equal(SeriesParseStatus.NoMatch, OfflineSeriesParser.Parse("").Status);
            Assert.Equal(SeriesParseStatus.NoMatch, OfflineSeriesParser.Parse("Wrong.S01E01", "Show").Status);
            Assert.Null(OfflineSeriesParser.Parse("Show.S01E01-E04", "Show").Value);
            Assert.Equal(SeriesParseStatus.InvalidInput, OfflineSeriesParser.Parse("Show.S01E01", "Show", new(IdentifiedBy: (SeriesIdentification)999)).Status);
        }
        [Theory]
        [InlineData("Show.2026.10.24", false)]
        [InlineData("Show.24.October.2026", true)]
        [InlineData("Show.26.10.24", true)]
        public void DatesOutsideExplicitProfileAreUnsupported(string title, bool supplyClock)
        {
            var result = OfflineSeriesParser.Parse(title, "Show", new(ReferenceDate: supplyClock ? new DateOnly(2026, 10, 24) : null));
            Assert.Equal(SeriesParseStatus.UnsupportedDate, result.Status);
            Assert.Null(result.Value);
        }
        [Fact]
        public void SuppliedReferenceDateControlsDateValidityWithoutAmbientClock()
        {
            var old = OfflineSeriesParser.Parse("Show.2026.10.24", "Show", new(ReferenceDate: new(2026, 10, 20), IdentifiedBy: SeriesIdentification.Date));
            Assert.Equal(SeriesParseStatus.NoMatch, old.Status);
            var current = OfflineSeriesParser.Parse("Show.2026.10.24", "Show", new(ReferenceDate: new(2026, 10, 24)));
            Assert.Equal(new DateOnly(2026, 10, 24), current.Value!.EpisodeDate);
        }
        [Theory]
        [InlineData(0, 128, 16, 256, 2000000)]
        [InlineData(2049, 128, 16, 256, 2000000)]
        [InlineData(512, 0, 16, 256, 2000000)]
        [InlineData(512, 257, 16, 256, 2000000)]
        [InlineData(512, 128, 0, 256, 2000000)]
        [InlineData(512, 128, 65, 256, 2000000)]
        [InlineData(512, 128, 16, 0, 2000000)]
        [InlineData(512, 128, 16, 4097, 2000000)]
        [InlineData(512, 128, 16, 256, 0)]
        [InlineData(512, 128, 16, 256, 10000001)]
        public void InvalidLimitsFailClosed(int title, int name, int options, int calls, int operations)
            => Assert.Equal(SeriesParseStatus.InvalidLimits, OfflineSeriesParser.Parse("Show.S01E01", "Show", limits: new(title, name, options, calls, operations)).Status);
        [Fact]
        public void BoundsIncludeNamesOptionsAndRegexCalls()
        {
            Assert.Equal(SeriesParseStatus.InputLimit, OfflineSeriesParser.Parse(new string('x', 513)).Status);
            Assert.Equal(SeriesParseStatus.InputLimit, OfflineSeriesParser.Parse("title", new string('x', 129)).Status);
            Assert.Equal(SeriesParseStatus.ComplexityLimit, OfflineSeriesParser.Parse("Show.S01E01", "Show", new(AlternateNames: Enumerable.Repeat("Alias", 17).ToArray())).Status);
            Assert.Equal(SeriesParseStatus.ComplexityLimit, OfflineSeriesParser.Parse("Show.S01E01", "Show", limits: new(MaxRegexCalls: 1)).Status);
            Assert.Equal(SeriesParseStatus.OperationLimit, OfflineSeriesParser.Parse("Show.S01E01", "Show", limits: new(MaxOperations: 1)).Status);
        }
        [Fact]
        public void EmptyOptionMembersAndWhitespaceOnlyNamesAreExplicitlyUnsupported()
        {
            Assert.Equal(SeriesParseStatus.UnsupportedInput, OfflineSeriesParser.Parse("Show.S01E01", " ").Status);
            Assert.Equal(SeriesParseStatus.UnsupportedInput, OfflineSeriesParser.Parse("Show.S01E01", "Show", new(AllowGroups: [""])).Status);
            Assert.Equal(SeriesParseStatus.UnsupportedInput, OfflineSeriesParser.Parse("Show.S01E01", "Show", new(AlternateNames: [""])).Status);
            Assert.Equal(SeriesParseStatus.UnsupportedInput, OfflineSeriesParser.Parse("Show.S01E01", "Show", new(SpecialIds: [""])).Status);
            Assert.Equal(SeriesParseStatus.InvalidInput, OfflineSeriesParser.Parse("Show.S01E01", "Show", new(AlternateNames: [null!])).Status);
        }
        [Fact]
        public void CancellationHasNoPartialResult()
        {
            using var source = new CancellationTokenSource(); source.Cancel();
            var result = OfflineSeriesParser.Parse("Show.S01E01", cancellation: source.Token);
            Assert.Equal(SeriesParseStatus.Cancelled, result.Status); Assert.Null(result.Value);
        }
        [Fact]
        public void ArbitraryPrecisionUpstreamNumbersAreExplicitlyUnsupported()
        {
            var result = OfflineSeriesParser.Parse("Show.1x999999999999999999", "Show");
            Assert.Equal(SeriesParseStatus.UnsupportedInput, result.Status); Assert.Null(result.Value);
        }
        [Fact]
        public void ResultsAreImmutableAndOptionsAreCopied()
        {
            var aliases = new[] { "Alias" };
            var value = OfflineSeriesParser.Parse("Alias.S01E01E02", "Show", new(AlternateNames: aliases)).Value!;
            aliases[0] = "Changed";
            Assert.Equal("Show", value.Name);
            Assert.Equal(new[] { "S01E01", "S01E02" }, value.Identifiers);
            Assert.Throws<NotSupportedException>(() => ((IList<string>)value.Identifiers).Clear());
            Assert.Equal("S01E01-E02", value.PackIdentifier);
        }
        [Fact]
        public async Task ParallelRepeatedCallsHaveNoSharedParserState()
        {
            await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() =>
            {
                var result = OfflineSeriesParser.Parse($"Show.S01E{i + 1:00}.PROPER.1080p", "Show").Value!;
                Assert.Equal(i + 1, result.Episode); Assert.Equal(1, result.ProperCount);
                Assert.Equal("1080p", result.Quality.Name);
            })));
        }
        [Fact]
        public void RepeatedInputsProduceIdenticalCompleteSnapshots()
        {
            var fixture = Cases().First()[1];
            var first = JsonSerializer.SerializeToElement(SeriesParsingProbe.Evaluate((JsonElement)fixture));
            _ = OfflineSeriesParser.Parse("Another.S02E09.special.PROPER", "Another", new(PreferSpecials: true));
            var repeated = JsonSerializer.SerializeToElement(SeriesParsingProbe.Evaluate((JsonElement)fixture));
            Assert.True(JsonElement.DeepEquals(first, repeated));
        }
        [Fact]
        public void CallerDataNeverAppearsInImplicitDiagnosticRendering()
        {
            const string secret = "secret_sentinel";
            var result = OfflineSeriesParser.Parse(secret + ".S01E01", secret);
            Assert.DoesNotContain(secret, result.ToString());
            Assert.Equal("SeriesIdentity", result.Value!.ToString());
            Assert.DoesNotContain(secret, new SeriesParseOptions(AlternateNames: [secret]).ToString());
        }
        [Fact]
        public void NoProductionOrIoDependenciesExist()
        {
            var references = typeof(OfflineSeriesParser).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
            Assert.DoesNotContain(references, n => n is "FlexGet.Api" or "FlexGet.Worker" or "FlexGet.Persistence" or "FlexGet.Configuration");
        }
    }
}
