using System.Text.Json;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    private static ExternalEvidenceService External(Harness h) => h.Factory.Services.GetRequiredService<ExternalEvidenceService>();
    private static ExternalEpisodeProposal ExternalInput(Harness h, string episode = "S01E07") => new(
        h.Store.ResolveSeries(h.Owner, "Fresh")!.Id, episode, "operator-presence", "synthetic-external-library",
        "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic reviewed episode evidence");
    private static string Rev(object preview) => JsonSerializer.SerializeToElement(preview).GetProperty("revision").GetString()!;
    private static async Task RegisterExternal(Harness h, ExternalEpisodeProposal p, string request = "external-fixture") =>
        await External(h).Confirm(h.Owner, new(p, Rev(await External(h).Preview(h.Owner, p, default)), request, true), default);
    private static string Mount(Harness h)
    {
        var directory = Path.Combine(h.Fixture.DirectoryPath, "synthetic-media"); Directory.CreateDirectory(directory);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true", "exists_series: /synthetic-media, transmission: true"));
        h.Factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_SERIES_MOUNTS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["/synthetic-media"] = directory });
        return directory;
    }

    [Fact]
    public async Task Stage4_OperatorPresenceRetainsUnknownAttributesAndChallengesBaselineAtomically()
    {
        await using var h = await BaselineHarness(); var baseline = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(baseline, await PreviewBaseline(h, baseline), "baseline-before-external", true), default);
        var audit = h.Store.Baseline(h.Owner, baseline.SeriesId); var facts = RegistrationFacts(h);
        var p = ExternalInput(h); await RegisterExternal(h, p);
        var item = Assert.Single(h.Store.ExternalEvidence(h.Owner, p.SeriesId));
        Assert.Null(item.Quality); Assert.Null(item.ProperCount); Assert.Null(item.Acquired);
        Assert.Equal("operator-presence", item.Kind);
        Assert.Contains("operator-attested", item.Body);
        Assert.Equal(audit, h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        Assert.Equal(facts, RegistrationFacts(h));
        Assert.Throws<SqliteException>(() => h.Sql(h.State, "DELETE FROM native_external_episode_evidence"));
        Assert.Contains(h.Unified("Fresh").Refusals, r => r.Code == "external-episode-evidence-unordered");
        await h.Restart();
        Assert.Equal(item, Assert.Single(h.Store.ExternalEvidence(h.Owner, p.SeriesId)));
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task Stage4_DuplicateConcurrentConfirmationDoesNotDuplicateEvidenceOrAcquisitionFacts()
    {
        await using var h = await BaselineHarness(); var p = ExternalInput(h); var before = RegistrationFacts(h);
        var c = new ExternalEpisodeConfirmation(p, Rev(await External(h).Preview(h.Owner, p, default)), "concurrent-presence", true);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => External(h).Confirm(h.Owner, c, default)));
        Assert.Single(h.Store.ExternalEvidence(h.Owner, p.SeriesId)); Assert.Equal(before, RegistrationFacts(h));
        var facts = (JsonElement)h.Factory.Services.GetRequiredService<HistoricalFacts>().Read(h.Owner, p.SeriesId, default);
        Assert.Equal(1, facts.GetProperty("confirmedApplicationHandoffs").GetInt32());
        var external = Assert.Single(facts.GetProperty("externalEpisodeEvidence").EnumerateArray());
        Assert.False(external.GetProperty("orderedRelease").GetBoolean());
        Assert.Equal("operator-attested", external.GetProperty("attributeBasis").GetString());
    }

    [Fact]
    public async Task Stage4_ExternalEvidenceAndBaselineChallengeRollBackTogether()
    {
        await using var h = await BaselineHarness(); var b = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(b, await PreviewBaseline(h, b), "transaction-baseline", true), default);
        var p = ExternalInput(h); var revision = Rev(await External(h).Preview(h.Owner, p, default));
        h.Sql(h.State, "CREATE TRIGGER external_failure BEFORE INSERT ON native_baseline_invalidation BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => External(h).Confirm(h.Owner, new(p, revision, "rollback-external", true), default));
        Assert.Empty(h.Store.ExternalEvidence(h.Owner, p.SeriesId)); Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        h.Sql(h.State, "DROP TRIGGER external_failure");
        await External(h).Confirm(h.Owner, new(p, revision, "rollback-external", true), default);
    }

    [Fact]
    public async Task Stage4_StatusAssertionsPreserveOriginalFactsAndNeverResurrectBaseline()
    {
        await using var h = await BaselineHarness(); var b = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(b, await PreviewBaseline(h, b), "status-baseline", true), default);
        var p = ExternalInput(h); await RegisterExternal(h, p);
        var item = Assert.Single(h.Store.ExternalEvidence(h.Owner, p.SeriesId));
        var statuses = h.Store.ExternalStatuses(h.Owner, p.SeriesId);
        var input = new ExternalStatusProposal(p.SeriesId, item.Id, "withdrawn", null, "Operator withdraws the earlier presence assertion; original evidence retained",
            HistoricalBaselines.Hash(new { record = item, statuses }), "withdraw-fixture", true);
        await External(h).ChangeStatus(h.Owner, input, default); await External(h).ChangeStatus(h.Owner, input, default);
        Assert.Single(h.Store.ExternalStatuses(h.Owner, p.SeriesId));
        Assert.Equal(item, Assert.Single(h.Store.ExternalEvidence(h.Owner, p.SeriesId)));
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task Stage4_FilesystemObservationUsesOnlyUnambiguousMediaFilesAndUnknownReleaseAttributes()
    {
        await using var h = await BaselineHarness(); var mount = Mount(h); var series = ExternalInput(h).SeriesId;
        File.WriteAllText(Path.Combine(mount, "Fresh.S01E07.1080p.WEB-DL.x264.mkv"), "synthetic media metadata fixture");
        File.WriteAllText(Path.Combine(mount, "Fresh.S01E08E09.720p.HDTV.x264.mkv"), "synthetic ambiguous episode fixture");
        Directory.CreateDirectory(Path.Combine(mount, "Fresh.S01E10.mkv")); // Not a media file.
        var proposal = new FilesystemEvidenceProposal(series, "T1");
        var preview = JsonSerializer.SerializeToElement(await External(h).PreviewFilesystem(h.Owner, proposal, default));
        Assert.Equal(new[] { "S01E07" }, preview.GetProperty("episodes").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.NotEmpty(preview.GetProperty("gaps").EnumerateArray());
        var before = RegistrationFacts(h);
        await External(h).ConfirmFilesystem(h.Owner, new(proposal, preview.GetProperty("revision").GetString()!, "filesystem-fixture", true), default);
        var item = Assert.Single(h.Store.ExternalEvidence(h.Owner, series));
        Assert.Equal("filesystem-presence", item.Kind); Assert.Null(item.Quality); Assert.Null(item.ProperCount); Assert.Null(item.Acquired);
        Assert.NotNull(item.Fingerprint); Assert.Equal(before, RegistrationFacts(h));
    }

    [Fact]
    public async Task Stage4_EmptyOrUnavailableFilesystemDoesNotEstablishHistoricalAbsence()
    {
        await using var h = await BaselineHarness(); var mount = Mount(h); var p = new FilesystemEvidenceProposal(ExternalInput(h).SeriesId, "T1");
        var preview = JsonSerializer.SerializeToElement(await External(h).PreviewFilesystem(h.Owner, p, default));
        Assert.Empty(preview.GetProperty("episodes").EnumerateArray());
        Assert.False(preview.GetProperty("historicalAbsenceEstablished").GetBoolean());
        await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).ConfirmFilesystem(h.Owner, new(p, preview.GetProperty("revision").GetString()!, "empty", true), default));
        Directory.Delete(mount);
        var unavailable = await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).PreviewFilesystem(h.Owner, p, default));
        Assert.Contains("filesystem", unavailable.Message); Assert.Empty(h.Store.ExternalEvidence(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task Stage4_ChangedInventoryOrMappingRefusesStaleConfirmation()
    {
        await using var h = await BaselineHarness(); var mount = Mount(h); var p = new FilesystemEvidenceProposal(ExternalInput(h).SeriesId, "T1");
        File.WriteAllText(Path.Combine(mount, "Fresh.S01E01.mkv"), "synthetic");
        var preview = await External(h).PreviewFilesystem(h.Owner, p, default);
        File.WriteAllText(Path.Combine(mount, "Fresh.S01E02.mkv"), "synthetic");
        await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).ConfirmFilesystem(h.Owner, new(p, Rev(preview), "stale-inventory", true), default));
        Assert.Empty(h.Store.ExternalEvidence(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task Stage4_PathTraversalAndCancelledScansAreRefusedWithoutWrites()
    {
        await using var h = await BaselineHarness(); var mount = Mount(h); var p = new FilesystemEvidenceProposal(ExternalInput(h).SeriesId, "T1");
        h.Factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_SERIES_MOUNTS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["/synthetic-media"] = Path.Combine(mount, "..", "elsewhere") });
        await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).PreviewFilesystem(h.Owner, p, default));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => External(h).PreviewFilesystem(h.Owner, p, cancelled.Token));
        Assert.Empty(h.Store.ExternalEvidence(h.Owner, p.SeriesId));
    }

    [Theory]
    [InlineData("episode")]
    [InlineData("time")]
    [InlineData("proper")]
    [InlineData("owner")]
    [InlineData("freeze")]
    public async Task Stage4_InvalidOrUnverifiedAttributesAndUnsafeScopesAreRefused(string problem)
    {
        await using var h = await BaselineHarness(); var p = ExternalInput(h);
        if (problem == "episode") p = p with { Episode = "1" };
        if (problem == "time") p = p with { Acquired = DateTimeOffset.Parse("2020-01-01T00:00:00Z") };
        if (problem == "proper") p = p with { ProperCount = -1 };
        if (problem == "owner") p = p with { SeriesId = "foreign-owner-series" };
        if (problem == "freeze") FreezeAsEarlierBuild(h, p.SeriesId);
        await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).Preview(h.Owner, p, default));
        Assert.Empty(h.Store.ExternalEvidence(h.Owner, ExternalInput(h).SeriesId));
    }

    [Fact]
    public async Task Stage4_PresenceDoesNotRepairUnsupportedHistoryOrChangeLegacyAcceptance()
    {
        await using var h = await RegistrationHarness("[{Fresh: {identified_by: ep}}, Incomplete]");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var unsupported = h.Store.ResolveSeries(h.Owner, "Incomplete")!;
        await RegisterExternal(h, ExternalInput(h) with { SeriesId = unsupported.Id }, "unsupported-presence");
        Assert.Equal(unsupported, h.Store.GetSeries(h.Owner, unsupported.Id));
        await RegisterExternal(h, ExternalInput(h, "S01E01"), "fresh-presence");
        var executed = await h.Run(["Fresh.S01E01.720p.HDTV.x264-GROUP"]);
        Assert.Equal("submitted", executed.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal(NativeHistoryState.None, h.Store.ResolveSeries(h.Owner, "Fresh")!.HistoryState);
        Assert.Equal(NativeHistoryState.Incomplete, h.Store.ResolveSeries(h.Owner, "Incomplete")!.HistoryState);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Stage4_VersionNineMigrationIsTransactionalAndRestartable(int failAt)
    {
        using var fixture = new ApiFixture(); using var db = new SqliteConnection($"Data Source={Path.Combine(fixture.DirectoryPath, "external-migration.sqlite")};Pooling=False"); db.Open();
        foreach (var step in NativeStateSchema.Steps.Where(s => s.Version <= 9))
            foreach (var sql in step.Statements) { using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        using (var c = db.CreateCommand()) { c.CommandText = "INSERT INTO native_schema_meta VALUES(1,9,'2026-01-01')"; c.ExecuteNonQuery(); }
        Assert.Throws<IOException>(() => NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow, i => { if (i == failAt) throw new IOException("fixture"); }));
        Assert.Equal(9, NativeStateMigrator.ReadVersion(db));
        using (var c = db.CreateCommand()) { c.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='native_external_episode_evidence'"; Assert.Equal(0L, c.ExecuteScalar()); }
        NativeStateMigrator.Apply(db, DateTimeOffset.UtcNow); Assert.Equal(NativeStateSchema.CurrentVersion, NativeStateMigrator.ReadVersion(db));
    }
}
