using System.Text.Json;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>S9.1 Stage 5: reconciliation of unsupported imported history and baseline supersession (synthetic fixtures only).</summary>
public sealed partial class NativeReleaseEventTests
{
    private static HistoricalReconciliationService Reconciler(Harness h) => h.Factory.Services.GetRequiredService<HistoricalReconciliationService>();
    private static JsonElement RJson(object value) => JsonSerializer.SerializeToElement(value, HistoricalBaselines.Json);

    /// <summary>
    /// The production-shaped unsupported history (synthetic): a stored sequence series whose
    /// begin is one sequence placeholder (identifier 1, inconsistent number 2, season 0) without any release row; a
    /// native identity imported as incomplete with the auto fallback; a separate historical
    /// manual receipt classified S01E07 with a confirmed handoff, retained reservation and
    /// predating marker, no intent, no observation and no event.
    /// </summary>
    private static async Task<Harness> UnsupportedHarness()
    {
        var h = await RegistrationHarness(); SeedRegistrationActivity(h, classifyHistoricalManual: true);
        return h;
    }

    private static string Incomplete(Harness h) => h.Store.ResolveSeries(h.Owner, "Incomplete")!.Id;
    private static ReconciliationMapping Map(long row, string interpretation, string? episode = null, params string[] references) =>
        new(row, interpretation, episode, "Synthetic reviewed interpretation of the original source row", references.Length == 0 ? ["synthetic-review"] : references);

    private static string[] UnsupportedFacts(Harness h) => [.. RegistrationFacts(h),
        .. h.Rows(h.Fixture.DatabasePath, "SELECT * FROM series ORDER BY id"), .. h.Rows(h.Fixture.DatabasePath, "SELECT * FROM series_episodes ORDER BY id"),
        .. h.Rows(h.Fixture.DatabasePath, "SELECT * FROM episode_releases ORDER BY id"), .. h.Rows(h.State, "SELECT * FROM native_series ORDER BY id")];

    [Fact]
    public async Task Stage5_SequencePlaceholderCannotBecomeAnEpisodeAndManualClassificationGivesItNoMeaning()
    {
        await using var h = await UnsupportedHarness(); var series = Incomplete(h); var before = UnsupportedFacts(h);
        var diagnostics = h.Rows(h.State, "SELECT report FROM native_import_runs ORDER BY rowid");
        foreach (var episode in new[] { "S01E01", "S01E07" })
        {
            var p = new ReconciliationProposal(series, [Map(900, "episode", episode, "fixture-old-manual/E1 classified S01E07")], "Synthetic proposal");
            var view = RJson(await Reconciler(h).Preview(h.Owner, p, default));
            Assert.Equal("mapping-insufficient", view.GetProperty("outcome").GetString());
            Assert.False(view.GetProperty("eligible").GetBoolean());
            Assert.Contains("source-identification-semantics-differ:sequence", view.GetProperty("rows")[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
            Assert.Contains(view.GetProperty("receiptLimitations").EnumerateArray(), r => r.GetString()!.Contains("classified-S01E07:not-history"));
            Assert.Equal(new[] { "malformed-episode", "unsupported-begin-episode" },
                view.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()).Where(c => c is "malformed-episode" or "unsupported-begin-episode").Order().ToArray());
            await Assert.ThrowsAsync<RecoveryProblem>(() => Reconciler(h).Confirm(h.Owner, new(p, view.GetProperty("revision").GetString()!, "insufficient-" + episode, true), default));
        }
        Assert.Empty(h.Store.Reconciliations(h.Owner, series));
        Assert.Equal(before, UnsupportedFacts(h));
        Assert.Equal(diagnostics, h.Rows(h.State, "SELECT report FROM native_import_runs ORDER BY rowid"));
        Assert.Equal(NativeHistoryState.Incomplete, h.Store.ReadHistoryState(h.Owner, series));
        Assert.Contains(h.Unified("Incomplete").Refusals, r => r.Code == "imported-history-unavailable");
        Assert.Single(h.Rows(h.Ledger, "SELECT * FROM submission_reservations WHERE execution_id='fixture-old-manual'"));
    }

    [Fact]
    public async Task Stage5_ZeroReleaseRowsAccountForThePlaceholderButNeverEstablishEmptyCoverage()
    {
        await using var h = await UnsupportedHarness(); var series = Incomplete(h); var before = UnsupportedFacts(h);
        var cutoff = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var accounted = new ReconciliationProposal(series, [Map(900, HistoricalReconciliationService.NotAnAcquisition)], "Synthetic proposal");
        var view = RJson(await Reconciler(h).Preview(h.Owner, accounted, default));
        Assert.Equal("placeholder-accounted", view.GetProperty("rows")[0].GetProperty("outcome").GetString());
        Assert.Equal("unsupported-retained", view.GetProperty("outcome").GetString());
        Assert.False(view.GetProperty("eligible").GetBoolean());
        // With the approved bounded coverage policy: the retained manual receipt naming the
        // series is a known, unattributed acquisition, so coverage cannot be established.
        var coverage = HistoricalBaselines.Channels.Select(id => new CoverageChannel(id, "attested", "available", "All known acquisitions strictly before the cutoff",
            cutoff, ["synthetic-review"], "Synthetic operator reviewed the channel", HistoricalBaselines.KnowledgeStatement, true, "Retained records are not coverage", [], [])).ToArray();
        view = RJson(await Reconciler(h).Preview(h.Owner, accounted with { Cutoff = cutoff, Coverage = coverage, Exclusions = [] }, default));
        Assert.Equal("unsupported-retained", view.GetProperty("outcome").GetString());
        Assert.Contains(view.GetProperty("limitations").EnumerateArray(), l => l.GetString() == "coverage-refused:historical-applicability-unresolved");
        Assert.Equal(before, UnsupportedFacts(h));
        Assert.Empty(h.Store.Reconciliations(h.Owner, series));
    }

    [Fact]
    public async Task Stage5_ExternalPresenceEstablishesPresenceWithoutOrderedHistoryOrAttributes()
    {
        await using var h = await UnsupportedHarness(); var series = Incomplete(h);
        await RegisterExternal(h, new ExternalEpisodeProposal(series, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic reviewed episode evidence"),
            "presence-of-unsupported");
        var before = UnsupportedFacts(h); var revision = h.Store.ReferenceSequence(h.Owner, series);
        var p = new ReconciliationProposal(series, [Map(900, "unresolved")], "Synthetic: episode presence reviewed; placeholder meaning unknown");
        var view = RJson(await Reconciler(h).Preview(h.Owner, p, default));
        Assert.Equal("episode-presence-established", view.GetProperty("outcome").GetString());
        Assert.Equal(new[] { "S01E07" }, view.GetProperty("presenceEpisodes").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("unavailable", view.GetProperty("orderedAcceptance").GetString());
        await Reconciler(h).Confirm(h.Owner, new(p, view.GetProperty("revision").GetString()!, "presence-reconciliation", true), default);
        var record = Assert.Single(h.Store.Reconciliations(h.Owner, series));
        var audit = JsonSerializer.Deserialize<ReconciliationAudit>(record.Body, HistoricalBaselines.Json)!;
        Assert.Equal("unsupported-retained", Assert.Single(audit.Rows).Outcome);
        Assert.Equal("sequence", audit.Representation.StoredIdentification);
        Assert.Equal(900, audit.Representation.BeginRow);
        Assert.Empty(audit.Representation.Rows.Single().Releases);
        Assert.True(audit.OriginalSourceVerified);
        // Nothing original changed; the state is still incomplete and ordered acceptance withheld.
        Assert.Equal(before, UnsupportedFacts(h));
        Assert.Equal(NativeHistoryState.Incomplete, h.Store.ReadHistoryState(h.Owner, series));
        Assert.Contains(h.Unified("Incomplete").Refusals, r => r.Code == "imported-history-unavailable");
        Assert.Empty(h.Store.EpisodeHistory(h.Owner, series, default));
        Assert.True(h.Store.ReferenceSequence(h.Owner, series) > revision);
        await h.Restart();
        Assert.Equal(record, Assert.Single(h.Store.Reconciliations(h.Owner, series)));
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "UPDATE native_historical_reconciliation SET outcome='coverage-established'"));
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "DELETE FROM native_historical_reconciliation"));
    }

    /// <summary>
    /// A separate positive fixture with genuinely sufficient original evidence: an untyped
    /// row whose own identifier, season and number all say S01E03 and whose release row holds
    /// quality, proper count, downloaded flag and title; and an untyped row S01E04 with no
    /// release row. This is not the unsupported-sequence fixture.
    /// </summary>
    private static async Task<(Harness H, string Series)> SufficientHarness()
    {
        var h = await Harness.Start(series: ["Seed", "Untyped"], yaml: "[Seed, Untyped]", import: false);
        h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_episodes VALUES(950,'S01E02',1,2,'ep',2);" +
            "INSERT INTO episode_releases VALUES(970,950,'720p hdtv h264',0,1,'Untyped.S01E02.720p.HDTV.x264-GRP','2020-01-01');" +
            "INSERT INTO series_episodes VALUES(951,'S01E03',1,3,NULL,2);" +
            "INSERT INTO episode_releases VALUES(971,951,'720p hdtv h264',0,1,'Untyped.S01E03.720p.HDTV.x264-GRP','2020-01-02');" +
            "INSERT INTO series_episodes VALUES(952,'S01E04',1,4,NULL,2);");
        Assert.Equal(LegacyImportOutcome.Partial, new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath).Outcome);
        var series = h.Store.ResolveSeries(h.Owner, "Untyped")!.Id;
        Assert.Equal(NativeHistoryState.Incomplete, h.Store.ReadHistoryState(h.Owner, series));
        return (h, series);
    }

    [Fact]
    public async Task Stage5_SufficientOriginalRowsEstablishMappingWithoutPromotingHistory()
    {
        var (h, series) = await SufficientHarness(); await using var _ = h;
        var native = h.Rows(h.State, "SELECT * FROM native_episode_history ORDER BY rowid");
        var source = h.Rows(h.Fixture.DatabasePath, "SELECT * FROM series_episodes ORDER BY id");
        var p = new ReconciliationProposal(series, [Map(951, "episode", "S01E03"), Map(952, "episode", "S01E04")], "Synthetic sufficient mapping");
        var view = RJson(await Reconciler(h).Preview(h.Owner, p, default));
        Assert.Equal("ordered-release-evidence", view.GetProperty("outcome").GetString());
        var rows = view.GetProperty("rows").EnumerateArray().ToDictionary(r => r.GetProperty("sourceRowId").GetInt64(), r => r.GetProperty("outcome").GetString());
        Assert.Equal("ordered-release-evidence", rows[951]);
        Assert.Equal("episode-identity-established", rows[952]);
        Assert.Equal("unsupported-retained", rows.GetValueOrDefault(950) ?? "unsupported-retained");
        await Reconciler(h).Confirm(h.Owner, new(p, view.GetProperty("revision").GetString()!, "sufficient", true), default);
        var audit = JsonSerializer.Deserialize<ReconciliationAudit>(Assert.Single(h.Store.Reconciliations(h.Owner, series)).Body, HistoricalBaselines.Json)!;
        // The release keeps only its digest; chronology stays unknown; no native release or Python id is made.
        Assert.Contains("acquisition-chronology", audit.Rows.Single(r => r.SourceRowId == 951).Unknown);
        Assert.Equal(64, audit.Representation.Rows.Single(r => r.Id == 951).Releases.Single().TitleDigest!.Length);
        Assert.Equal(native, h.Rows(h.State, "SELECT * FROM native_episode_history ORDER BY rowid"));
        Assert.Equal(source, h.Rows(h.Fixture.DatabasePath, "SELECT * FROM series_episodes ORDER BY id"));
        Assert.Equal(NativeHistoryState.Incomplete, h.Store.ReadHistoryState(h.Owner, series));
        Assert.Contains(h.Unified("Untyped").Refusals, r => r.Code == "imported-history-unavailable");
    }

    [Theory]
    [InlineData("contradicting-row", "contradictory")]
    [InlineData("conflicting-mappings", "contradictory")]
    [InlineData("unknown-row", "contradictory")]
    [InlineData("releases-not-an-acquisition", "contradictory")]
    [InlineData("source-changed", "mapping-insufficient")]
    public async Task Stage5_ContradictoryConflictingOrUnverifiedMappingsAreRefused(string problem, string outcome)
    {
        var (h, series) = await SufficientHarness(); await using var _ = h;
        ReconciliationMapping[] mappings = problem switch
        {
            "contradicting-row" => [Map(951, "episode", "S01E04")],
            "conflicting-mappings" => [Map(951, "episode", "S01E03"), Map(952, "episode", "S01E03")],
            "unknown-row" => [Map(12345, "episode", "S01E03")],
            "releases-not-an-acquisition" => [Map(951, HistoricalReconciliationService.NotAnAcquisition)],
            _ => [Map(951, "episode", "S01E03")]
        };
        if (problem == "source-changed") h.Sql(h.Fixture.DatabasePath, "INSERT INTO series VALUES(3,'Unrelated','unrelated','ep',NULL)");
        var p = new ReconciliationProposal(series, mappings, "Synthetic proposal");
        var view = RJson(await Reconciler(h).Preview(h.Owner, p, default));
        Assert.Equal(outcome, view.GetProperty("outcome").GetString());
        await Assert.ThrowsAsync<RecoveryProblem>(() => Reconciler(h).Confirm(h.Owner, new(p, view.GetProperty("revision").GetString()!, "refused", true), default));
        Assert.Empty(h.Store.Reconciliations(h.Owner, series));
    }

    [Theory]
    [InlineData("1x03")]
    [InlineData("S1E3")]
    [InlineData("1")]
    public async Task Stage5_InvalidCanonicalEpisodeIdentifiersAreRefusedAsInput(string episode)
    {
        var (h, series) = await SufficientHarness(); await using var _ = h;
        var error = await Assert.ThrowsAsync<RecoveryProblem>(() => Reconciler(h).Preview(h.Owner,
            new(series, [Map(951, "episode", episode)], "Synthetic proposal"), default));
        Assert.Equal(400, error.Status);
    }

    [Fact]
    public async Task Stage5_StaleConcurrentFrozenForeignOwnerUnpairedAndRolledBackReconciliationsWriteNothing()
    {
        var (h, series) = await SufficientHarness(); await using var _ = h;
        var p = new ReconciliationProposal(series, [Map(951, "episode", "S01E03")], "Synthetic sufficient mapping");
        var revision = RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!;
        // Stale: the native evidence moved after the preview.
        h.Store.AddSeriesAlias(h.Owner, series, "Untyped Alias");
        Assert.Equal("reconciliation-evidence-stale", (await Assert.ThrowsAsync<RecoveryProblem>(() =>
            Reconciler(h).Confirm(h.Owner, new(p, revision, "stale", true), default))).Message);
        revision = RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!;
        // Another owner cannot see the series.
        await Assert.ThrowsAsync<RecoveryProblem>(() => Reconciler(h).Preview("another-owner", p, default));
        // Rollback: a failure in the transaction leaves no record and no reference revision.
        var references = h.Store.ReferenceSequence(h.Owner, series);
        h.Sql(h.State, "CREATE TRIGGER fixture_reference_failure BEFORE INSERT ON native_reference_revision BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => Reconciler(h).Confirm(h.Owner, new(p, revision, "rollback", true), default));
        Assert.Empty(h.Store.Reconciliations(h.Owner, series));
        Assert.Equal(references, h.Store.ReferenceSequence(h.Owner, series));
        h.Sql(h.State, "DROP TRIGGER fixture_reference_failure");
        // Concurrent identical confirmations make one record.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Reconciler(h).Confirm(h.Owner, new(p, revision, "concurrent", true), default)));
        Assert.Single(h.Store.Reconciliations(h.Owner, series));
        // The same request id with another proposal is refused.
        await Assert.ThrowsAsync<RecoveryProblem>(() => Reconciler(h).Confirm(h.Owner,
            new(p with { Reason = "Other reason" }, revision, "concurrent", true), default));
        // Frozen series and unpaired stores refuse before anything is written.
        FreezeAsEarlierBuild(h, series);
        var frozen = RJson(await Reconciler(h).Preview(h.Owner, p, default));
        Assert.Contains("authority-protected", frozen.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));
        Unpair(h);
        Assert.Equal("baseline-database-unpaired", (await Assert.ThrowsAsync<RecoveryProblem>(() => Reconciler(h).Preview(h.Owner, p, default))).Message);
        Assert.Single(h.Store.Reconciliations(h.Owner, series));
    }

    [Fact]
    public async Task Stage5_ReconciliationLeavesLegacyAcceptanceUnchanged()
    {
        var titles = new[] { "Incomplete.S01E08.720p.HDTV.x264-GROUP", "Untyped.S01E05.720p.HDTV.x264-GROUP" };
        static string[] Decisions(JsonElement run) => [.. run.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("status").GetString() + "|" + e.GetProperty("reason").GetString())];
        await using var plain = await UnsupportedHarness();
        var expected = Decisions(await plain.Run(titles));
        await using var h = await UnsupportedHarness(); var series = Incomplete(h);
        await RegisterExternal(h, new ExternalEpisodeProposal(series, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic reviewed episode evidence"), "presence");
        var p = new ReconciliationProposal(series, [Map(900, "unresolved")], "Synthetic reconciliation");
        await Reconciler(h).Confirm(h.Owner, new(p, RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!, "legacy", true), default);
        Assert.Equal(expected, Decisions(await h.Run(titles)));
    }

    // ---------------- Baseline supersession ----------------

    private static async Task<(Harness H, BaselineProposal P)> ChallengedBaseline(bool reassess = true)
    {
        var (h, p) = await EstablishedBaseline();
        ChangeConfiguration(h);
        if (reassess) await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        return (h, p);
    }

    private static SupersessionProposal Supersede(Harness h, BaselineProposal replacement) => new(replacement.SeriesId,
        h.Store.BaselineHead(h.Owner, replacement.SeriesId)!.Id, replacement, "Synthetic replacement after a reviewed configuration change",
        ["The configuration change was reviewed; the replacement is assessed against the current configuration"]);

    [Fact]
    public async Task Stage5_SupersessionPreservesTheOriginalAuditAndChallengesAndMakesOnlyTheReplacementCurrent()
    {
        var (h, p) = await ChallengedBaseline(); await using var _ = h;
        var original = h.Store.Baseline(h.Owner, p.SeriesId)!; var challenges = h.Store.BaselineInvalidations(h.Owner, p.SeriesId);
        Assert.NotEmpty(challenges);
        var before = RegistrationFacts(h);
        var s = Supersede(h, p);
        var view = RJson(await Baselines(h).PreviewSupersession(h.Owner, s, default));
        Assert.Empty(view.GetProperty("refusals").EnumerateArray());
        await Baselines(h).ConfirmSupersession(h.Owner, new(s, view.GetProperty("revision").GetString()!, "supersede-1", true), default);
        var chain = h.Store.BaselineChain(h.Owner, p.SeriesId);
        Assert.Equal(2, chain.Length);
        Assert.Equal(original, h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Equal(challenges, chain[0].Invalidations);
        Assert.Empty(chain[1].Invalidations);
        Assert.Equal(chain[1].Baseline, h.Store.BaselineHead(h.Owner, p.SeriesId));
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Equal(NativeHistoryState.InitializedEmpty, h.Store.ReadHistoryState(h.Owner, p.SeriesId));
        // Repeating the same request is idempotent; a second supersession of the old head is impossible.
        await Baselines(h).ConfirmSupersession(h.Owner, new(s, view.GetProperty("revision").GetString()!, "supersede-1", true), default);
        Assert.Equal(2, h.Store.BaselineChain(h.Owner, p.SeriesId).Length);
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "DELETE FROM native_baseline_supersession"));
        // A later challenge applies to the replacement only; the restored old configuration revives nothing.
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("\n# synthetic context change\n", ""));
        Assert.Equal("baseline-context-changed", HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        chain = h.Store.BaselineChain(h.Owner, p.SeriesId);
        Assert.Equal(challenges, chain[0].Invalidations);
        Assert.NotEmpty(chain[1].Invalidations);
        await h.Restart();
        Assert.Equal("baseline-inapplicable", HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
    }

    [Theory]
    [InlineData("identical-after-restore", "supersession-identical-interpretation")]
    [InlineData("not-required", "supersession-not-required")]
    [InlineData("challenge-not-recorded", "supersession-challenge-not-recorded")]
    [InlineData("known-prior-acquisition", "prior-or-uncertain-acquisition")]
    [InlineData("external-evidence", "external-history-requires-review")]
    [InlineData("stale-head", "supersession-stale")]
    public async Task Stage5_ContradictoryOrUnjustifiedReplacementsAreRefused(string problem, string refusal)
    {
        var (h, p) = await EstablishedBaseline(); await using var _ = h;
        var original = File.ReadAllText(h.Fixture.YamlPath);
        var replacement = p;
        switch (problem)
        {
            case "identical-after-restore":
                ChangeConfiguration(h); await Baselines(h).Reassess(h.Owner, p.SeriesId, default); File.WriteAllText(h.Fixture.YamlPath, original); break;
            case "not-required": break;
            case "challenge-not-recorded": ChangeConfiguration(h); break;
            case "known-prior-acquisition":
                ChangeConfiguration(h); await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
                var later = DateTimeOffset.Parse("2026-01-15T11:00:02Z");
                replacement = p with { Cutoff = later, Coverage = p.Coverage.Select(c => c with { Through = later }).ToArray() }; break;
            case "external-evidence": await RegisterExternal(h, ExternalInput(h), "challenging-presence"); break;
            case "stale-head": ChangeConfiguration(h); await Baselines(h).Reassess(h.Owner, p.SeriesId, default); break;
        }
        var s = Supersede(h, replacement);
        if (problem == "stale-head") s = s with { Supersedes = "HBnot-the-current-member" };
        var view = RJson(await Baselines(h).PreviewSupersession(h.Owner, s, default));
        Assert.Contains(refusal, view.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));
        await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).ConfirmSupersession(h.Owner, new(s, view.GetProperty("revision").GetString()!, "refused", true), default));
        Assert.Single(h.Store.BaselineChain(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task Stage5_ConcurrentStaleAndRolledBackSupersessionsLeaveOneCurrentBaseline()
    {
        var (h, p) = await ChallengedBaseline(); await using var _ = h;
        var s = Supersede(h, p);
        var revision = RJson(await Baselines(h).PreviewSupersession(h.Owner, s, default)).GetProperty("revision").GetString()!;
        h.Sql(h.State, "CREATE TRIGGER fixture_supersession_failure BEFORE INSERT ON native_baseline_supersession BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => Baselines(h).ConfirmSupersession(h.Owner, new(s, revision, "rollback", true), default));
        Assert.Single(h.Store.BaselineChain(h.Owner, p.SeriesId));
        h.Sql(h.State, "DROP TRIGGER fixture_supersession_failure");
        // A preview made before the evidence moved is stale.
        h.Store.AddSeriesAlias(h.Owner, h.Store.ResolveSeries(h.Owner, "Seed")!.Id, "Seed Alias");
        Assert.Equal("supersession-evidence-stale", (await Assert.ThrowsAsync<RecoveryProblem>(() =>
            Baselines(h).ConfirmSupersession(h.Owner, new(s, revision, "stale", true), default))).Message);
        revision = RJson(await Baselines(h).PreviewSupersession(h.Owner, s, default)).GetProperty("revision").GetString()!;
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            try { await Baselines(h).ConfirmSupersession(h.Owner, new(s, revision, "concurrent-" + i, true), default); return true; }
            catch (RecoveryProblem) { return false; }
        }));
        Assert.Equal(1, attempts.Count(a => a));
        Assert.Equal(2, h.Store.BaselineChain(h.Owner, p.SeriesId).Length);
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "UPDATE native_baseline_supersession SET body='{}'"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Stage5_VersionTenMigrationIsTransactionalAndRestartable(int failAt)
    {
        using var fixture = new ApiFixture(); using var db = new SqliteConnection($"Data Source={Path.Combine(fixture.DirectoryPath, "reconciliation-migration.sqlite")};Pooling=False"); db.Open();
        foreach (var step in NativeStateSchema.Steps.Where(s => s.Version <= 10))
            foreach (var sql in step.Statements) { using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        using (var c = db.CreateCommand()) { c.CommandText = "INSERT INTO native_schema_meta VALUES(1,10,'2026-01-01'); INSERT INTO native_series VALUES('old','owner','Old','old','auto',NULL,'discovered','incomplete','legacy-import','2026-01-01','2026-01-01')"; c.ExecuteNonQuery(); }
        Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, i => { if (i == failAt) throw new IOException("fixture"); }));
        Assert.Equal(10, NativeStateMigrator.ReadVersion(db));
        using (var c = db.CreateCommand()) { c.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name IN ('native_historical_reconciliation','native_reference_revision')"; Assert.Equal(0L, c.ExecuteScalar()); }
        NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow); Assert.Equal(NativeStateSchema.CurrentVersion, NativeStateMigrator.ReadVersion(db));
        using (var c = db.CreateCommand()) { c.CommandText = "SELECT history_state FROM native_series WHERE id='old'"; Assert.Equal("incomplete", c.ExecuteScalar()); }
    }
}
