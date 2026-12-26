using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using FlexGet.Api.Configuration;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>S9.1 Stage 6: reference evidence, parity, qualification, retirement and historical revisions (synthetic fixtures only).</summary>
public sealed partial class NativeReleaseEventTests
{
    private static ReferenceDescriptor Reference(Harness h, string name) =>
        HistoricalReferences.Describe(h.Store, h.Outbox, h.Owner, h.Store.ResolveSeries(h.Owner, name)!.Id, default);

    [Fact]
    public async Task Stage6_ReferenceDescriptorsKeepImportedBaselineReconciledAndUnsupportedEvidenceApart()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        Assert.Equal("incomplete", Reference(h, "Fresh").Kind);
        Assert.NotNull(Reference(h, "Fresh").Refusal);
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "reference-baseline", true), default);
        var fresh = Reference(h, "Fresh");
        Assert.Equal("audited-native-baseline", fresh.Kind);
        Assert.Null(fresh.Refusal);
        Assert.Equal(h.Store.BaselineHead(h.Owner, p.SeriesId)!.Id, fresh.AuditId);
        Assert.Contains("bounded-knowledge-not-universal-absence", fresh.Limitations);
        Assert.Contains("depends-on-operator-attestation", fresh.Limitations);
        Assert.Equal("verified-python-import", Reference(h, "Seed").Kind);
        var unsupported = Reference(h, "Incomplete");
        Assert.Equal("unsupported", unsupported.Kind);
        Assert.NotNull(unsupported.Refusal);
        // A reviewed reconciliation stays ineligible: the Python-compatible logic reads the same
        // unsupported rows, so there is no independent reference for it.
        var incomplete = h.Store.ResolveSeries(h.Owner, "Incomplete")!.Id;
        await RegisterExternal(h, new ExternalEpisodeProposal(incomplete, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic"), "reference-presence");
        var rp = new ReconciliationProposal(incomplete, [Map(900, "unresolved")], "Synthetic reconciliation");
        await Reconciler(h).Confirm(h.Owner, new(rp, RJson(await Reconciler(h).Preview(h.Owner, rp, default)).GetProperty("revision").GetString()!, "reference-reconciliation", true), default);
        var reconciled = Reference(h, "Incomplete");
        Assert.Equal("reviewed-reconciliation", reconciled.Kind);
        Assert.NotNull(reconciled.Refusal);
        Assert.Equal("ordered-history-unavailable", reconciled.Refusal);
        // An invalidated baseline is an inapplicable reference, not an empty one.
        ChangeConfiguration(h); await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        Assert.Equal("inapplicable", Reference(h, "Fresh").Kind);
        Assert.NotNull(Reference(h, "Fresh").Refusal);
        Grant(h);
        var http = await h.Client.GetFromJsonAsync<JsonElement>($"/api/management/native-series/{p.SeriesId}/reference");
        Assert.Equal("inapplicable", http.GetProperty("kind").GetString());
    }

}
