using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Series;
using FlexGet.Api.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    private const string RegistrationPath = "/api/management/native-series/registration";
    private sealed class RegistrationClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-01-15T12:00:00Z");
    }

    private static void GrantRegistration(Harness h) => h.Factory.Services.GetRequiredService<IConfiguration>()[SeriesImportOperators.Setting] =
        JsonSerializer.Serialize(new[] { h.Owner });

    private static async Task<string> RegistrationDigest(Harness h)
    {
        var view = await h.Client.GetFromJsonAsync<JsonElement>(RegistrationPath);
        return view.GetProperty("configurationDigest").GetString()!;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> RegisterIdentity(Harness h, string name, string? digest = null, bool confirm = true)
    {
        using var response = await h.Client.PostAsJsonAsync(RegistrationPath,
            new { name, configurationDigest = digest ?? await RegistrationDigest(h), confirm });
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    private static async Task<Harness> RegistrationHarness(string yaml = "[Fresh, Incomplete]", string? tasks = null, FlexGet.Api.Recovery.IHistoricalTechnicalCoverage? technical = null,
        Dictionary<string, string>? settings = null, string[]? python = null, string extraSql = "")
    {
        var h = await Harness.Start(series: python ?? ["Seed", "Incomplete"], yaml: yaml, import: false, tasks: tasks, settings: settings,
            services: s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(new RegistrationClock());
                if (technical is not null) { s.RemoveAll<FlexGet.Api.Recovery.IHistoricalTechnicalCoverage>(); s.AddSingleton(technical); } });
        Assert.True(Pairing(h).Verify().Paired);
        // Deterministic unsupported source: begin identifier 1 contradicts stored number 2.
        h.Sql(h.Fixture.DatabasePath, "UPDATE series SET identified_by='sequence',begin_episode_id=900 WHERE id=2;" +
            "INSERT INTO series_episodes VALUES(900,'1',0,2,'sequence',2);" + extraSql);
        Assert.Equal(LegacyImportOutcome.Partial, new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath).Outcome);
        GrantRegistration(h);
        return h;
    }

    /// <summary>Fixed names, release attributes, execution IDs and clock; no production data.</summary>
    private static void SeedRegistrationActivity(Harness h, bool classifyHistoricalManual = false, bool includeHistoricalManual = true)
    {
        const string execution = "fixture-confirmed-task", manual = "fixture-old-manual";
        var first = "Fresh.S01E07.1080p.WEB-DL.H264-GROUP";
        var second = "Fresh.S01E07.720p.WEB-DL.H264-GROUP";
        var d1 = Sha(first); var d2 = Sha(second);
        h.Outbox.RecordDiscoveries(h.Owner, execution,
        [new("E4", new("Fresh", null, "S01E07", "1080p webdl h264", 0, d1), null, null),
         new("E5", new("Fresh", null, "S01E07", "720p webdl h264", 0, d2), null, null)]);
        var receipt = JsonSerializer.Serialize(new ExecutionRecord(execution, "fixture_task", "source-fixture", "execute", "completed",
            DateTimeOffset.Parse("2026-01-15T11:00:00Z"), DateTimeOffset.Parse("2026-01-15T11:00:02Z"),
            [new("E4", first, "accepted", "submitted", "transmission-confirmed", new string('a', 40), 1, 1),
             new("E5", second, "rejected", "filtered-out", "SeriesLowerCandidate")], Origin: "task"));
        var oldReceipt = JsonSerializer.Serialize(new ExecutionRecord(manual, "Manual add", "older-source", "execute", "completed",
            DateTimeOffset.Parse("2025-12-01T11:00:00Z"), DateTimeOffset.Parse("2025-12-01T11:00:01Z"),
            [new("E1", "Incomplete", "accepted", "submitted", "transmission-confirmed", new string('b', 40), 2, 1, Manual: classifyHistoricalManual ?
                new("SeriesEpisode", "SeriesEpisode", "Incomplete", "Incomplete", 1, 7, null, "1080p webdl h264", "high", "synthetic classifier", "Series", false, "torrent-metadata") : null)], Origin: "manual"));
        var manualReceiptSql = includeHistoricalManual ? $"INSERT INTO execution_safety_receipts VALUES('{manual}','{h.Owner}','{oldReceipt}','2025-12-01T11:00:00Z');" : "";
        var manualPredatingSql = includeHistoricalManual ? $"INSERT INTO release_observation_predating VALUES('{manual}');" : "";
        var manualReservationSql = includeHistoricalManual ? $"INSERT INTO submission_reservations VALUES('fixture-old-reservation','{manual}','E1','{new string('b', 40)}','fixture-endpoint');" : "";
        h.Sql(h.Ledger, $"""
            INSERT INTO execution_safety_receipts VALUES('{execution}','{h.Owner}','{receipt}','2026-01-15T11:00:00Z');
            {manualReceiptSql}
            {manualPredatingSql}
            INSERT INTO submission_intents(sequence,execution_id,entry_id,owner,kind,configured_series,canonical_series,
              episode,quality,proper_count,title_digest,endpoint,hash,state,provenance,created,resolved)
            VALUES(3,'{execution}','E4','{h.Owner}','task','Fresh',NULL,'S01E07','1080p webdl h264',0,'{d1}',
              'fixture-endpoint','{new string('a', 40)}','handed-off','added','2026-01-15T11:00:01Z','2026-01-15T11:00:02Z');
            INSERT INTO submission_reservations VALUES('fixture-hash-reservation','{execution}','E4','{new string('a', 40)}','fixture-endpoint');
            INSERT INTO submission_reservations VALUES('fixture-episode-reservation','{execution}','E4','{new string('a', 40)}','fixture-endpoint');
            {manualReservationSql}
            """);
        var observations = h.Outbox.Observations(h.Owner, 0, 100);
        foreach (var observation in observations)
            h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("observed", execution, observation.EntryId, observation.Sequence,
                "Fresh", null, "S01E07", observation.Release.Quality, 0, observation.Release.TitleDigest));
        h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId,
            new("handed-off", execution, "E4", 3, "Fresh", null, "S01E07", "1080p webdl h264", 0, d1, "added"));
    }

    private static string[] RegistrationFacts(Harness h) =>
        new[] { "native_release_event", "native_event_checkpoint", "native_episode_history", "native_season_history",
            "native_import_runs", "native_import_series", "native_import_conflicts", "native_series_authority", "native_series_source",
            "native_history_ordering", "native_release_occurrence", "native_release_title", "native_source_generation", "native_store_identity" }
        .SelectMany(t => h.Rows(h.State, $"SELECT * FROM {t} ORDER BY rowid").Select(r => t + ":" + r))
        .Concat(new[] { "executions", "execution_safety_receipts", "submission_intents", "submission_reservations", "episode_proper_claims",
            "release_observations", "release_observation_batches", "release_observation_predating", "recovered_intents", "recovery_dispositions",
            "authority_records", "authority_claims", "authority_pending", "installation_pairing" }
            .Where(t => h.Rows(h.Ledger, $"SELECT name FROM sqlite_master WHERE type='table' AND name='{t}'").Length != 0)
            .SelectMany(t => h.Rows(h.Ledger, $"SELECT * FROM {t} ORDER BY rowid").Select(r => t + ":" + r))).ToArray();

    [Fact]
    public async Task Registration_PreservesTheProductionShapedEvidenceWithoutReplayOrBaseline()
    {
        await using var h = await RegistrationHarness();
        SeedRegistrationActivity(h);
        var before = RegistrationFacts(h);
        var checkpoint = h.Store.ObservationCheckpoint(h.Owner, h.Outbox.ReleaseLedgerId);
        Assert.Equal(2, checkpoint);
        Assert.Equal(3, h.Rows(h.State, "SELECT * FROM native_release_event WHERE series_id IS NULL").Length);
        var result = await RegisterIdentity(h, "Fresh");
        Assert.Equal(HttpStatusCode.OK, result.Status);
        var fresh = h.Store.ResolveSeries(h.Owner, "Fresh")!;
        Assert.Equal(NativeHistoryState.None, fresh.HistoryState);
        Assert.Equal(NativeSeriesLifecycle.Discovered, fresh.Lifecycle);
        Assert.Equal("auto", fresh.Identification);
        Assert.Null(fresh.BeginIdentifier);
        Assert.Equal("configured", fresh.Origin);
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Empty(h.Daemon.Calls);
        Assert.Equal(0, h.Acquirer.Calls);
        var refusals = h.Unified("Fresh").Refusals;
        Assert.Contains(refusals, r => r.Code == "imported-history-unavailable");
        Assert.DoesNotContain(refusals, r => r.Code is "handoff-without-discovery" or "handoff-not-projected" or "discovery-not-projected");
        Assert.Throws<NativeSeriesConflictException>(() => h.Store.SetSeriesLifecycle(h.Owner, fresh.Id, NativeSeriesLifecycle.Active));
        Grant(h);
        Assert.False(result.Body.GetProperty("historicalCompletenessChanged").GetBoolean());
        Assert.False(result.Body.TryGetProperty("nativeAuthority", out var removedAuthority));
        Assert.Equal(new[] { "fixture_task" }, h.Store.SeriesTasks(h.Owner, fresh.Id));
        var identityRows = h.Rows(h.State, "SELECT * FROM native_series ORDER BY id");
        var revision = h.Rows(h.State, "SELECT * FROM native_evidence_revision ORDER BY owner");
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        Assert.Equal(identityRows, h.Rows(h.State, "SELECT * FROM native_series ORDER BY id"));
        Assert.Equal(revision, h.Rows(h.State, "SELECT * FROM native_evidence_revision ORDER BY owner"));
        Assert.Equal(before, RegistrationFacts(h));
    }

    [Fact]
    public async Task Registration_ReusesIncompleteIdentityAndDoesNotInventOldManualEvidence()
    {
        await using var h = await RegistrationHarness();
        SeedRegistrationActivity(h);
        var existing = h.Store.ResolveSeries(h.Owner, "Incomplete")!;
        Assert.Equal(NativeHistoryState.Incomplete, existing.HistoryState);
        Assert.Equal("auto", existing.Identification);
        var before = RegistrationFacts(h);
        var report = Assert.Single(h.Rows(h.State, "SELECT report FROM native_import_runs"));
        Assert.Contains("malformed-episode", report);
        Assert.Contains("unsupported-begin-episode", report);
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Incomplete")).Status);
        Assert.Equal(existing, h.Store.GetSeries(h.Owner, existing.Id));
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Empty(h.Rows(h.Ledger, "SELECT * FROM submission_intents WHERE execution_id='fixture-old-manual'"));
        Assert.Empty(h.Rows(h.State, "SELECT * FROM native_release_event WHERE execution_id='fixture-old-manual'"));
    }

    [Fact]
    public async Task Registration_ReusesCompleteImportedIdentityWithoutChangingItsProvenance()
    {
        await using var h = await RegistrationHarness("[Seed]");
        var existing = h.Store.ResolveSeries(h.Owner, "Seed")!;
        Assert.Equal(NativeHistoryState.Complete, existing.HistoryState);
        var facts = RegistrationFacts(h);
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Seed")).Status);
        Assert.Equal(existing, h.Store.GetSeries(h.Owner, existing.Id));
        Assert.Equal(facts, RegistrationFacts(h));
    }

    [Fact]
    public async Task Registration_ConcurrentRequestsCreateOneIdentityAndAssociateEveryTask()
    {
        await using var h = await RegistrationHarness(tasks:
            "tasks: {one: {template: base}, two: {template: base}}");
        var digest = await RegistrationDigest(h);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => RegisterIdentity(h, "Fresh", digest)));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        var ids = results.Select(r => r.Body.GetProperty("seriesId").GetString()).Distinct().ToArray();
        Assert.Single(ids);
        Assert.Single(h.Rows(h.State, "SELECT id FROM native_series WHERE normalized_name='fresh'"));
        Assert.Equal(new[] { "one", "two" }, h.Store.SeriesTasks(h.Owner, ids[0]!));
    }

    [Theory]
    [InlineData("[{Fresh: {alternate_name: Other}}, Other]")]
    [InlineData("[{Fresh: {alternate_name: Incomplete}}]")]
    public async Task Registration_RefusesAmbiguousCanonicalOrAliasConfiguration(string yaml)
    {
        await using var h = await RegistrationHarness(yaml);
        var before = h.Rows(h.State, "SELECT * FROM native_series ORDER BY id");
        var result = await RegisterIdentity(h, "Fresh");
        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        Assert.Equal("native-registration-identity-ambiguous", result.Body.GetProperty("error").GetString());
        Assert.Equal(before, h.Rows(h.State, "SELECT * FROM native_series ORDER BY id"));
    }

    [Fact]
    public async Task Registration_ExistingNativeAliasResolvesToTheSameUnchangedIdentity()
    {
        await using var h = await RegistrationHarness("[Alias]");
        var seed = h.Store.ResolveSeries(h.Owner, "Seed")!;
        h.Store.AddSeriesAlias(h.Owner, seed.Id, "Alias");
        var before = h.Store.GetSeries(h.Owner, seed.Id);
        var result = await RegisterIdentity(h, "Alias");
        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(seed.Id, result.Body.GetProperty("seriesId").GetString());
        Assert.Equal(before, h.Store.GetSeries(h.Owner, seed.Id));
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("claim")]
    [InlineData("authority")]
    [InlineData("pending")]
    [InlineData("orphan")]
    [InlineData("unpaired")]
    [InlineData("contradictory")]
    public async Task Registration_RespectsAuthorityAndPairingProtections(string protection)
    {
        await using var h = await RegistrationHarness("[Seed]");
        var id = h.Store.ResolveSeries(h.Owner, "Seed")!.Id;
        // Only old-store compatibility cases have these obsolete tables in S2A.
        if (protection is "claim" or "authority" or "pending")
            h.Sql(h.Ledger, "CREATE TABLE authority_claims(name TEXT,owner TEXT,series_id TEXT,source TEXT,claimed TEXT);" +
                "CREATE TABLE authority_records(owner TEXT,series_id TEXT,state TEXT,epoch INTEGER,name TEXT,names TEXT,request_id TEXT,updated TEXT);" +
                "CREATE TABLE authority_pending(request_id TEXT,owner TEXT,series_id TEXT,action TEXT,previous TEXT,target TEXT,epoch INTEGER,step INTEGER,phase TEXT,operator TEXT,digest TEXT,body TEXT,created TEXT)");
        if (protection == "freeze") h.Sql(h.State, $"INSERT INTO native_series_freeze VALUES('{h.Owner}','{id}',1,'fixture','2026-01-01')");
        if (protection == "orphan") h.Sql(h.State, $"INSERT INTO native_series_freeze VALUES('{h.Owner}','unknown-series',1,'fixture','2026-01-01')");
        if (protection == "claim") h.Sql(h.Ledger, $"INSERT INTO authority_claims VALUES('seed','{h.Owner}','{id}','fixture','2026-01-01')");
        if (protection == "authority") h.Sql(h.Ledger, $"INSERT INTO authority_records(owner,series_id,state,epoch,name,names,request_id,updated) VALUES('{h.Owner}','{id}','preparation',1,'Seed','[\"seed\"]','fixture','2026-01-01')");
        if (protection == "pending") h.Sql(h.Ledger, $"INSERT INTO authority_pending VALUES('fixture','{h.Owner}','{id}','prepare','legacy','preparation',1,1,'prepared','fixture','fixture','{{}}','2026-01-01')");
        if (protection == "unpaired") Without(h, h.Ledger, "installation_pairing", "DELETE FROM installation_pairing");
        if (protection == "contradictory") h.Sql(h.State, "UPDATE native_store_identity SET checkpoint=999");
        var before = RegistrationFacts(h);
        Assert.Equal(HttpStatusCode.Conflict, (await RegisterIdentity(h, "Seed")).Status);
        Assert.Equal(before, RegistrationFacts(h));
    }

    [Fact]
    public async Task Registration_TransactionFailureRollsBackIdentityTasksAndRevisionThenCanRecover()
    {
        await using var h = await RegistrationHarness();
        var before = h.Rows(h.State, "SELECT * FROM native_evidence_revision ORDER BY owner");
        h.Sql(h.State, "CREATE TRIGGER fixture_registration_failure BEFORE INSERT ON native_series_task BEGIN SELECT RAISE(ABORT,'PRIVATE_FAILURE'); END;");
        var result = await RegisterIdentity(h, "Fresh");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.Status);
        Assert.DoesNotContain("PRIVATE_FAILURE", result.Body.ToString());
        Assert.Null(h.Store.ResolveSeries(h.Owner, "Fresh"));
        Assert.Equal(before, h.Rows(h.State, "SELECT * FROM native_evidence_revision ORDER BY owner"));
        h.Sql(h.State, "DROP TRIGGER fixture_registration_failure");
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
    }

    [Fact]
    public async Task Registration_RejectsStaleUnconfirmedUnconfiguredAndUnauthorizedRequests()
    {
        await using var h = await RegistrationHarness();
        Assert.Equal(HttpStatusCode.Conflict, (await RegisterIdentity(h, "Fresh", new string('0', 64))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await RegisterIdentity(h, "Fresh", confirm: false)).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await RegisterIdentity(h, "Not configured")).Status);
        var digest = await RegistrationDigest(h);
        h.Factory.Services.GetRequiredService<IConfiguration>()[SeriesImportOperators.Setting] = "[]";
        using var response = await h.Client.PostAsJsonAsync(RegistrationPath, new { name = "Fresh", configurationDigest = digest, confirm = true });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(h.Store.ResolveSeries(h.Owner, "Fresh"));
    }

    [Fact]
    public async Task Registration_DoesNotChangeLegacyAcceptance()
    {
        await using var h = await RegistrationHarness("[{Fresh: {identified_by: ep}}]");
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var record = await h.Run(["Fresh.S01E01.720p.HDTV.x264-GROUP"]);
        Assert.Equal("submitted", record.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal(NativeHistoryState.None, h.Store.ResolveSeries(h.Owner, "Fresh")!.HistoryState);
    }

    [Fact]
    public async Task Registration_RejectsInvalidNormalizedDuplicatesWithoutAWrite()
    {
        await using var h = await RegistrationHarness("[Fresh, fresh]");
        using var preview = await h.Client.GetAsync(RegistrationPath);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, preview.StatusCode);
        var digest = Sha(File.ReadAllText(h.Fixture.YamlPath));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await RegisterIdentity(h, "Fresh", digest)).Status);
        Assert.Null(h.Store.ResolveSeries(h.Owner, "Fresh"));
    }

    [Fact]
    public async Task Registration_NormalizationIsIdempotentAndOwnersRemainSeparateWithoutPython()
    {
        await using var h = await RegistrationHarness("[Fresh.Show]");
        File.Delete(h.Fixture.DatabasePath);
        var digest = await RegistrationDigest(h);
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "fresh_show", digest)).Status);
        var first = h.Store.ResolveSeries(h.Owner, "Fresh Show")!;
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "FRESH/SHOW", digest)).Status);
        var service = h.Factory.Services.GetRequiredService<NativeSeriesRegistration>();
        await service.Register("another-owner", new("Fresh.Show", digest, true), default);
        var other = h.Store.ResolveSeries("another-owner", "Fresh Show")!;
        Assert.NotEqual(first.Id, other.Id);
        Assert.Equal(NativeHistoryState.None, other.HistoryState);
        Assert.Equal(first, h.Store.GetSeries(h.Owner, first.Id));
    }

    [Theory]
    [InlineData("tasks: {one: {series: [{Fresh: {identified_by: ep}}]}, two: {series: [{Fresh: {identified_by: date}}]}}")]
    [InlineData("tasks: {one: {series: [{Fresh: {begin: S01E01}}]}, two: {series: [{Fresh: {begin: S01E02}}]}}")]
    public async Task Registration_RefusesContradictoryTaskIdentificationOrBegin(string tasks)
    {
        await using var h = await RegistrationHarness(tasks: tasks);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await RegisterIdentity(h, "Fresh", Sha(File.ReadAllText(h.Fixture.YamlPath)))).Status);
        Assert.Null(h.Store.ResolveSeries(h.Owner, "Fresh"));
    }

    [Fact]
    public async Task Registration_RequiresAntiforgeryAndRejectsUnexpectedOwnerOrHistoryInputs()
    {
        await using var h = await RegistrationHarness();
        var digest = await RegistrationDigest(h);
        using (var response = await h.Client.PostAsJsonAsync(RegistrationPath,
                   new { name = "Fresh", configurationDigest = digest, confirm = true, owner = "another-owner", history = "complete" }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        h.Client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        using (var response = await h.Client.PostAsJsonAsync(RegistrationPath,
                   new { name = "Fresh", configurationDigest = digest, confirm = true }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(h.Store.ResolveSeries(h.Owner, "Fresh"));
    }
}
