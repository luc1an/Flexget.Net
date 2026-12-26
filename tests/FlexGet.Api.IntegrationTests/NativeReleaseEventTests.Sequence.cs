using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    private const string SequenceSource = """
        UPDATE series SET identified_by='sequence',begin_episode_id=1 WHERE id=1;
        INSERT INTO series_episodes VALUES(1,'1',0,1,'sequence',1);
        """;

    [Theory]
    [InlineData(true, "[Show, Other]")]
    [InlineData(false, "[Show, Other]")]
    [InlineData(true, "[{Show: {identified_by: sequence, begin: 001}}, Other]")]
    public async Task SequenceImportIsAcquiredFromOnceNativeHistoryVerifiesIt(bool release, string yaml)
    {
        await using var h = await Harness.Start(series: ["Show", "Other"], yaml: yaml, import: false);
        Operator(h);
        const string numeric = "Show.010.720p.HDTV.x264-AAA";
        h.Sql(h.Fixture.DatabasePath, SequenceSource + (release
            ? "INSERT INTO episode_releases VALUES(7,1,'720p hdtv h264',0,1,'Show.001.720p.HDTV.x264','2020');" : ""));
        var legacy = Entry(await Simulate(h, numeric), numeric);
        Assert.False(legacy.GetProperty("downloadAvailable").GetBoolean());
        // Before the activation a begin alone authorizes nothing: Python still owns the library.
        if (!release)
        {
            var held = Entry(await h.Run([numeric]), numeric);
            Assert.Equal(("blocked", AcquisitionIdentity.BeginOnlyUnverified), (held.GetProperty("status").GetString(), held.GetProperty("reason").GetString()));
            var limited = Assessment(await Diagnostic(h, "readiness"));
            Assert.Equal(("available", "limited"), (limited.GetProperty("history").GetString(), limited.GetProperty("overall").GetString()));
            Assert.Contains(AcquisitionIdentity.BeginOnlyUnverified, limited.GetProperty("limitations").GetRawText());
            Assert.Equal((0, 0, 0), (Adds(h), IntentRows(h).Length, h.Acquirer.Calls));
        }
        Assert.True(legacy.GetProperty("decision").GetString() == "accepted", legacy.GetRawText());
        await h.Restart();
        var (status, report) = await InstallationTransition(h);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((2, 2), (report.GetProperty("series").GetProperty("total").GetInt32(), report.GetProperty("series").GetProperty("executable").GetInt32()));
        var series = h.Store.ResolveSeries(h.Owner, "Show")!;
        Assert.Equal(NativeHistoryState.Complete, series.HistoryState);
        var unified = h.Unified();
        Assert.Empty(unified.Refusals);
        if (release)
        {
            var row = Assert.Single(unified.Releases);
            Assert.Equal((true, 7L, "1", true), (row.Imported, row.Position, row.Episode, row.Held));
        }
        else Assert.DoesNotContain(unified.Releases, r => r.Imported || r.Held);
        Assert.NotNull(unified.Snapshot(series, "Show"));
        await RemovePython(h);
        var simulation = await Simulate(h, numeric);
        var evaluated = Entry(simulation, numeric);
        Assert.True(evaluated.GetProperty("decision").GetString() == "accepted", evaluated.GetRawText());
        Assert.Equal(legacy.GetProperty("reason").GetString(), evaluated.GetProperty("reason").GetString());
        Assert.Equal("sequence", evaluated.GetProperty("seriesIdentification").GetString());
        Assert.Equal("10", evaluated.GetProperty("episode").GetString());
        Assert.True(evaluated.GetProperty("downloadAvailable").GetBoolean());
        var readiness = Assessment(await Diagnostic(h, "readiness"));
        Assert.Equal("available", readiness.GetProperty("history").GetString());
        Assert.DoesNotContain("sequence", readiness.GetProperty("limitations").GetRawText());
        Assert.Equal("runtime-validation-required", readiness.GetProperty("overall").GetString());
        // An episode of it is no release of it, whatever else the feed has.
        var execution = await h.Run([numeric, Second]);
        Assert.Equal("submitted", Status(execution, numeric));
        Assert.NotEqual("submitted", Status(execution, Second));
        Assert.Equal(["Show|10|handed-off"], SequenceIntents(h));
        Assert.Equal(1, Adds(h));
        Assert.Equal("submitted", Status(await h.Run([Unrelated]), Unrelated));
    }

    [Fact]
    public async Task SequenceOrderedHistoryThroughAnAliasMatchesLegacyEvaluation()
    {
        await using var h = await Harness.Start(yaml: "[Orbit]", import: false);
        Operator(h);
        h.Sql(h.Fixture.DatabasePath, SequenceSource + """
            UPDATE series_episodes SET identifier='010',number=10 WHERE id=1;
            INSERT INTO series_alternate_names VALUES(1,'Orbit','orbit',1);
            INSERT INTO series_episodes VALUES(2,'20',0,20,'sequence',1),(3,'100',0,100,'sequence',1);
            INSERT INTO episode_releases VALUES
              (1,1,'720p hdtv h264',2,1,'synthetic first','2020'),
              (2,3,'720p hdtv h264',0,1,'synthetic early','2020'),
              (3,1,'720p hdtv h264',0,1,'synthetic later','2020'),
              (4,3,'720p hdtv h264',2,1,'synthetic proper','2020'),
              (5,2,'720p hdtv h264',0,1,'synthetic twenty','2020');
            """);
        string[] titles = ["Orbit.009.720p.HDTV.x264-AAA", "Orbit.010v2.720p.HDTV.x264-AAA",
            "Orbit.011.720p.HDTV.x264-AAA", "Orbit.100v2.720p.HDTV.x264-AAA"];
        string[] Decisions(JsonElement report) => titles.Select(title => Entry(report, title).GetProperty("decision").GetString()!).ToArray();
        string[] Reasons(JsonElement report) => titles.Select(title => Entry(report, title).GetProperty("reason").GetString()!).ToArray();
        var legacy = await Simulate(h, titles);
        Assert.Equal(["rejected", "accepted", "accepted", "rejected"], Decisions(legacy));
        await h.Restart();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        Assert.Null(h.Store.ResolveSeries("another-owner", "Orbit"));
        await RemovePython(h);
        var native = await Simulate(h, titles);
        Assert.Equal(Decisions(legacy), Decisions(native));
        Assert.Equal(Reasons(legacy), Reasons(native));
        Assert.Empty(IntentRows(h));
    }

    [Fact]
    public async Task SequenceCorrectiveImportForAnUnboundIncompleteIdentityKeepsNativeAuthority()
    {
        await using var h = await Harness.Start(yaml: "[Show]", import: false);
        Operator(h);
        h.Sql(h.Fixture.DatabasePath, SequenceSource + "UPDATE series_episodes SET number=2");
        await h.Restart();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        var original = h.Store.ResolveSeries(h.Owner, "Show")!;
        Assert.Equal(("auto", NativeHistoryState.Incomplete), (original.Identification, original.HistoryState));
        const string title = "Show.010.720p.HDTV.x264-AAA";
        Assert.Equal("undecided", Entry(await Simulate(h, title), title).GetProperty("decision").GetString());
        GrantRegistration(h);
        h.Sql(h.Fixture.DatabasePath, "UPDATE series_episodes SET number=1");
        using var response = await h.Client.PostAsJsonAsync("/api/management/series-import", new { confirm = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var corrected = h.Store.GetSeries(h.Owner, original.Id)!;
        Assert.Equal(("sequence", "1", NativeHistoryState.Complete),
            (corrected.Identification, corrected.BeginIdentifier, corrected.HistoryState));
        Assert.Equal("native", (await InstallationAuthority(h)).GetProperty("authority").GetString());
        Assert.Empty(IntentRows(h));
        Assert.Empty(h.Unified().Refusals);
        Assert.Equal("accepted", Entry(await Simulate(h, title), title).GetProperty("decision").GetString());
        var yaml = File.ReadAllText(h.Fixture.YamlPath);
        File.WriteAllText(h.Fixture.YamlPath, yaml.Replace("[Show]", "[{Show: {identified_by: ep}}]", StringComparison.Ordinal));
        Assert.Equal("undecided", Entry(await Simulate(h, Second), Second).GetProperty("decision").GetString());
    }

    [Fact]
    public async Task SequenceFrozenBaselineCannotBeReplaced()
    {
        await using var h = await Harness.Start(import: false);
        h.Sql(h.Fixture.DatabasePath, SequenceSource);
        h.Import();
        var series = h.Store.ResolveSeries(h.Owner, "Show")!;
        FreezeAsEarlierBuild(h, series.Id);
        h.Sql(h.Fixture.DatabasePath, "UPDATE series_episodes SET identifier='2',number=2");
        var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
        Assert.Equal(LegacyImportSeriesStatus.Frozen, Assert.Single(report.Series).Status);
        Assert.Throws<NativeSeriesFrozenException>(() => h.Store.SetSeriesBegin(h.Owner, series.Id, "2"));
        Assert.Equal(series, h.Store.GetSeries(h.Owner, series.Id));
    }
}
