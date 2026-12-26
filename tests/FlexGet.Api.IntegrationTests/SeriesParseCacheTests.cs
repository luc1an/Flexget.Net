using FlexGet.Api.Simulation;
using FlexGet.SeriesParsing;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>A cached parse must be the parse: every input of the parser is part of its key.</summary>
    public sealed class SeriesParseCacheTests
    {
        private const string Title = "Show.S01E01.720p.HDTV.x264-AAA";
        private static readonly SeriesParseOptions Options = new(ReferenceDate: new DateOnly(2026, 11, 28));

        [Fact]
        public void EveryParserInputChangesTheKey()
        {
            // A new option has to be added to the key and to this list.
            Assert.Equal(11, typeof(SeriesParseOptions).GetConstructors().Max(c => c.GetParameters().Length));
            SeriesParseOptions[] variants =
            [
                Options with { IdentifiedBy = SeriesIdentification.Episode }, Options with { AlternateNames = ["x"] },
                Options with { AlternateNames = [] }, Options with { StrictName = true }, Options with { AllowGroups = ["x"] },
                Options with { AllowSeasonless = false }, Options with { DateDayFirst = true }, Options with { DateDayFirst = false },
                Options with { DateYearFirst = true }, Options with { SpecialIds = ["x"] }, Options with { PreferSpecials = true },
                Options with { AssumeSpecial = true }, Options with { ReferenceDate = new DateOnly(2026, 11, 29) },
                Options with { AlternateNames = ["a", "b"] }, Options with { AlternateNames = ["a1:b"] }
            ];
            var keys = variants.Prepend(Options).Select(options => SeriesParseCache.Key(Title, "Show", options)).ToList();
            keys.Add(SeriesParseCache.Key(Title + "x", "Show", Options));
            keys.Add(SeriesParseCache.Key(Title, "Show x", Options));
            keys.Add(SeriesParseCache.Key(Title, null, Options));

            Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        }

        [Fact]
        public void ACachedResultIsTheParsersResult()
        {
            var cache = new SeriesParseCache();
            foreach (var title in new[] { Title, "Other.S01E01.720p", "Show.S01E01E02.720p", Title })
            {
                var expected = OfflineSeriesParser.Parse(title, "Show", Options);
                var actual = cache.Parse(title, "Show", Options, default);
                Assert.Equal(expected.Status, actual.Status);
                Assert.Equal((expected.Value?.PackIdentifier, expected.Value?.Quality.Name, expected.Value?.ProperCount),
                    (actual.Value?.PackIdentifier, actual.Value?.Quality.Name, actual.Value?.ProperCount));
            }
            Assert.Equal(3, cache.Count);
        }

        [Fact]
        public void AFailedParseIsNotKept()
        {
            var cache = new SeriesParseCache();
            var title = new string('a', 600);

            Assert.Equal(SeriesParseStatus.InputLimit, cache.Parse(title, "Show", Options, default).Status);
            Assert.Equal(0, cache.Count);
        }

        [Fact]
        public void TheCacheIsBoundedByCountAndBySize()
        {
            var counted = new SeriesParseCache(limit: 10);
            var sized = new SeriesParseCache(characterLimit: 1000);
            var longest = 0;
            for (var i = 0; i < 200; i++)
            {
                var title = $"Show.S01E{i % 99 + 1:00}.720p.{i}";
                counted.Parse(title, "Show", Options, default);
                sized.Parse(title, "Show", Options, default);
                longest = Math.Max(longest, SeriesParseCache.Key(title, "Show", Options).Length);
                Assert.True(counted.Count <= 10);
                Assert.True((long)sized.Count * (longest - 4) <= 1000);
            }
            var tiny = new SeriesParseCache(characterLimit: 10);
            Assert.Equal(SeriesParseStatus.Success, tiny.Parse(Title, "Show", Options, default).Status);
            Assert.Equal(0, tiny.Count);
        }

        [Fact]
        public async Task ConcurrentUseCannotGrowItWithoutBound()
        {
            var cache = new SeriesParseCache(limit: 50);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < 400; i++) cache.Parse($"Show.S01E01.720p.{worker}.{i}", "Show", Options, default);
            })));

            // At most one addition per worker can be in flight across a clearing.
            Assert.True(cache.Count <= 58, cache.Count.ToString());
        }

        [Fact]
        public void ACancelledParseIsNotKeptAsAResult()
        {
            var cache = new SeriesParseCache();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            try { Assert.Equal(SeriesParseStatus.Cancelled, cache.Parse(Title, "Show", Options, cancelled.Token).Status); }
            catch (OperationCanceledException) { }

            Assert.Equal(0, cache.Count);
            Assert.Equal(SeriesParseStatus.Success, cache.Parse(Title, "Show", Options, default).Status);
        }

        [Fact]
        public void AnotherReferenceDateIsAnotherParse()
        {
            var cache = new SeriesParseCache();
            const string title = "Show 11-12-13 720p";
            var options = Options with { IdentifiedBy = SeriesIdentification.Date };
            foreach (var date in new[] { new DateOnly(2012, 1, 1), new DateOnly(2026, 11, 28) })
            {
                var dated = options with { ReferenceDate = date };
                var expected = OfflineSeriesParser.Parse(title, "Show", dated);
                var actual = cache.Parse(title, "Show", dated, default);
                Assert.Equal((expected.Status, expected.Value?.EpisodeDate), (actual.Status, actual.Value?.EpisodeDate));
            }
        }

        [Fact]
        public void WhatIsCachedCannotBeChanged()
        {
            var members = typeof(SeriesIdentity).GetProperties().Concat(typeof(SeriesParseResult).GetProperties())
                .Concat(typeof(SeriesIdentity).GetProperty("Quality")!.PropertyType.GetProperties());
            // Nothing settable after construction, and the one collection is read only.
            Assert.All(members.Where(p => p.SetMethod is { IsPublic: true }), p => Assert.Contains(
                p.SetMethod!.ReturnParameter.GetRequiredCustomModifiers(), m => m.Name == "IsExternalInit"));
            Assert.Equal(typeof(System.Collections.ObjectModel.ReadOnlyCollection<string>),
                typeof(SeriesIdentity).GetProperty("Identifiers")!.PropertyType);
        }
    }
}
