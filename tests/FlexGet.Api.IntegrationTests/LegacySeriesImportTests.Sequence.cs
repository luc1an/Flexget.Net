using FlexGet.Api.Import;
using FlexGet.Api.State;
using FlexGet.SeriesParsing;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class LegacySeriesImportTests
{
    private const string SequenceLibrary = """
        INSERT INTO series VALUES(1,'Orbit','orbit','sequence',1);
        INSERT INTO series_tasks VALUES(1,1,'tv');
        INSERT INTO series_episodes VALUES(1,'1',0,1,'sequence',1);
        """;

    [Theory]
    [InlineData("001", "1", 0)]
    [InlineData("010", "10", 0)]
    [InlineData("024v2", "24", 1)]
    [InlineData("000", "0", 0)]
    [InlineData("999", "999", 0)]
    [InlineData("Part2147483647", "2147483647", 0)]
    [InlineData("Part2147483648", null, 0)]
    [InlineData("1000", null, 0)]
    [InlineData("S01E10", null, 0)]
    public void SequenceTitle(string token, string? expected, int proper)
    {
        var parsed = OfflineSeriesParser.Parse($"Orbit.{token}.720p", "Orbit", new(SeriesIdentification.Sequence)).Value;
        if (expected is null) { Assert.Null(parsed); return; }
        Assert.Equal(expected, Assert.Single(parsed!.Identifiers));
        Assert.Equal((NativeIdentification.SequenceNumber(expected), proper), (parsed.Sequence, parsed.ProperCount));
    }

    [Fact]
    public void SequenceNumbersAreNumericAndModeScoped()
    {
        Assert.True(NativeIdentification.SequenceNumber("9") < NativeIdentification.SequenceNumber("010"));
        Assert.True(NativeIdentification.SequenceNumber("010") < NativeIdentification.SequenceNumber("100"));
        Assert.Equal("S01E10", NativeIdentification.Normalize("ep", "S01E10", 1, 10));
        Assert.Null(NativeIdentification.Normalize("ep", "10", 0, 10));
        Assert.False(NativeIdentification.IsCanonical("sequence", "010"));
        Assert.False(NativeIdentification.IsCanonical("sequence", "0", begin: true));
        Assert.True(NativeIdentification.IsCanonical("sequence", "0"));
    }

    [Fact]
    public void SequencePlaceholderPreservesSourceAndNeverCreatesARelease()
    {
        using var f = new Fixture(SequenceLibrary);
        var assessment = LegacyImportAssessment.Assess(new(f.LegacyPath));
        Assert.True(assessment.Readiness.PassesPreflight);
        Assert.Equal(LegacyAssessmentVerdict.Ready, assessment.Readiness.Verdict);
        var first = f.Import();
        Assert.Equal(LegacyImportOutcome.Completed, first.Outcome);
        var series = f.Reopen().Series("Orbit");
        Assert.Equal(("sequence", "1", NativeHistoryState.Complete), (series.Identification, series.BeginIdentifier, series.HistoryState));
        Assert.Equal(["tv"], f.Store.SeriesTasks(Owner, series.Id));
        Assert.Empty(f.Episodes("Orbit"));
        var source = f.Store.SeriesSource(Owner, series.Id)!;
        Assert.Equal((first.RunId, 0), (source.ImportRun, source.Releases));
        Assert.NotNull(source.Digest);
        var ordered = f.Store.OrderedHistory(Owner, series.Id);
        Assert.Equal(NativeOrderingStatus.Ordered, ordered.Status);
        Assert.Empty(ordered.Releases);
        Assert.Null(ordered.Snapshot("Orbit"));
        Assert.Equal(0, f.Import().Counts.EpisodeRowsWritten);
        Assert.Equal(source.Digest, f.Store.SeriesSource(Owner, series.Id)!.Digest);
    }

    [Fact]
    public void SequenceOccurrencesKeepSourceOrderAcrossNumbersAndQualityKeys()
    {
        using var f = new Fixture(SequenceLibrary + """
            UPDATE series_episodes SET identifier='010',number=10;
            INSERT INTO series_alternate_names VALUES(1,'Arc','arc',1);
            INSERT INTO series_episodes VALUES(2,'9',0,9,'sequence',1);
            INSERT INTO episode_releases VALUES
              (8,1,'720p hdtv h264',2,1,'a','2020'), (4,1,'1080p',0,0,'b','2021'),
              (9,2,'720p hdtv h264',0,1,'c','2019'), (10,1,'720p hdtv h264',0,1,'d','2018'),
              (11,1,'720p hdtv h264',0,1,'e','2017');
            """);
        var first = f.Import();
        Assert.Equal(LegacyImportOutcome.Completed, first.Outcome);
        var s = f.Reopen().Series("Arc");
        Assert.Equal(("Orbit", "10"), (s.CanonicalName, s.BeginIdentifier));
        var ordered = f.Store.OrderedHistory(Owner, s.Id);
        Assert.Equal(NativeOrderingStatus.Ordered, ordered.Status);
        Assert.Equal([(4L,"10",0,false), (8L,"10",2,true), (9L,"9",0,true), (10L,"10",0,true), (11L,"10",0,true)],
            ordered.Releases.Select(r => (r.SourceReleaseId, r.Identifier, r.ProperCount, r.Downloaded)).ToArray());
        Assert.Equal("1080p", ordered.Releases[0].Quality);
        Assert.All(ordered.Releases, r => Assert.Equal(first.RunId, r.ImportRun));
        Assert.Equal(4, f.Episodes("Orbit").Length);
        Assert.Equal(0, f.Import().Counts.EpisodeRowsWritten);
        Assert.Equal(ordered.Releases, f.Store.OrderedHistory(Owner, s.Id).Releases);
        Assert.Null(f.Store.ResolveSeries(Other, "Arc"));
        Assert.Empty(f.Store.EpisodeHistory(Other, s.Id));
    }

    [Theory]
    [InlineData("INSERT INTO series_episodes VALUES(2,'001',0,1,'sequence',1)")]
    [InlineData("INSERT INTO series_seasons VALUES(1,'S01','season_pack',1,1)")]
    [InlineData("UPDATE series SET begin_episode_id=42")]
    [InlineData("UPDATE series SET identified_by='date'")]
    [InlineData("UPDATE series SET identified_by='id'")]
    [InlineData("UPDATE series_episodes SET identified_by='ep',identifier='S00E01'")]
    [InlineData("UPDATE series_episodes SET season=1")]
    [InlineData("UPDATE series_episodes SET number=2")]
    [InlineData("UPDATE series_episodes SET identifier='0',number=0")]
    [InlineData("UPDATE series_episodes SET identifier='2147483648',number=2147483648")]
    [InlineData("UPDATE series_episodes SET identifier='1v2'")]
    [InlineData("UPDATE series_episodes SET identifier='+1'")]
    [InlineData("UPDATE series_episodes SET identifier='1 '")]
    [InlineData("UPDATE series_episodes SET identifier='1-2'")]
    public void SequenceInvalidEvidenceIsWithheld(string defect)
    {
        using var f = new Fixture(SequenceLibrary + defect);
        Assert.Equal(0, LegacyImportAssessment.Assess(new(f.LegacyPath)).Readiness.Importable);
        Assert.Equal(LegacyImportOutcome.Partial, f.Import().Outcome);
        var s = f.Series("Orbit");
        Assert.NotEqual(NativeHistoryState.Complete, s.HistoryState);
        Assert.Null(s.BeginIdentifier);
        Assert.Empty(f.Episodes("Orbit"));
        Assert.Null(f.Store.SeriesSource(Owner, s.Id));
    }

    [Fact]
    public void SequenceCannotRelabelPreviouslyImportedAutoHistory()
    {
        using var f = new Fixture(Library);
        Assert.Equal(LegacyImportOutcome.Completed, f.Import().Outcome);
        var original = f.Series("Beta");
        Assert.Equal("auto", original.Identification);
        var rows = f.Episodes("Beta");
        f.Legacy("""
            UPDATE series SET identified_by='sequence',begin_episode_id=3 WHERE id=2;
            UPDATE series_episodes SET identifier='1',season=0,identified_by='sequence' WHERE id=3;
            """);
        Assert.Equal(LegacyImportOutcome.Partial, f.Import().Outcome);
        Assert.Equal("auto", f.Series("Beta").Identification);
        Assert.Equal(rows, f.Episodes("Beta"));
        Assert.Null(f.Series("Beta").BeginIdentifier);
    }

    [Fact]
    public void SequenceZeroReleaseNumberIsValidOutsideBegin()
    {
        using var f = new Fixture(SequenceLibrary + """
            INSERT INTO series_episodes VALUES(2,'000',0,0,'sequence',1);
            INSERT INTO episode_releases VALUES(5,2,'720p',0,0,'Orbit.000.720p','2020');
            """);
        Assert.Equal(LegacyImportOutcome.Completed, f.Import().Outcome);
        var row = Assert.Single(f.Store.OrderedHistory(Owner, f.Series("Orbit").Id).Releases);
        Assert.Equal("0", row.Identifier);
        Assert.False(row.Downloaded);
    }

    [Fact]
    public void SequenceWritesCheckTheOwningSeriesBeforeMutation()
    {
        using var f = new Fixture("");
        var store = f.Store;
        var s = store.RegisterSeries(Owner, "Orbit", "sequence");
        var e = store.RegisterSeries(Owner, "Other", "ep");
        store.SetSeriesBegin(Owner, s.Id, "10");
        store.RecordEpisode(Owner, s.Id, "10", Quality, 0, NativeEpisodeState.Downloaded, "fixture");
        store.RecordEpisode(Owner, e.Id, "S01E10", Quality, 0, NativeEpisodeState.Downloaded, "fixture");
        var before = f.NativeState();
        Assert.Throws<ArgumentException>(() => store.SetSeriesBegin(Owner, s.Id, "S01E10"));
        Assert.Throws<ArgumentException>(() => store.SetSeriesBegin(Owner, s.Id, "0"));
        Assert.Throws<ArgumentException>(() => store.RecordEpisode(Owner, s.Id, "S01E10", Quality, 0, NativeEpisodeState.Downloaded, "fixture"));
        Assert.Throws<ArgumentException>(() => store.RecordEpisode(Owner, e.Id, "10", Quality, 0, NativeEpisodeState.Downloaded, "fixture"));
        Assert.Throws<NativeSeriesConflictException>(() => store.SetSeriesIdentification(Owner, e.Id, "sequence"));
        Assert.Throws<NativeSeriesConflictException>(() => store.SetSeriesIdentification(Owner, s.Id, "ep"));
        Assert.Throws<NativeSeriesConflictException>(() => store.RecordSeason(Owner, s.Id, 1, true, "fixture"));
        Assert.Equal(before, f.Reopen().NativeState());
    }
}
