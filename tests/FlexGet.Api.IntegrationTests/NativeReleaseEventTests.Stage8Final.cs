using System.Net;
using System.Text.Json;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using FlexGet.Api.Series;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S9.1 Stage 8 final corrections (synthetic fixtures only). R1: the management overview is one
/// coherent reading; a reading during which any of its inputs moved is refused, never returned
/// mixed. R2: imported provenance and current applicability are separate categories.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private static NativeSeriesOverview Overview(Harness h) => h.Factory.Services.GetRequiredService<NativeSeriesOverview>();

    /// <summary>
    /// Replaces the recorded identity of the state store, as a restored or swapped store would
    /// present it. The store forbids it in place, so the fixture lifts that protection first.
    /// </summary>
    private static void ReplaceStateIdentity(Harness h)
    {
        foreach (var trigger in h.Rows(h.State, "SELECT name FROM sqlite_master WHERE type='trigger' AND tbl_name='native_store_identity'"))
            h.Sql(h.State, $"DROP TRIGGER \"{trigger}\"");
        h.Sql(h.State, "UPDATE native_store_identity SET state_id='fixture-other-state' WHERE id=1");
    }

    private static void ReplaceSourceKeepingSizeAndTime(Harness h, string from, string to)
    {
        var time = File.GetLastWriteTimeUtc(h.Fixture.DatabasePath); var size = new FileInfo(h.Fixture.DatabasePath).Length;
        h.Sql(h.Fixture.DatabasePath, $"UPDATE series SET name='{to}' WHERE name='{from}'");
        Assert.Equal(size, new FileInfo(h.Fixture.DatabasePath).Length);
        File.SetLastWriteTimeUtc(h.Fixture.DatabasePath, time);
    }

    [Theory]
    [InlineData("configuration", "configuration")]
    [InlineData("source-replacement", "python-source")]
    [InlineData("same-size-source-restored-time", "python-source")]
    [InlineData("alias", "historical-references")]
    [InlineData("native-identity", "native-evidence")]
    [InlineData("baseline-supersession", "historical-references")]
    [InlineData("reference-revision", "historical-references")]
    [InlineData("store-identity", "store-identity")]
    [InlineData("pairing-change", "store-identity")]
    [InlineData("configuration-then-restoration", null)]
    [InlineData("source-then-restoration", null)]
    [InlineData("qualification-during-configuration-change", "configuration")]
    public async Task S8F_R1_AnOverviewAssembledWhileAnInputMovedIsRefusedAndNeverReturnedMixed(string change, string? named)
    {
        var (h, p) = await ContextHarness(); await using var _ = h;
        var overview = Overview(h);
        SupersessionProposal? supersession = null; string? revision = null;
        if (change == "baseline-supersession")
        {
            h.Store.InvalidateBaseline(h.Owner, p.SeriesId, "fixture-review-required");
            supersession = Supersede(h, p);
            revision = RJson(await Baselines(h).PreviewSupersession(h.Owner, supersession, default)).GetProperty("revision").GetString()!;
        }
        var stable = await Read(h, References + "?perPage=100");
        Assert.Equal(HttpStatusCode.OK, stable.Status);
        var seed = h.Store.ResolveSeries(h.Owner, "Seed")!.Id;
        var yaml = File.ReadAllText(h.Fixture.YamlPath);
        var source = File.ReadAllBytes(h.Fixture.DatabasePath);
        var sourceTime = File.GetLastWriteTimeUtc(h.Fixture.DatabasePath);
        // The read itself writes nothing (cases whose change is outside the application's stores).
        var untouched = change is "configuration" or "configuration-then-restoration" or "qualification-during-configuration-change" ? Untouched(h) : null;
        // A deterministic barrier: the change happens between the two identity reads, after the
        // configuration was read and before the references are described, or around them.
        overview.ObserveOverview = stage =>
        {
            switch (change, stage)
            {
                case ("configuration" or "qualification-during-configuration-change", "references-described"):
                    File.AppendAllText(h.Fixture.YamlPath, "\n# changed while read\n"); break;
                case ("source-replacement", "references-described"): h.Sql(h.Fixture.DatabasePath, "INSERT INTO series VALUES(99,'Unrelated','unrelated','ep',NULL)"); break;
                case ("same-size-source-restored-time", "references-described"): ReplaceSourceKeepingSizeAndTime(h, "Seed", "Seee"); break;
                case ("alias", "references-described"): h.Store.AddSeriesAlias(h.Owner, seed, "Seed Alias"); break;
                case ("native-identity", "references-described"): h.Store.RegisterSeries(h.Owner, "Missing"); break;
                case ("baseline-supersession", "references-described"):
                    Baselines(h).ConfirmSupersession(h.Owner, new(supersession!, revision!, "during-overview", true), default).GetAwaiter().GetResult(); break;
                case ("reference-revision", "references-described"):
                    h.Sql(h.State, $"INSERT INTO native_reference_revision(owner,series_id,kind,reference,recorded) VALUES('{h.Owner}','{seed}','fixture',NULL,'2026-01-01T00:00:00Z')"); break;
                case ("store-identity", "references-described"): ReplaceStateIdentity(h); break;
                // The ledger's pairing moves ahead of the state store with every identity unchanged,
                // as an older copy of the state store restored under the same identifiers presents it.
                case ("pairing-change", "references-described"):
                    h.Sql(h.Ledger, "UPDATE installation_pairing SET checkpoint=checkpoint+1000"); break;
                // Changed while the references are described, restored before the second identity read.
                case ("configuration-then-restoration", "configuration-read"): File.AppendAllText(h.Fixture.YamlPath, "\n# changed while read\n"); break;
                case ("configuration-then-restoration", "references-described"): File.WriteAllText(h.Fixture.YamlPath, yaml); break;
                case ("source-then-restoration", "configuration-read"): ReplaceSourceKeepingSizeAndTime(h, "Seed", "Seee"); break;
                case ("source-then-restoration", "references-described"):
                    File.WriteAllBytes(h.Fixture.DatabasePath, source); File.SetLastWriteTimeUtc(h.Fixture.DatabasePath, sourceTime); break;
            }
        };
        var refused = await Read(h, References + (change == "qualification-during-configuration-change" ? "?qualification=true&perPage=100" : "?perPage=100"));
        overview.ObserveOverview = null;
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("no-store", refused.Cache);
        Assert.Equal("overview-evidence-changed", refused.Body.GetProperty("error").GetString());
        // Nothing of the mixed reading is returned: no rows, no summary, no next action.
        Assert.False(refused.Body.TryGetProperty("items", out var __));
        Assert.False(refused.Body.TryGetProperty("summary", out __));
        var changed = Strings(refused.Body.GetProperty("changed"));
        Assert.NotEmpty(changed);
        if (named is not null) Assert.Contains(named, changed);
        Assert.DoesNotContain(changed, c => c.Contains('/') || c.Contains('\\') || c.Contains("sha256", StringComparison.Ordinal));
        if (untouched is not null) Assert.Equal(untouched, Untouched(h));
        if (change is "store-identity" or "pairing-change") return;
        // Once the inputs stand still the overview reads again, with every row still there.
        var again = await Read(h, References + "?perPage=100&qualification=true");
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Contains(again.Body.GetProperty("items").EnumerateArray(), r => r.GetProperty("normalized").GetString() == "legacy");
        if (change != "native-identity") Assert.Equal("missing-identity", Row(again.Body, "missing").GetProperty("identity").GetString());
    }

    [Fact]
    public async Task S8F_R1_StoresThatDoNotBelongTogetherAreNeverReadAsOneOverview()
    {
        var (h, _) = await ContextHarness(); await using var __ = h;
        ReplaceStateIdentity(h);
        var before = Untouched(h);
        Assert.Equal("state-mismatch", Pairing(h).Inspect().State);
        var refused = await Read(h, References);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("overview-stores-inconsistent", refused.Body.GetProperty("error").GetString());
        Assert.False(refused.Body.TryGetProperty("items", out _));
        Assert.Equal(before, Untouched(h));
    }

    [Fact]
    public async Task S8F_R1_OrdinaryActivityIsNotAReferenceChangeAndAmbiguousOrMissingRowsStayVisible()
    {
        var (h, _) = await ContextHarness(); await using var __ = h;
        var overview = Overview(h);
        var first = (await Read(h, References + "?perPage=100")).Body;
        string Revisions(JsonElement o) => string.Join(",", o.GetProperty("items").EnumerateArray()
            .Select(r => r.GetProperty("normalized").GetString() + ":" + (r.GetProperty("reference").ValueKind == JsonValueKind.Null ? "-"
                : r.GetProperty("reference").GetProperty("kind").GetString() + "@" + r.GetProperty("reference").GetProperty("revision").GetInt64() + "@" +
                  r.GetProperty("reference").GetProperty("applicability").GetString())));
        // Ordinary activity between two readings: an original observation, its projection, a handoff record.
        void Activity(string run, string episode)
        {
            h.Outbox.RecordDiscoveries(h.Owner, run, [new("E1", new("Fresh", null, episode, "720p webdl h264", 0, Sha(run)), null, null)]);
            var observation = h.Outbox.Observations(h.Owner, 0, 1000).Last();
            h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("observed", run, "E1", observation.Sequence, "Fresh", null, episode, "720p webdl h264", 0, Sha(run)));
        }
        Activity("ordinary-before", "S01E09");
        var second = (await Read(h, References + "?perPage=100")).Body;
        Assert.Equal(Revisions(first), Revisions(second));
        // Activity while the overview is assembled moves no input of the boundary: the reading
        // stands, with the same references.
        var revision = h.Store.ReadEvidenceRevision(h.Owner);
        overview.ObserveOverview = stage => { if (stage == "references-described") Activity("ordinary-during", "S01E10"); };
        var during = await Read(h, References + "?perPage=100");
        overview.ObserveOverview = null;
        Assert.Equal(HttpStatusCode.OK, during.Status);
        Assert.Equal(revision, h.Store.ReadEvidenceRevision(h.Owner));
        Assert.Equal(Revisions(first), Revisions(during.Body));
        var third = (await Read(h, References + "?perPage=100")).Body;
        Assert.Equal(Revisions(first), Revisions(third));
        // A configured name without a native identity stays visible throughout.
        Assert.Equal("missing-identity", Row(third, "missing").GetProperty("identity").GetString());
        Assert.Equal(5, third.GetProperty("summary").GetProperty("configured").GetInt32());
    }

    [Fact]
    public async Task S8F_R1_AnUnreadableConfigurationStaysUnknownWithinTheBoundary()
    {
        var (h, _) = await ContextHarness(); await using var __ = h;
        File.Delete(h.Fixture.YamlPath);
        var o = await Read(h, References + "?perPage=100&qualification=true");
        Assert.Equal(HttpStatusCode.OK, o.Status);
        Assert.Equal("unavailable", o.Body.GetProperty("configuration").GetString());
        Assert.False(o.Body.TryGetProperty("qualification", out _));
        Assert.Equal(JsonValueKind.Null, o.Body.GetProperty("summary").GetProperty("configured").ValueKind);
        Assert.All(o.Body.GetProperty("items").EnumerateArray(), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("configured").ValueKind));
    }

    /// <summary>Every row: its import categories agree with the reference applicability the descriptor states.</summary>
    private static void ImportCategoriesAgree(Harness h, JsonElement overview)
    {
        foreach (var row in overview.GetProperty("items").EnumerateArray())
        {
            var categories = Strings(row.GetProperty("categories"));
            var reference = row.GetProperty("reference");
            var imported = reference.ValueKind != JsonValueKind.Null && reference.GetProperty("kind").GetString() == "verified-python-import";
            Assert.Equal(imported, categories.Contains("imported-reference"));
            Assert.Equal(imported, categories.Contains("verified-import"));
            var applicable = imported && reference.GetProperty("applicability").GetString() == "applicable";
            Assert.Equal(applicable, categories.Contains("applicable-imported-reference"));
            Assert.Equal(imported && !applicable, categories.Contains("inapplicable-imported-reference"));
            if (imported && !applicable) Assert.Contains("inapplicable-reference", categories);
            if (imported)
                Assert.Equal(reference.GetProperty("applicability").GetString(),
                    HistoricalReferences.Describe(h.Store, h.Outbox, h.Owner, row.GetProperty("seriesId").GetString()!, default).Applicability);
        }
        var summary = overview.GetProperty("summary");
        int Filtered(string filter) => overview.GetProperty("items").EnumerateArray().Count(r => Strings(r.GetProperty("categories")).Contains(filter));
        Assert.Equal(Filtered("imported-reference"), summary.GetProperty("importedReferences").GetInt32());
        Assert.Equal(summary.GetProperty("importedReferences").GetInt32(), summary.GetProperty("verifiedImported").GetInt32());
        Assert.Equal(Filtered("applicable-imported-reference"), summary.GetProperty("applicableImported").GetInt32());
        Assert.Equal(Filtered("inapplicable-imported-reference"), summary.GetProperty("inapplicableImported").GetInt32());
        Assert.Equal(summary.GetProperty("importedReferences").GetInt32(),
            summary.GetProperty("applicableImported").GetInt32() + summary.GetProperty("inapplicableImported").GetInt32());
        Assert.Equal(summary.GetProperty("applicableImported").GetInt32() + summary.GetProperty("applicableBaselines").GetInt32(),
            summary.GetProperty("applicableReferences").GetInt32());
        Assert.Equal(summary.GetProperty("unsupported").GetInt32() + summary.GetProperty("registeredWithoutReference").GetInt32(),
            summary.GetProperty("historyNotEstablished").GetInt32());
    }

    [Theory]
    [InlineData("applicable")]
    [InlineData("source-contradiction")]
    [InlineData("evidence-unavailable")]
    [InlineData("material-source-replacement")]
    [InlineData("restored-after-supported-import")]
    public async Task S8F_R2_ImportedProvenanceAndCurrentApplicabilityAreCountedApart(string situation)
    {
        var (h, _) = await ContextHarness(); await using var __ = h;
        var seed = h.Store.ResolveSeries(h.Owner, "Seed")!.Id;
        switch (situation)
        {
            case "source-contradiction":
                h.Sql(h.State, "UPDATE native_source_generation SET contradiction='source-replaced', contradiction_run=first_run"); break;
            case "evidence-unavailable":
                h.Sql(h.State, $"UPDATE native_series_source SET continuity='unestablished', digest=NULL, digest_format=NULL WHERE series_id='{seed}'"); break;
            case "material-source-replacement" or "restored-after-supported-import":
                // The imported source gains a release of Seed; the source is then replaced in
                // place: the same release row with another title. A later supported import sees it.
                h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_episodes VALUES(950,'S01E01',1,1,'ep',1);" +
                    "INSERT INTO episode_releases VALUES(950,950,'720p hdtv h264',1,0,'Seed.S01E01.720p.HDTV.x264-GRP','2020-01-01')");
                new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
                var imported = File.ReadAllBytes(h.Fixture.DatabasePath);
                h.Sql(h.Fixture.DatabasePath, "UPDATE episode_releases SET title='Seed.S01E01.REPLACED' WHERE id=950");
                new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
                if (situation == "restored-after-supported-import")
                {
                    File.WriteAllBytes(h.Fixture.DatabasePath, imported);
                    new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
                }
                break;
        }
        var o = await Read(h, References + "?perPage=100&qualification=true");
        Assert.Equal(HttpStatusCode.OK, o.Status);
        ImportCategoriesAgree(h, o.Body);
        var row = Row(o.Body, "seed");
        var applicability = row.GetProperty("reference").GetProperty("applicability").GetString()!;
        var categories = Strings(row.GetProperty("categories"));
        // Never a current success for an import that does not apply now.
        if (!categories.Contains("applicable-imported-reference")) Assert.NotEqual("none-qualified-activation-not-implemented", row.GetProperty("nextAction").GetString());
        if (situation == "material-source-replacement")
        {
            // A supported import that found the source replaced in place no longer holds a
            // verified imported history at all: the series is counted as unsupported history,
            // never as an applicable (or any) verified import.
            Assert.Equal("unsupported", row.GetProperty("reference").GetProperty("kind").GetString());
            Assert.Contains("unsupported", categories);
            Assert.DoesNotContain("imported-reference", categories);
            Assert.DoesNotContain("applicable-imported-reference", categories);
            return;
        }
        Assert.Contains("imported-reference", categories);
        if (situation == "applicable") Assert.Equal("applicable", applicability);
        if (situation is "source-contradiction" or "evidence-unavailable")
        {
            Assert.NotEqual("applicable", applicability);
            Assert.Contains("inapplicable-imported-reference", categories);
            Assert.DoesNotContain("applicable-imported-reference", categories);
            // An imported history that does not apply now is never presented as qualified.
            Assert.False(row.TryGetProperty("qualification", out _));
            Assert.Equal("review-source-evidence", row.GetProperty("nextAction").GetString());
        }
        // Provenance alone never implies qualification.
        if (categories.Contains("qualified")) Assert.Contains("applicable-imported-reference", categories);
        // The filters return exactly the rows of each category.
        foreach (var filter in new[] { "imported-reference", "applicable-imported-reference", "inapplicable-imported-reference", "verified-import" })
        {
            var filtered = (await Read(h, References + "?perPage=100&filter=" + filter)).Body;
            Assert.Equal(o.Body.GetProperty("items").EnumerateArray().Count(r => Strings(r.GetProperty("categories")).Contains(filter)),
                filtered.GetProperty("filtered").GetInt32());
            Assert.All(filtered.GetProperty("items").EnumerateArray(), r => Assert.Contains(filter, Strings(r.GetProperty("categories"))));
        }
    }

}
