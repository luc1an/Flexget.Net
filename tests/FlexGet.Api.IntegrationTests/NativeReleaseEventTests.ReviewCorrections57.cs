using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Import;
using FlexGet.Api.Operations;
using FlexGet.Api.Recovery;
using FlexGet.Api.Configuration;
using FlexGet.Api.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>S9.1 Stages 5-7 independent review corrections (synthetic fixtures only).</summary>
public sealed partial class NativeReleaseEventTests
{
    // ---------------- R1: pending certificate change ownership ----------------

    // ---------------- R3: reconciliation applicability ----------------

    private static async Task<(Harness H, string Series, string Reconciliation)> ReconciledHarness()
    {
        var h = await UnsupportedHarness(); var series = Incomplete(h);
        await RegisterExternal(h, new ExternalEpisodeProposal(series, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic"), "r3-presence");
        var p = new ReconciliationProposal(series, [Map(900, "unresolved")], "Synthetic reconciliation");
        await Reconciler(h).Confirm(h.Owner, new(p, RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!, "r3-first", true), default);
        return (h, series, Assert.Single(h.Store.Reconciliations(h.Owner, series)).Id);
    }

    private static string Applicability(Harness h, string series)
    {
        var descriptor = HistoricalReferences.Describe(h.Store, h.Outbox, h.Owner, series, default);
        Assert.Equal("reviewed-reconciliation", descriptor.Kind);
        Assert.NotNull(descriptor.Refusal);
        Assert.Equal("ordered-history-unavailable", descriptor.Refusal);
        var facts = (JsonElement)h.Factory.Services.GetRequiredService<HistoricalFacts>().Read(h.Owner, series, default);
        var latest = facts.GetProperty("reconciliations").EnumerateArray().Last().GetProperty("applicability").GetString();
        // The descriptor and the factual view say the same, and nothing promotes the history.
        Assert.Equal(descriptor.Applicability, latest);
        Assert.Equal(NativeHistoryState.Incomplete, h.Store.ReadHistoryState(h.Owner, series));
        return descriptor.Applicability;
    }

    [Theory]
    [InlineData("unchanged", "applicable")]
    [InlineData("ordinary-activity", "applicable")]
    [InlineData("source-replaced", "outdated:source-changed")]
    [InlineData("source-replaced-then-restored", "applicable")]
    [InlineData("import", "outdated:")]
    [InlineData("alias", "outdated:identity-scope-changed")]
    [InlineData("presence-withdrawn", "outdated:")]
    [InlineData("contradiction", "contradictory:recovery-contradiction")]
    [InlineData("audit-altered", "invalid:reconciliation-audit-altered")]
    [InlineData("second-reconciliation", "applicable")]
    [InlineData("source-unavailable", "unverified:")]
    public async Task R3_57_AReconciliationIsApplicableOnlyWhileItsEvidenceStands(string change, string expected)
    {
        var (h, series, first) = await ReconciledHarness(); await using var _ = h;
        var original = File.ReadAllBytes(h.Fixture.DatabasePath);
        switch (change)
        {
            case "ordinary-activity":
                h.Outbox.RecordDiscoveries(h.Owner, "ordinary-run", [new("E1", new("Incomplete", null, "S01E09", "720p webdl h264", 0, Sha("ordinary")), null, null)]);
                var observation = h.Outbox.Observations(h.Owner, 0, 100).Last();
                h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("observed", "ordinary-run", "E1", observation.Sequence, "Incomplete", null, "S01E09", "720p webdl h264", 0, Sha("ordinary")));
                break;
            case "source-replaced": h.Sql(h.Fixture.DatabasePath, "INSERT INTO series VALUES(99,'Unrelated','unrelated','ep',NULL)"); break;
            case "source-replaced-then-restored":
                h.Sql(h.Fixture.DatabasePath, "INSERT INTO series VALUES(99,'Unrelated','unrelated','ep',NULL)");
                Assert.Equal("outdated:source-changed", Applicability(h, series));
                // An edit outside the application undone again: the same content is the same source.
                File.WriteAllBytes(h.Fixture.DatabasePath, original); break;
            case "import": await Task.Run(() => h.Factory.Services.GetRequiredService<SeriesImportService>().Import(h.Owner, default)); break;
            case "alias": h.Store.AddSeriesAlias(h.Owner, series, "Incomplete Alias"); break;
            case "presence-withdrawn":
                var item = Assert.Single(h.Store.ExternalEvidence(h.Owner, series));
                await External(h).ChangeStatus(h.Owner, new(series, item.Id, "withdrawn", null, "Synthetic withdrawal",
                    HistoricalBaselines.Hash(new { record = item, statuses = h.Store.ExternalStatuses(h.Owner, series) }), "r3-withdraw", true), default);
                break;
            case "contradiction":
                h.Sql(h.Ledger, $"INSERT INTO submission_intents(execution_id,entry_id,owner,kind,configured_series,endpoint,hash,state,created) VALUES('r3-uncertain','E1','{h.Owner}','task','Incomplete','fixture','{new string('e', 40)}','uncertain','2026-01-10T00:00:00Z');" +
                    $"INSERT INTO recovery_dispositions(id,owner,operator,type,conflict_key,subject,evidence,revision,disposition,reason,request_id,request_digest,supersedes,created,applied) " +
                    $"VALUES('RDr3','{h.Owner}','{h.Owner}','uncertain-submission','uncertain:r3-uncertain:E1','{{\"contradiction\":{{\"heldByOtherOwners\":1,\"intervening\":[]}}}}','{{}}','r','happened','fixture','r3-request','d',NULL,'2026-01-10T00:00:00Z',1)");
                break;
            case "audit-altered":
                h.Sql(h.State, "DROP TRIGGER native_reconciliation_no_update; UPDATE native_historical_reconciliation SET body=body||' '");
                break;
            case "second-reconciliation":
                var p = new ReconciliationProposal(series, [Map(900, "unresolved")], "Synthetic second review");
                await Reconciler(h).Confirm(h.Owner, new(p, RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!, "r3-second", true), default);
                var facts = (JsonElement)h.Factory.Services.GetRequiredService<HistoricalFacts>().Read(h.Owner, series, default);
                Assert.Equal("superseded", facts.GetProperty("reconciliations").EnumerateArray().First().GetProperty("applicability").GetString());
                break;
            case "source-unavailable": File.Delete(h.Fixture.DatabasePath); break;
        }
        Assert.StartsWith(expected, Applicability(h, series));
        Assert.Equal(first, h.Store.Reconciliations(h.Owner, series)[0].Id);
    }
}
