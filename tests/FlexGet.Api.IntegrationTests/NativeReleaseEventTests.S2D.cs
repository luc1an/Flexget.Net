using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Recovery;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    [Fact]
    public async Task S2D_NativeLibraryAndAcquisitionsSurvivePythonRemovalAndRestart()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
        var metadata = h.Store.RegisterMetadata(h.Owner, new("tv", "synthetic-existing-library", "legacy-show", "Show"));
        metadata = h.Store.SaveMetadata(h.Owner, metadata.Key, metadata.Version,
            new(42, "tv", "Show", null, 2020, "https://image.tmdb.org/t/p/w185/poster.jpg", "Synthetic metadata"), true);
        await RemovePython(h);
        h.Settings["FLEXGET_LEGACY_DB"] = h.Fixture.DatabasePath;
        await h.Restart();
        using (HistoricalWork.Measure(out var work))
        {
            Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
            Assert.Equal(0, work[HistoricalWorkKind.ConflictInventory]);
            Assert.Equal(0, work[HistoricalWorkKind.Assessment]);
        }
        var list = await h.Client.GetFromJsonAsync<JsonElement>("/api/series?in_config=all");
        var show = Assert.Single(list.EnumerateArray(), item => item.GetProperty("name").GetString() == "Show");
        Assert.Equal(id, show.GetProperty("id").GetString());
        Assert.Equal(metadata.Key, show.GetProperty("metadata").GetProperty("key").GetString());
        Assert.NotEmpty(show.GetProperty("in_tasks").EnumerateArray());
        using var beyond = await h.Client.GetAsync("/api/series?in_config=all&page=2147483647&per_page=100");
        Assert.Equal(HttpStatusCode.NotFound, beyond.StatusCode);
        var detail = await h.Client.GetFromJsonAsync<JsonElement>("/api/series/" + id);
        Assert.Contains(detail.GetProperty("episodes").EnumerateArray(), e => e.GetProperty("identifier").GetString() == "S01E02" && e.GetProperty("state").GetString() == "handed-off" && e.GetProperty("downloaded").ValueKind == JsonValueKind.Null);
        Assert.Empty(detail.GetProperty("refusals").EnumerateArray());
        Assert.Empty(h.Factory.Services.GetRequiredService<SeriesReader>().List("all", owner: "other-owner").Items);
        await h.Restart();
        var restarted = await h.Client.GetFromJsonAsync<JsonElement>("/api/series/" + id);
        Assert.Equal(metadata.Key, restarted.GetProperty("metadata").GetProperty("key").GetString());
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
    }

    [Fact]
    public async Task S2D_NewNativeSeriesUsesExplicitBaselineAndExternalEvidenceStillProtectsIt()
    {
        await using var h = await Harness.Start(yaml: "[{Show: {identified_by: ep}}, {Fresh: {identified_by: ep}}]", releases: [(A, true)]);
        await WithoutPython(h);
        GrantRegistration(h);
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var p = BaselineInput(h) with { Exclusions = [] };
        // Explicitly review every archived import source; absence of a current Python file is not proof of no history.
        p = p with { Coverage = p.Coverage.Concat(h.Store.ImportRuns(h.Owner).Select(r => r.SourceFingerprint).Where(f => f is not null).Distinct()
            .Select(f => p.Coverage[0] with { Id = "historical-source:" + f, Availability = "historically-unavailable",
                TechnicalLimitation = "The retired Python snapshot is unavailable; retained import evidence and the known acquisition inventory were explicitly reviewed" })).ToArray() };
        var title = "Fresh.S01E01.720p.HDTV.x264-AAA";
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [title]), title));
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "s2d-baseline", true), default);
        var audit = h.Store.Baseline(h.Owner, p.SeriesId);
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [title]), title));
        await h.Restart();
        Assert.Equal(audit, h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        await RegisterExternal(h, ExternalInput(h, "S01E04"), "s2d-external");
        var evidence = Assert.Single(h.Store.ExternalEvidence(h.Owner, p.SeriesId));
        Assert.Null(evidence.Quality); Assert.Null(evidence.ProperCount); Assert.Null(evidence.Acquired);
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", ["Fresh.S01E04.720p.HDTV.x264-AAA"]), "Fresh.S01E04.720p.HDTV.x264-AAA"));
        Assert.Equal(audit, h.Store.Baseline(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task S2D_DecisionsAreAppliedWithoutAnInventoryAndNewEvidenceMakesThemStale()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h); Grant(h);
        void Sighting(string execution)
        {
            h.Sql(h.Ledger, $"INSERT INTO release_observations(execution_id,entry_id,owner,configured_series,canonical_series,unverified) VALUES('{execution}','E9','{h.Owner}','Show','Show','unsupported-discovery-path')");
            h.Events.Replay(h.Owner);
        }
        Sighting("s2d-one");
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        await Decide(h, "unverified-discovery", "reviewed");
        using (HistoricalWork.Measure(out var work))
        {
            Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
            Assert.Equal(0, work[HistoricalWorkKind.ConflictInventory]);
        }
        Sighting("s2d-two");
        var third = "Show.S01E03.720p.HDTV.x264-AAA";
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [third]), third));
        await h.Restart();
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [third]), third));
    }

    [Fact]
    public async Task S2D_OversizedConfigurationIsRefusedWithoutHashingTheWholeFile()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        File.WriteAllText(h.Fixture.YamlPath, new string(' ', TaskYamlMetadata.MaximumBytes + 1));
        var sources = h.Factory.Services.GetRequiredService<ImportedSources>();
        Assert.Throws<InvalidDataException>(() => sources.ReadRawConfiguration());
        Assert.Null(ConfiguredSeriesTasks.Read(sources, TimeProvider.System, default));
        Assert.Null(h.Factory.Services.GetRequiredService<HistoricalAssessmentBoundary>().Configuration());
        using var result = await h.Client.GetAsync("/api/series?in_config=all");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ConfiguredSeriesTasks.Read(sources, TimeProvider.System, cancellation.Token));
    }

    [Fact]
    public async Task S2D_SealedBaselineKeepsItsProvenanceWhenPythonIsRetired()
    {
        await using var h = await BaselineHarness();
        var p = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "s2d-existing-baseline", true), default);
        var audit = h.Store.Baseline(h.Owner, p.SeriesId);
        await WithoutPython(h);
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        Assert.Equal(audit, h.Store.Baseline(h.Owner, p.SeriesId));
    }


    [Fact]
    public async Task S2D_IncompleteNativeHistoryRemainsVisibleAndCannotSubmit()
    {
        await using var h = await Installation();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
        // A private fixture whose imported evidence is incomplete, never an initialized-empty conversion.
        h.Sql(h.State, $"UPDATE native_series SET history_state='incomplete' WHERE id='{id}'");
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        var detail = await h.Client.GetFromJsonAsync<JsonElement>("/api/series/" + id);
        Assert.Equal("incomplete", detail.GetProperty("history_state").GetString());
        Assert.Contains(detail.GetProperty("refusals").EnumerateArray(), r => r.GetString() == "imported-history-unavailable");
    }

}
