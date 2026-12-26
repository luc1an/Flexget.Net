using System.Security.Cryptography;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class SeriesReaderTests
    {
        [Theory]
        [InlineData(0, 1, 20, 0)]
        [InlineData(1, 1, 20, 1)]
        [InlineData(20, 1, 20, 20)]
        [InlineData(125, 1, 20, 20)]
        [InlineData(125, 7, 20, 5)]
        [InlineData(125, 8, 20, 0)]
        [InlineData(125, 1, 1000, 100)]
        [InlineData(125, int.MaxValue, int.MaxValue, 0)]
        public void PaginationHasAccurateTotalsAndCapsPageSize(int count, int page, int perPage, int expected)
        {
            using var fixture = SeriesFixture.Create(count);
            var result = SeriesFixture.Reader(fixture).List("all", page: page, perPage: perPage);
            Assert.Equal(count, result.Total);
            Assert.Equal(page, result.Page);
            Assert.Equal(Math.Min(perPage, 100), result.PerPage);
            Assert.Equal(expected, result.Items.Count);
        }

        [Fact]
        public void WalkingAllPagesHasNoDuplicatesOrGapsAndLeavesCopyUnchanged()
        {
            using var fixture = SeriesFixture.Create();
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            var reader = SeriesFixture.Reader(fixture);
            var ids = Enumerable.Range(1, 7).SelectMany(page => reader.List("all", page: page).Items.Select(row => Assert.IsType<long>(row.Id))).ToArray();
            Assert.Equal(Enumerable.Range(1, 125).Select(id => (long)id), ids);
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }

        [Theory]
        [InlineData("configured", 63)]
        [InlineData("unconfigured", 62)]
        [InlineData("all", 125)]
        public void FiltersUseLegacyTaskAssociationsWithoutMultiplyingRows(string filter, int expected)
        {
            using var fixture = SeriesFixture.Create(customize: db => SeriesFixture.Execute(db,
                "INSERT INTO series_tasks(series_id,name) VALUES (1,'another_task'),(1,'fixture_task');"));
            var result = SeriesFixture.Reader(fixture).List(filter, perPage: 100);
            Assert.Equal(expected, result.Total);
            Assert.Equal(result.Items.Count, result.Items.Select(row => Assert.IsType<long>(row.Id)).Distinct().Count());
        }

        [Theory]
        [InlineData("%", "100% Real")]
        [InlineData("_", "Foo_Bar")]
        [InlineData("\\", "Path\\Name")]
        [InlineData("rOcK &amp; ROLL", "Rock & Roll")]
        [InlineData("foo.bar", "Foo_Bar")]
        [InlineData("path\\name", "Path\\Name")]
        [InlineData("o'brien", "O'Brien")]
        [InlineData("ÉCLAIR", "Éclair")]
        [InlineData("  100%  ", "100% Real")]
        public void SearchNormalizesNamesAndTreatsLikeMetacharactersLiterally(string query, string expected)
        {
            using var fixture = SearchFixture();
            var result = SeriesFixture.Reader(fixture).List("all", query);
            Assert.Equal(expected, Assert.Single(result.Items).Name);
            Assert.Equal(1, result.Total);
        }

        [Theory]
        [InlineData("no-match")]
        [InlineData("' OR 1=1 --")]
        [InlineData("%_\\")]
        public void SearchNeverInterpolatesUserSqlOrWildcards(string query)
        {
            using var fixture = SearchFixture();
            var result = SeriesFixture.Reader(fixture).List("all", query);
            Assert.Empty(result.Items);
            Assert.Equal(0, result.Total);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void EmptySearchReturnsAllSeries(string query)
        {
            using var fixture = SearchFixture();
            Assert.Equal(6, SeriesFixture.Reader(fixture).List("all", query).Total);
        }

        [Fact]
        public void DescendingOrderAndAssociationsAreDeterministicAndMatchDetail()
        {
            using var fixture = SeriesFixture.Create(3, db => SeriesFixture.Execute(db, """
                UPDATE series SET name='Same',name_lower='same' WHERE id IN (1,2);
                INSERT INTO series_alternate_names(series_id,alt_name) VALUES (1,'Zulu'),(1,'Alpha'),(1,NULL);
                INSERT INTO series_tasks(series_id,name) VALUES (1,'aaa_task');
                """));
            var reader = SeriesFixture.Reader(fixture);
            var rows = reader.List("all", order: "desc").Items;
            Assert.Equal(new long[] { 3, 1, 2 }, rows.Select(row => Assert.IsType<long>(row.Id)));
            var detail = reader.Get(1)!;
            Assert.Equal(new[] { "Alpha", "Zulu" }, detail.AlternateNames);
            Assert.Equal(new[] { "aaa_task", "fixture_task" }, detail.InTasks);
            Assert.Equal(rows[1].AlternateNames, detail.AlternateNames);
            Assert.Null(reader.Get(999));
        }

        private static ApiFixture SearchFixture() => SeriesFixture.Create(0, db => SeriesFixture.Execute(db, """
            INSERT INTO series(id,name,name_lower) VALUES
                (1,'Rock & Roll','rock and roll'),(2,'Foo_Bar','foo bar'),
                (3,'Path\Name','pathname'),(4,'100% Real','100% real'),
                (5,'O''Brien','obrien'),(6,'Éclair','éclair');
            """));
    }
}
