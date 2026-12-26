using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Recovery;
using FlexGet.Api.Series;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S9.1 Stage 8: the read contracts of the Native Series Management workspace (synthetic
/// fixtures only). Every endpoint is read-only, owner scoped, no-store and authorized by an
/// existing operator policy; none activates anything.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    /// <summary>
    /// One synthetic installation with every reference kind at once: a verified imported series
    /// (Seed), a registered native-born series with an audited baseline (Fresh), a reconciled
    /// historical series (Incomplete), an unsupported one (Legacy) and a configured name without
    /// a native identity (Missing), with retained observations and a confirmed handoff.
    /// </summary>
    private static async Task<(Harness H, BaselineProposal Baseline)> ContextHarness()
    {
        var h = await RegistrationHarness("[Fresh, Incomplete, Seed, Legacy, Missing]", python: ["Seed", "Incomplete", "Legacy"],
            extraSql: "UPDATE series SET identified_by='sequence',begin_episode_id=901 WHERE id=3; INSERT INTO series_episodes VALUES(901,'1',0,2,'sequence',3);");
        SeedRegistrationActivity(h);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var p = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "context-baseline", true), default);
        var incomplete = h.Store.ResolveSeries(h.Owner, "Incomplete")!.Id;
        await RegisterExternal(h, new ExternalEpisodeProposal(incomplete, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic"), "context-presence");
        var rp = new ReconciliationProposal(incomplete, [Map(900, "unresolved")], "Synthetic reconciliation");
        await Reconciler(h).Confirm(h.Owner, new(rp, RJson(await Reconciler(h).Preview(h.Owner, rp, default)).GetProperty("revision").GetString()!, "context-reconciliation", true), default);
        Grant(h);
        return (h, p);
    }

    private const string References = "/api/management/native-series/references";

    private static async Task<(HttpStatusCode Status, JsonElement Body, string Text, string? Cache)> Read(Harness h, string path)
    {
        using var response = await h.Client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), text,
            response.Headers.CacheControl?.ToString());
    }

    private static JsonElement Row(JsonElement overview, string normalized) =>
        overview.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("normalized").GetString() == normalized);

    private static string[] Strings(JsonElement value) => [.. value.EnumerateArray().Select(v => v.GetString()!)];

    /// <summary>What a read must leave exactly as it was.</summary>
    private static string[] Untouched(Harness h) => [.. UnsupportedFacts(h),
        .. h.Rows(h.State, "SELECT * FROM native_historical_baseline ORDER BY id"), .. h.Rows(h.State, "SELECT * FROM native_reference_revision ORDER BY sequence"),
        .. h.Rows(h.State, "SELECT * FROM native_historical_reconciliation ORDER BY id"), h.Store.ReadEvidenceRevision(h.Owner).ToString()];

    [Fact]
    public async Task Stage8_CapabilitiesNameOnlyTheCallersOwnPoliciesAndEveryReadKeepsItsPolicy()
    {
        await using var h = await RegistrationHarness();
        var series = h.Store.ResolveSeries(h.Owner, "Incomplete")!.Id;
        var capabilities = await Read(h, "/api/management/native-series/capabilities");
        Assert.Equal(HttpStatusCode.OK, capabilities.Status);
        Assert.Contains("no-store", capabilities.Cache);
        Assert.True(capabilities.Body.GetProperty("seriesImportOperator").GetBoolean());
        Assert.False(capabilities.Body.GetProperty("recoveryOperator").GetBoolean());
        Assert.False(capabilities.Body.TryGetProperty("authorityOperator", out var removedField1));
        Assert.False(capabilities.Body.GetProperty("installationOperator").GetBoolean());
        Assert.False(capabilities.Body.TryGetProperty("nativeAuthority", out var removedField2));
        // A series import operator alone reads none of the recovery or authority evidence.
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(h, References)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(h, $"/api/management/historical-reconciliation/{series}/representation")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Read(h, "/api/management/authority/certificates/changes")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Read(h, "/api/management/operational-validation/sessions/OV00000000000000000000/historical-context")).Status);
        Grant(h);
        Assert.True((await Read(h, "/api/management/native-series/capabilities")).Body.GetProperty("recoveryOperator").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Read(h, References)).Status);
        // Recovery operators are not authority operators.
        Assert.Equal(HttpStatusCode.NotFound, (await Read(h, "/api/management/authority/certificates/changes")).Status);
    }

    [Fact]
    public async Task Stage8_OverviewKeepsEveryConfiguredSeriesWithItsReferenceAndWritesNothing()
    {
        var (h, p) = await ContextHarness(); await using var _ = h;
        var before = Untouched(h);
        var overview = await Read(h, References + "?perPage=100");
        Assert.Equal(HttpStatusCode.OK, overview.Status);
        Assert.Contains("no-store", overview.Cache);
        var o = overview.Body;
        Assert.Equal("assessed", o.GetProperty("state").GetString());
        Assert.Equal("readable", o.GetProperty("configuration").GetString());
        Assert.False(o.TryGetProperty("qualification", out var removedField3));
        Assert.False(o.TryGetProperty("nativeAuthority", out var removedAuthority));
        Assert.Equal(5, o.GetProperty("total").GetInt32());
        var summary = o.GetProperty("summary");
        Assert.Equal(5, summary.GetProperty("configured").GetInt32());
        Assert.Equal(4, summary.GetProperty("registered").GetInt32());
        Assert.Equal(1, summary.GetProperty("missingIdentity").GetInt32());
        Assert.Equal(0, summary.GetProperty("historicalOnly").GetInt32());
        Assert.Equal(1, summary.GetProperty("verifiedImported").GetInt32());
        Assert.Equal(1, summary.GetProperty("applicableBaselines").GetInt32());
        Assert.Equal(1, summary.GetProperty("unsupported").GetInt32());
        Assert.Equal(1, summary.GetProperty("reconciled").GetInt32());
        // Runtime qualification fields are no longer exposed.
        Assert.False(summary.TryGetProperty("qualified", out var removedField4));
        // A configured name without an identity stays in, with its gap and the supported action.
        var missing = Row(o, "missing");
        Assert.Equal("missing-identity", missing.GetProperty("identity").GetString());
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("seriesId").ValueKind);
        Assert.Equal("register-identity", missing.GetProperty("nextAction").GetString());
        Assert.Contains("native-identity-missing", Strings(missing.GetProperty("gaps")));
        var fresh = Row(o, "fresh");
        Assert.Equal("audited-native-baseline", fresh.GetProperty("reference").GetProperty("kind").GetString());
        Assert.Equal("initializedempty", fresh.GetProperty("historyState").GetString());
        Assert.Equal("none-history-established", fresh.GetProperty("nextAction").GetString());
        var legacy = Row(o, "legacy");
        Assert.Equal("unsupported", legacy.GetProperty("reference").GetProperty("kind").GetString());
        Assert.False(legacy.GetProperty("reference").TryGetProperty("qualificationEligible", out var removedEligibility));
        Assert.Equal("review-unsupported-history", legacy.GetProperty("nextAction").GetString());
        // A reconciliation is not qualification, whatever its applicability.
        var incomplete = Row(o, "incomplete").GetProperty("reference");
        Assert.Equal("reviewed-reconciliation", incomplete.GetProperty("kind").GetString());
        Assert.False(incomplete.TryGetProperty("qualificationEligible", out var removedReconciliationEligibility));
        Assert.Equal(incomplete.GetProperty("applicability").GetString(),
            HistoricalReferences.Describe(h.Store, h.Outbox, h.Owner, Incomplete(h), default).Applicability);
        Assert.Equal("verified-python-import", Row(o, "seed").GetProperty("reference").GetProperty("kind").GetString());
        // Filters, search and pages keep the denominator.
        var filtered = (await Read(h, References + "?filter=missing-identity")).Body;
        Assert.Equal(5, filtered.GetProperty("total").GetInt32());
        Assert.Equal(1, filtered.GetProperty("filtered").GetInt32());
        Assert.Equal(1, (await Read(h, References + "?query=fre")).Body.GetProperty("filtered").GetInt32());
        var page = (await Read(h, References + "?perPage=2&page=3")).Body;
        Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await Read(h, References + "?filter=everything-fine")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Read(h, References + "?perPage=101")).Status);
        Assert.All(o.GetProperty("items").EnumerateArray(), row => Assert.False(row.TryGetProperty("qualification", out var removedField5)));
        Assert.Equal(before, Untouched(h));
        // An invalidated baseline is an inapplicable reference with the supported corrective action.
        ChangeConfiguration(h); await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        var after = Row((await Read(h, References + "?perPage=100")).Body, "fresh");
        Assert.Equal("inapplicable", after.GetProperty("reference").GetProperty("kind").GetString());
        Assert.Contains("inapplicable-reference", Strings(after.GetProperty("categories")));
        Assert.Equal("supersede-baseline", after.GetProperty("nextAction").GetString());
    }

    [Fact]
    public async Task Stage8_OverviewReportsAnUnreadableConfigurationAsUnknownNotAsAnEmptyLibrary()
    {
        var (h, _) = await ContextHarness(); await using var __ = h;
        File.Delete(h.Fixture.YamlPath);
        var o = (await Read(h, References + "?perPage=100")).Body;
        Assert.Equal("unavailable", o.GetProperty("configuration").GetString());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("summary").GetProperty("configured").ValueKind);
        Assert.Equal(JsonValueKind.Null, o.GetProperty("summary").GetProperty("missingIdentity").ValueKind);
        // Every native series stays listed; whether it is configured is unknown.
        Assert.Equal(4, o.GetProperty("total").GetInt32());
        Assert.All(o.GetProperty("items").EnumerateArray(), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("configured").ValueKind));
        // The baseline cannot be assessed without its configuration: unavailable, not applicable.
        var fresh = Row(o, "fresh");
        Assert.Contains("evidence-unavailable", Strings(fresh.GetProperty("categories")));
        Assert.Equal("evidence-unavailable", fresh.GetProperty("nextAction").GetString());
    }

    [Fact]
    public async Task Stage8_RepresentationShowsTheOriginalRowsUnchangedAndTitlesOnlyAsDigests()
    {
        const string title = "Legacy.S01E02.720p.HDTV.x264-PRIVATE_FEED_TOKEN";
        await using var h = await RegistrationHarness("[Fresh, Incomplete, Legacy]", python: ["Seed", "Incomplete", "Legacy"],
            extraSql: $"INSERT INTO series_episodes VALUES(910,'S01E02',1,2,'ep',3); INSERT INTO episode_releases VALUES(950,910,'720p hdtv h264',0,1,'{title}','2020');");
        SeedRegistrationActivity(h, classifyHistoricalManual: true);
        Grant(h);
        var before = Untouched(h);
        var r = await Read(h, $"/api/management/historical-reconciliation/{Incomplete(h)}/representation");
        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Contains("no-store", r.Cache);
        var v = r.Body;
        Assert.Equal("sequence", v.GetProperty("storedIdentification").GetString());
        Assert.Equal(900, v.GetProperty("beginRow").GetInt64());
        Assert.Equal(1, v.GetProperty("totalRows").GetInt32());
        Assert.Equal(0, v.GetProperty("releaseRows").GetInt32());
        Assert.True(v.GetProperty("originalSourceVerified").GetBoolean());
        Assert.Equal("history-state-unchanged", v.GetProperty("historyEffect").GetString());
        var row = v.GetProperty("rows")[0];
        Assert.Equal(900, row.GetProperty("id").GetInt64());
        Assert.Equal("1", row.GetProperty("identifier").GetString());
        Assert.Equal(0, row.GetProperty("season").GetInt64());
        Assert.Equal("sequence", row.GetProperty("type").GetString());
        Assert.True(row.GetProperty("begin").GetBoolean());
        Assert.Empty(row.GetProperty("releases").EnumerateArray());
        // A release title is shown only as its digest.
        var legacy = await Read(h, $"/api/management/historical-reconciliation/{h.Store.ResolveSeries(h.Owner, "Legacy")!.Id}/representation");
        Assert.Equal(HttpStatusCode.OK, legacy.Status);
        Assert.DoesNotContain("PRIVATE_FEED_TOKEN", legacy.Text);
        Assert.Equal(FlexGet.Api.Execution.ReleaseIdentity.Digest(title),
            legacy.Body.GetProperty("rows")[0].GetProperty("releases")[0].GetProperty("titleDigest").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await Read(h, "/api/management/historical-reconciliation/NS-unknown/representation")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Read(h, $"/api/management/historical-reconciliation/{Incomplete(h)}/representation?perPage=0")).Status);
        Assert.Equal(before, Untouched(h));
    }

    [Fact]
    public async Task Stage8_BaselinePreviewNamesEveryRequiredChannelAndNoAuditKeepsTheList()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        var partial = p with { Coverage = [.. p.Coverage.Where(c => c.Id != "other")] };
        var preview = RJson(await Baselines(h).Preview(h.Owner, partial, default));
        Assert.Contains("coverage-missing", Strings(preview.GetProperty("refusals")));
        Assert.False(preview.GetProperty("eligible").GetBoolean());
        Assert.Equal(HistoricalBaselines.Channels, Strings(preview.GetProperty("requiredChannels")).Where(HistoricalBaselines.Channels.Contains));
        Assert.Empty(preview.GetProperty("technicalSources").EnumerateArray());
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "stage8-required", true), default);
        Assert.DoesNotContain("requiredChannels", h.Store.Baseline(h.Owner, p.SeriesId)!.Body);
        Assert.DoesNotContain("\"expected\"", h.Store.Baseline(h.Owner, p.SeriesId)!.Body);
    }
}
