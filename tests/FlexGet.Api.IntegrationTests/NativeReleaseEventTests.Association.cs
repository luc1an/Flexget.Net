using System.Text.Json;
using FlexGet.Api.Recovery;
using FlexGet.Api.Series;
using FlexGet.Api.State;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    [Theory]
    [InlineData("one", "Fresh", null, true, "explicit-native-id", "one")]
    [InlineData(null, "Fresh", null, true, "unique-canonical", "one")]
    [InlineData(null, "Alias", null, false, "unique-established-alias", "one")]
    [InlineData(null, "Alias", null, true, "insufficient-historical-context", null)]
    [InlineData(null, "Missing", null, true, "unbound", null)]
    [InlineData(null, "Fresh", "Other", true, "ambiguous", null)]
    [InlineData("one", "Other", null, true, "contradictory", null)]
    [InlineData("foreign-owner-id", "Fresh", null, true, "contradictory", null)]
    public void Stage3_SharedAssociationKeepsIdentityAndHistoricalContextDistinct(string? id, string? configured,
        string? canonical, bool historical, string kind, string? expected)
    {
        var association = new NativeEvidenceAssociation([new("one", "fresh", true, true), new("one", "alias", false, true), new("two", "other", true, true)]);
        var result = association.Resolve(id, configured, canonical, historical);
        Assert.Equal(kind, result.Kind); Assert.Equal(expected, result.SeriesId);
    }

    [Fact]
    public async Task Stage3_ModernActivityIsAssociatedWithoutReplayRewritingOrDuplicateAcquisitions()
    {
        await using var h = await BaselineHarness(); var before = RegistrationFacts(h);
        var series = h.Store.ResolveSeries(h.Owner, "Fresh")!;
        var view = JsonSerializer.SerializeToElement(h.Factory.Services.GetRequiredService<HistoricalFacts>().Read(h.Owner, series.Id, default));
        Assert.Equal(2, view.GetProperty("originalObservations").GetArrayLength());
        Assert.Equal(1, view.GetProperty("applicationOutcomes").GetArrayLength());
        Assert.Equal(1, view.GetProperty("confirmedApplicationHandoffs").GetInt32());
        var outcome = view.GetProperty("applicationOutcomes")[0];
        Assert.Equal(1, outcome.GetProperty("originalDiscoverySequence").GetInt64());
        Assert.False(outcome.GetProperty("completedDownloadEstablished").GetBoolean());
        Assert.Equal(2, outcome.GetProperty("reservations").GetInt32());
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Equal(NativeHistoryState.None, h.Store.ReadHistoryState(h.Owner, series.Id));
        Assert.Equal("unbound", h.Store.Associations("another-owner").Resolve(null, "Fresh", null).Kind);
    }

    [Fact]
    public async Task Stage3_HistoricalManualClassificationRemainsReceiptEvidenceWithGaps()
    {
        await using var h = await RegistrationHarness(); SeedRegistrationActivity(h, classifyHistoricalManual: true);
        var series = h.Store.ResolveSeries(h.Owner, "Incomplete")!; var before = RegistrationFacts(h);
        var view = JsonSerializer.SerializeToElement(h.Factory.Services.GetRequiredService<HistoricalFacts>().Read(h.Owner, series.Id, default));
        var receipt = Assert.Single(view.GetProperty("historicalReceipts").EnumerateArray());
        Assert.Equal(1, receipt.GetProperty("classifiedSeason").GetInt32());
        Assert.Equal(7, receipt.GetProperty("classifiedEpisode").GetInt32());
        Assert.Equal("insufficient-historical-context", receipt.GetProperty("association").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("discoverySequence").ValueKind);
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("properCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("titleDigest").ValueKind);
        Assert.True(receipt.GetProperty("predatesObservations").GetBoolean());
        Assert.Equal(1, receipt.GetProperty("reservations").GetInt32());
        Assert.Empty(view.GetProperty("applicationOutcomes").EnumerateArray());
        Assert.Empty(view.GetProperty("originalObservations").EnumerateArray());
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Equal(series, h.Store.GetSeries(h.Owner, series.Id));
        Assert.Equal(new[] { "sequence|1|0|2" }, h.Rows(h.Fixture.DatabasePath, "SELECT identified_by,identifier,season,number FROM series_episodes WHERE id=900"));
    }

    [Fact]
    public async Task Stage3_AnAliasAddedTodayDoesNotBindOldNullIdentityEvents()
    {
        await using var h = await BaselineHarness();
        var other = h.Store.ResolveSeries(h.Owner, "Seed")!;
        h.Store.AddSeriesAlias(h.Owner, other.Id, "Historical Alias");
        var resolver = h.Store.Associations(h.Owner);
        Assert.Equal("insufficient-historical-context", resolver.Resolve(null, "Historical Alias", null).Kind);
        Assert.Equal("explicit-native-id", resolver.Resolve(other.Id, "Historical Alias", null).Kind);
        Assert.Equal("unique-established-alias", resolver.Resolve(null, "Historical Alias", null, historical: false).Kind);
    }
}
