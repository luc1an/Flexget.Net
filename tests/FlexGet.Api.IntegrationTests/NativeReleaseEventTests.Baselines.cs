using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    private static HistoricalBaselines Baselines(Harness h) => h.Factory.Services.GetRequiredService<HistoricalBaselines>();
    private static BaselineProposal BaselineInput(Harness h)
    {
        var cutoff = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var coverage = HistoricalBaselines.Channels.Select(id => new CoverageChannel(id, "attested", "available",
            "All known acquisition history of Fresh strictly before the cutoff", cutoff, ["fixture-reviewed-inventory"],
            "Synthetic operator retained and reviewed the complete known channel inventory", HistoricalBaselines.KnowledgeStatement,
            true, "Retained technical records alone do not certify every historical channel", [], [])).ToArray();
        return new(h.Store.ResolveSeries(h.Owner, "Fresh")!.Id, cutoff, coverage,
            [new("fixture-old-manual", "E1", HistoricalBaselines.ExclusionStatement, "This specific receipt concerns Incomplete, not Fresh; operator performed this manual submission and reviewed its metainfo",
                ["fixture-old-manual-metainfo"], true)], "Synthetic reviewed pre-existing baseline; subsequent application activity retained");
    }
    private static async Task<Harness> BaselineHarness()
    {
        var h = await RegistrationHarness(); SeedRegistrationActivity(h);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        return h;
    }
    private static async Task<string> PreviewBaseline(Harness h, BaselineProposal p)
    {
        var a = System.Text.Json.JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default));
        Assert.Empty(a.GetProperty("refusals").EnumerateArray());
        return a.GetProperty("revision").GetString()!;
    }
    [Fact]
    public async Task Stage2_AuditedAttestedBaselinePreservesSubsequentActivityAndAllOriginalFacts()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h); var before = RegistrationFacts(h);
        var revision = await PreviewBaseline(h, p);
        await Baselines(h).Confirm(h.Owner, new(p, revision, "fixture-init", true), default);
        Assert.Equal(NativeHistoryState.InitializedEmpty, h.Store.ReadHistoryState(h.Owner, p.SeriesId));
        Assert.Equal(NativeSeriesLifecycle.Discovered, h.Store.GetSeries(h.Owner, p.SeriesId)!.Lifecycle);
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        // Source-import diagnostics must not describe a native baseline as imported
        // complete merely because its stored state string is initialized-empty.
        var importer = h.Factory.Services.GetRequiredService<FlexGet.Api.Import.SeriesImportService>();
        Assert.False(importer.One(h.Owner, p.SeriesId, false, default)!.Series.History.Complete);
        var audit = h.Store.Baseline(h.Owner, p.SeriesId)!;
        Assert.Contains("attested", audit.Body);
        await Baselines(h).Confirm(h.Owner, new(p, revision, "fixture-init", true), default);
        Assert.Equal(audit, h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "DELETE FROM native_historical_baseline"));
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "UPDATE native_historical_baseline SET body='{}'"));
        Assert.Equal(3, h.Rows(h.State, "SELECT * FROM native_release_event WHERE series_id IS NULL").Length);
    }
    [Theory]
    [InlineData("missing-channel")]
    [InlineData("uncertainty")]
    [InlineData("temporary")]
    [InlineData("contradiction")]
    [InlineData("old-receipt-unattributed")]
    [InlineData("reviewed-alone")]
    [InlineData("prior-acquisition")]
    [InlineData("pending")]
    public async Task Stage2_HardRefusalsCannotBeOverriddenByConfirmation(string problem)
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        if (problem == "missing-channel") p = p with { Coverage = p.Coverage.Skip(1).ToArray() };
        if (problem == "uncertainty") p.Coverage[0] = p.Coverage[0] with { SufficientKnowledge = false };
        if (problem == "temporary") p.Coverage[0] = p.Coverage[0] with { Availability = "temporarily-unavailable" };
        if (problem == "contradiction") p.Coverage[0] = p.Coverage[0] with { Contradictions = ["A prior acquisition is known"] };
        if (problem == "old-receipt-unattributed") p = p with { Exclusions = [] };
        if (problem == "reviewed-alone") p = p with { Exclusions = p.Exclusions.Select(x => x with { Statement = "reviewed" }).ToArray() };
        if (problem == "prior-acquisition") p = p with { Cutoff = DateTimeOffset.Parse("2026-01-15T11:00:02Z"),
            Coverage = p.Coverage.Select(c => c with { Through = DateTimeOffset.Parse("2026-01-15T11:00:02Z") }).ToArray() };
        if (problem == "pending") h.Sql(h.Ledger, $"INSERT INTO submission_intents(execution_id,entry_id,owner,kind,configured_series,endpoint,hash,state,created) VALUES('pending-fixture','E1','{h.Owner}','task','Fresh','fixture','{new string('c',40)}','reserved','2026-01-15T11:00:00Z')");
        var view = System.Text.Json.JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default));
        Assert.NotEmpty(view.GetProperty("refusals").EnumerateArray());
        await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).Confirm(h.Owner,
            new(p, view.GetProperty("revision").GetString()!, "forbidden", true), default));
        Assert.Null(h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Equal(NativeHistoryState.None, h.Store.ReadHistoryState(h.Owner, p.SeriesId));
    }
    [Fact]
    public async Task Stage2_CurrentRequiredSourceFailureCannotBeDeclaredHistoricallyUnavailable()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        p.Coverage[0] = p.Coverage[0] with { Availability = "historically-unavailable" };
        File.Delete(h.Fixture.DatabasePath);
        var error = await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).Preview(h.Owner, p, default));
        Assert.Equal("baseline-required-source-unavailable", error.Message);
        Assert.Null(h.Store.Baseline(h.Owner, p.SeriesId));
    }
    [Fact]
    public async Task Stage2_StaleConfirmationAndTransactionFailureLeaveNoClaimedBaseline()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h); var revision = await PreviewBaseline(h, p);
        h.Store.SetSeriesTask(h.Owner, p.SeriesId, "additional-info", true);
        await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).Confirm(h.Owner, new(p, revision, "stale", true), default));
        revision = await PreviewBaseline(h, p);
        h.Sql(h.State, "CREATE TRIGGER fixture_audit_failure BEFORE UPDATE OF history_state ON native_series BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => Baselines(h).Confirm(h.Owner, new(p, revision, "rollback", true), default));
        Assert.Null(h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Equal(NativeHistoryState.None, h.Store.ReadHistoryState(h.Owner, p.SeriesId));
        h.Sql(h.State, "DROP TRIGGER fixture_audit_failure");
        await Baselines(h).Confirm(h.Owner, new(p, revision, "rollback", true), default);
    }
    [Fact]
    public async Task Stage2_UnsupportedDirectMutationWithoutAuditIsRefused()
    {
        await using var h = await BaselineHarness();
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "UPDATE native_series SET history_state='initialized-empty' WHERE normalized_name='fresh'"));
        Assert.Equal(NativeHistoryState.None, h.Store.ResolveSeries(h.Owner, "Fresh")!.HistoryState);
    }
    [Fact]
    public async Task Stage2_ConcurrentConfirmationIsIdempotentAndChangedContextStaysInvalidAcrossRestart()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h); var revision = await PreviewBaseline(h, p);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Baselines(h).Confirm(h.Owner, new(p, revision, "concurrent", true), default)));
        Assert.Single(h.Rows(h.State, "SELECT * FROM native_historical_baseline"));
        var audit = h.Store.Baseline(h.Owner, p.SeriesId);
        File.AppendAllText(h.Fixture.YamlPath, "\n# changed context\n");
        await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        await h.Restart();
        Assert.Equal(audit, h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        Assert.Contains(h.Unified("Fresh").Refusals, r => r.Code == "baseline-inapplicable");
    }

    [Fact]
    public async Task Stage2_MixedCoverageAndHistoricalSourceAttestationKeepTheirProvenance()
    {
        // The technical channels rest on a server-owned provider covering exactly those
        // channels; the others remain scoped operator attestations.
        using var archive = new SyntheticCoverageArchive("python", "ledger", "activity");
        await using var h = await RegistrationHarness(technical: archive); SeedRegistrationActivity(h);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var p = BaselineInput(h);
        p.Coverage[0] = p.Coverage[0] with { Disposition = "technical" };
        p.Coverage[1] = p.Coverage[1] with { Disposition = "technical" };
        p.Coverage[2] = p.Coverage[2] with { Disposition = "technical" };
        var old = "historical-source:sha256:" + new string('d', 64);
        // A genuinely distinct historical source is not replaced by the current copy.
        h.Sql(h.State, $"INSERT INTO native_import_runs(id,owner,started,status,source_fingerprint) VALUES('older-source','{h.Owner}','2025-01-01','completed','sha256:{new string('d',64)}')");
        p = p with { Coverage = [.. p.Coverage, p.Coverage[0] with { Id = old, Disposition = "attested", Availability = "historically-unavailable",
            TechnicalLimitation = "The old source was permanently lost; surviving receipts and this source identity were reviewed" }] };
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "mixed", true), default);
        var audit = h.Store.Baseline(h.Owner, p.SeriesId)!;
        Assert.Contains("historically-unavailable", audit.Body);
        var stored = System.Text.Json.JsonSerializer.Deserialize<BaselineAudit>(audit.Body, HistoricalBaselines.Json)!;
        Assert.True(stored.DependsOnAttestation);
        Assert.Equal(["technical-established", "technical-established", "technical-established", "operator-attested", "operator-attested", "operator-attested", "operator-attested"],
            stored.Channels!.Select(c => c.Basis).ToArray());
        // Direct inspection findings stay recorded beside either basis.
        Assert.Contains(stored.Channels![1].Inspections, i => i == "ledger:pre-retention-period-unestablished");
    }

    [Fact]
    public async Task Stage2_CallerCannotLabelUninspectedExternalHistoryAsTechnicallyCovered()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        p = p with { Coverage = p.Coverage.Select(c => c with { Disposition = "technical" }).ToArray() };
        var v = System.Text.Json.JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default));
        Assert.Contains(v.GetProperty("refusals").EnumerateArray(), r => r.GetString() == "technical-coverage-not-established");
    }

    [Theory]
    [InlineData("Seed")]
    [InlineData("Incomplete")]
    public async Task Stage2_ExistingImportedHistoryCannotBeConvertedToAnEmptyBaseline(string name)
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h) with { SeriesId = h.Store.ResolveSeries(h.Owner, name)!.Id };
        var before = h.Store.GetSeries(h.Owner, p.SeriesId);
        var v = System.Text.Json.JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default));
        Assert.Contains(v.GetProperty("refusals").EnumerateArray(), r => r.GetString() == "history-ineligible");
        Assert.Equal(before, h.Store.GetSeries(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task Stage2_RequiredFilesystemFailureCannotBeReplacedByAnAbsenceAttestation()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true", "exists_series: /unmapped-synthetic-media, transmission: true"));
        var v = System.Text.Json.JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default));
        Assert.NotEmpty(v.GetProperty("refusals").EnumerateArray());
    }

    [Fact]
    public async Task Stage2_AuditWithoutMatchingPayloadOrOwningIdentityIsNotUsable()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "audit-check", true), default);
        Assert.Null(h.Store.Baseline("different-owner", p.SeriesId));
        Without(h, h.State, "native_historical_baseline", "UPDATE native_historical_baseline SET body='{}'");
        Assert.Equal("baseline-audit-unavailable", HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Stage2_VersionEightMigrationRollsBackAndRestartsWithoutLosingOldData(int failAt)
    {
        using var fixture = new ApiFixture();
        var path = Path.Combine(fixture.DirectoryPath, "migration.sqlite");
        using var db = new SqliteConnection($"Data Source={path};Pooling=False"); db.Open();
        foreach (var step in NativeStateSchema.Steps.Where(s => s.Version <= 8))
            foreach (var statement in step.Statements) { using var command = db.CreateCommand(); command.CommandText = statement; command.ExecuteNonQuery(); }
        using (var command = db.CreateCommand())
        {
            command.CommandText = "INSERT INTO native_schema_meta VALUES(1,8,'2026-01-01'); INSERT INTO native_series VALUES('old','owner','Old','old','auto',NULL,'discovered','incomplete','legacy-import','2026-01-01','2026-01-01')";
            command.ExecuteNonQuery();
        }
        Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, i => { if (i == failAt) throw new IOException("fixture"); }));
        Assert.Equal(8, NativeStateMigrator.ReadVersion(db));
        using (var command = db.CreateCommand())
        { command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='native_historical_baseline'"; Assert.Equal(0L, command.ExecuteScalar()); }
        NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow);
        Assert.Equal(NativeStateSchema.CurrentVersion, NativeStateMigrator.ReadVersion(db));
        using (var command = db.CreateCommand())
        { command.CommandText = "SELECT history_state FROM native_series WHERE id='old'"; Assert.Equal("incomplete", command.ExecuteScalar()); }
    }
}
