using FlexGet.Api.Execution;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class TorrentClassificationTests
    {
        private readonly TorrentClassifier classifier = new();
        private static ITorrentPayload Payload(string name, params string[] files) => new TorrentPayload(new string('a', 40), [0], null, files.Length == 0 ? [name] : files, name);
        private TorrentClassification Classify(ITorrentPayload payload) => classifier.Classify(payload, default, new(2026, 10, 28));
        [Theory]
        [InlineData("Wardens.S02E04.1080p.WEB-DL.mkv", "SeriesEpisode", "Wardens", 2, 4, null)]
        [InlineData("The.Lamplighter.S02.1080p.WEB-DL", "SeriesSeasonPack", "The Lamplighter", 2, null, null)]
        [InlineData("The.Matrix.1999.2160p.BluRay.mkv", "Movie", "The Matrix", null, null, 1999)]
        [InlineData("911.Reclaiming.Ground.Zero.2026.1080p.AMZN.WEB-DL.AAC2.0.H.264-NYXIS", "Movie", "911 Reclaiming Ground Zero", null, null, 2026)]
        [InlineData("2001.A.Space.Odyssey.1968.1080p.BluRay.mkv", "Movie", "2001 A Space Odyssey", null, null, 1968)]
        [InlineData("Random.unknown.content", "Unknown", "Random unknown content", null, null, null)]
        public void ExplicitMediaNamesUseStructuredIdentity(string name, string kind, string title, int? season, int? episode, int? year)
        {
            var result = Classify(Payload(name)); Assert.Equal(kind, result.Kind); Assert.Equal(title, result.Title);
            Assert.Equal(season, result.Season); Assert.Equal(episode, result.Episode); Assert.Equal(year, result.Year);
            if (kind != "Unknown") Assert.NotNull(result.Quality);
        }
        [Fact]
        public void FileEvidenceResolvesGenericNamesAndConflictsStayUnknown()
        {
            Assert.Equal("SeriesEpisode", Classify(Payload("Generic bundle", "Generic bundle/Wardens.S02E04.1080p.mkv")).Kind);
            var conflict = Classify(Payload("The.Matrix.1999.2160p.BluRay", "Wardens.S02E04.1080p.mkv"));
            Assert.Equal("Unknown", conflict.Kind); Assert.Equal("conflicting-or-multiple-media-identities", conflict.Explanation);
            Assert.Equal("SeriesSeasonPack", Classify(Payload("Wardens.S02.1080p", "Wardens.S02E01.1080p.mkv", "Wardens.S02E02.1080p.mkv")).Kind);
            Assert.Equal("Unknown", Classify(Payload("Bundle", "Wardens.S02E01.1080p.mkv", "Wardens.S02E02.1080p.mkv")).Kind);
        }
        [Theory]
        [InlineData("Wardens.S02E04.1080p.WEB-DL", "SeriesEpisode")]
        [InlineData("The.Matrix.1999.2160p.BluRay", "Movie")]
        public void MagnetDisplayNamesAreLowConfidence(string name, string kind)
        {
            var payload = TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('a', 40) + "&dn=" + Uri.EscapeDataString(name));
            var result = Classify(payload); Assert.Equal(kind, result.Kind); Assert.Equal("low", result.Confidence); Assert.Equal("magnet-display-name", result.Source); Assert.Null(payload.Files);
        }
        [Fact]
        public void MissingOrUrlShapedMagnetNamesNeverLeakCredentials()
        {
            string magnet = "magnet:?xt=urn:btih:" + new string('a', 40);
            Assert.Equal("Unknown", Classify(TorrentMetainfo.Magnet(magnet)).Kind);
            var result = Classify(TorrentMetainfo.Magnet(magnet + "&dn=" + Uri.EscapeDataString("https://user:PRIVATE@host/file?passkey=PRIVATE")));
            Assert.Equal("Unknown", result.Kind); Assert.DoesNotContain("PRIVATE", result.ToString());
        }
        [Fact]
        public void MovieYearsDoNotBecomeSeasonsAndDatesStayAmbiguous()
        {
            var movie = Classify(Payload("The.Matrix.1999.2160p.BluRay.mkv")); Assert.Null(movie.Season); Assert.Null(movie.Episode);
            var episode = Classify(Payload("Show.2019.S01E02.1080p.mkv")); Assert.Equal("SeriesEpisode", episode.Kind); Assert.Null(episode.Year);
            Assert.Equal("Unknown", Classify(Payload("Show.2026.10.28.1080p.mkv")).Kind);
            Assert.Equal("Unknown", Classify(Payload("Unknown.Title.1920x1080.mkv")).Kind);
            Assert.Equal("Unknown", Classify(Payload("Show.2019.S01E01E02.1080p.mkv")).Kind);
        }
    }
}
