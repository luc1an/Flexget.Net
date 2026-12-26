using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>S9.1 Stages 2-4 independent review corrections R1-R3 and R5 (synthetic fixtures only).</summary>
public sealed partial class NativeReleaseEventTests
{
    private static async Task<JsonElement> PreviewView(Harness h, BaselineProposal p) =>
        JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default), HistoricalBaselines.Json);
    private static string[] RefusalCodes(JsonElement view) => [.. view.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()!)];

    private static async Task AssertRefused(Harness h, BaselineProposal p, string code)
    {
        var view = await PreviewView(h, p);
        Assert.Contains(code, RefusalCodes(view));
        await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).Confirm(h.Owner, new(p, view.GetProperty("revision").GetString()!, "refused-" + code, true), default));
        Assert.Null(h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Equal(NativeHistoryState.None, h.Store.ReadHistoryState(h.Owner, p.SeriesId));
    }

    private static async Task<BaselineAudit> AssertAdmitted(Harness h, BaselineProposal p, string request)
    {
        var view = await PreviewView(h, p);
        Assert.Empty(RefusalCodes(view));
        var before = RegistrationFacts(h);
        await Baselines(h).Confirm(h.Owner, new(p, view.GetProperty("revision").GetString()!, request, true), default);
        // Confirmation writes only the audit and the state transition: every original event,
        // observation, receipt, intent, reservation and recovery record is unchanged.
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Equal(NativeHistoryState.InitializedEmpty, h.Store.ReadHistoryState(h.Owner, p.SeriesId));
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        return JsonSerializer.Deserialize<BaselineAudit>(h.Store.Baseline(h.Owner, p.SeriesId)!.Body, HistoricalBaselines.Json)!;
    }

    // ---------------- R1: technical historical coverage ----------------

    [Theory]
    [InlineData("python", "python-current:historical-retention-unestablished")]
    [InlineData("ledger", "ledger:pre-retention-period-unestablished")]
    [InlineData("activity", "executions-predating-durable-observation:1")]
    public async Task R1_DirectInspectionOfRetainedRecordsIsAFindingNotHistoricalCoverage(string channel, string finding)
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        var index = Array.FindIndex(p.Coverage, c => c.Id == channel);
        var attested = p.Coverage[index];
        // A readable Python snapshot without the target, an intact ledger and retained activity
        // (with an execution predating durable observations) do not prove coverage of the period.
        p.Coverage[index] = attested with { Disposition = "technical" };
        var view = await PreviewView(h, p);
        Assert.Contains("technical-coverage-not-established", RefusalCodes(view));
        var basis = view.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == channel);
        Assert.Equal("unknown", basis.GetProperty("basis").GetString());
        Assert.Contains(finding, basis.GetProperty("inspections").EnumerateArray().Select(i => i.GetString()));
        await AssertRefused(h, p, "technical-coverage-not-established");
        // The approved scoped attestation remains admissible, and the technical findings stay recorded.
        p.Coverage[index] = attested;
        var audit = await AssertAdmitted(h, p, "r1-" + channel);
        var stored = audit.Channels!.Single(c => c.Channel == channel);
        Assert.Equal("operator-attested", stored.Basis);
        Assert.Contains(finding, stored.Inspections);
        Assert.True(audit.DependsOnAttestation);
    }

    [Fact]
    public async Task R1_ClientTechnicalDeclarationWithoutServerEvidenceIsUnknownCoverage()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        p.Coverage[3] = p.Coverage[3] with { Disposition = "technical", SufficientKnowledge = false, Statement = "", KnowledgeBasis = "", TechnicalLimitation = "" };
        await AssertRefused(h, p, "technical-coverage-not-established");
    }

    [Fact]
    public async Task R1_ContradictoryTechnicalEvidenceRefusesDespiteAPositiveAttestation()
    {
        using var archive = new SyntheticCoverageArchive("manual");
        await using var h = await RegistrationHarness(technical: archive); SeedRegistrationActivity(h);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        archive.Contradicted();
        // The operator attests the channel, but the server-owned source reports a prior acquisition.
        await AssertRefused(h, BaselineInput(h), "technical-source-refused");
    }

    [Fact]
    public async Task R1_TemporarilyUnavailableTechnicalSourceRefusesTechnicalAndAttestedUse()
    {
        using var archive = new SyntheticCoverageArchive("python", "ledger", "activity");
        await using var h = await RegistrationHarness(technical: archive); SeedRegistrationActivity(h);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var p = BaselineInput(h);
        for (int i = 0; i < 3; i++) p.Coverage[i] = p.Coverage[i] with { Disposition = "technical" };
        archive.Unavailable();
        var view = await PreviewView(h, p);
        Assert.Contains("technical-source-refused", RefusalCodes(view));
        Assert.Contains("technical-coverage-not-established", RefusalCodes(view));
        await AssertRefused(h, BaselineInput(h), "technical-source-refused");
    }

    // ---------------- R2: attribution, outcome and acquisition chronology ----------------

    private static string R2Hash(char c) => new(c, 40);

    private static void R2Intent(Harness h, long sequence, string execution, string? series, string state, string? provenance,
        string created, string? resolved, char hash, bool project)
    {
        var digest = Sha("r2-" + execution);
        string Q(string? v) => v is null ? "NULL" : $"'{v}'";
        h.Sql(h.Ledger, "INSERT INTO submission_intents(sequence,execution_id,entry_id,owner,kind,configured_series,canonical_series,episode,quality," +
            $"proper_count,title_digest,endpoint,hash,state,provenance,created,resolved) VALUES({sequence},'{execution}','E1','{h.Owner}','task',{Q(series)},NULL," +
            $"'S01E08','720p webdl h264',0,'{digest}','fixture-endpoint','{R2Hash(hash)}','{state}',{Q(provenance)},'{created}',{Q(resolved)})");
        if (project)
            h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("handed-off", execution, "E1", sequence, series ?? "Fresh", null,
                "S01E08", "720p webdl h264", 0, digest, provenance));
    }

    private static HistoricalExclusion R2Exclusion(string execution, string statement = HistoricalBaselines.ExclusionStatement) =>
        new(execution, "E1", statement, "Operator reviewed this exact unattributed submission and its metainfo; it concerns another series", ["r2-metainfo"], true);

    /// <summary>
    /// Admissibility decision per case (cutoff 2026-01-01T00:00:00Z, acquisitions strictly before
    /// it are prior): only a confirmed addition by this application wholly at or after the
    /// cutoff, or an existing torrent first created by such an addition, is subsequent activity.
    /// </summary>
    [Theory]
    [InlineData("unattributed-new-after-cutoff", null)]
    [InlineData("confirmed-new-after-cutoff", null)]
    [InlineData("new-exactly-at-cutoff", null)]
    [InlineData("duplicate-of-confirmed-new-addition", null)]
    [InlineData("valid-exclusion-of-unattributed", null)]
    [InlineData("unattributed-before-cutoff", "attribution-unresolved")]
    [InlineData("new-before-cutoff", "prior-or-uncertain-acquisition")]
    [InlineData("duplicate-unknown-original-time", "acquisition-timing-unestablished")]
    [InlineData("unattributed-duplicate-after-cutoff", "acquisition-timing-unestablished")]
    [InlineData("present-before-submission", "acquisition-timing-unestablished")]
    [InlineData("reconciled-uncertain-chronology", "acquisition-timing-unestablished")]
    [InlineData("recovered-handoff", "prior-or-uncertain-acquisition")]
    [InlineData("unknown-chronology", "acquisition-timing-unestablished")]
    [InlineData("invalid-exclusion", "historical-applicability-unresolved")]
    [InlineData("exclusion-cannot-settle-outcome", "outcome-unresolved")]
    [InlineData("exclusion-of-attributed-intent", "exclusion-contradicted")]
    [InlineData("exclusion-contradicted-by-event", "historical-applicability-unresolved")]
    [InlineData("handoff-event-without-intent", "handoff-event-without-intent")]
    [InlineData("contradictory-intent-event-attribution", "identity-contradictory")]
    public async Task R2_AcquisitionChronologyAndAttributionAreEstablishedNotInferred(string scenario, string? refusal)
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h);
        const string after = "2026-01-10T00:00:00Z", afterResolved = "2026-01-10T00:00:01Z", before = "2025-12-20T00:00:00Z", beforeResolved = "2025-12-20T00:00:01Z";
        switch (scenario)
        {
            case "unattributed-new-after-cutoff": R2Intent(h, 10, "r2-a", null, "handed-off", "added", after, afterResolved, 'd', false); break;
            case "confirmed-new-after-cutoff": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "added", after, afterResolved, 'd', true); break;
            case "new-exactly-at-cutoff": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "added", "2026-01-01T00:00:00Z", "2026-01-01T00:00:01Z", 'd', true); break;
            case "duplicate-of-confirmed-new-addition":
                R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "added", "2026-01-05T00:00:00Z", "2026-01-05T00:00:01Z", 'd', true);
                R2Intent(h, 11, "r2-b", "Fresh", "handed-off", "duplicate", after, afterResolved, 'd', true); break;
            case "valid-exclusion-of-unattributed":
                R2Intent(h, 10, "r2-a", null, "handed-off", "added", before, beforeResolved, 'd', false);
                p = p with { Exclusions = [.. p.Exclusions, R2Exclusion("r2-a")] }; break;
            case "unattributed-before-cutoff": R2Intent(h, 10, "r2-a", null, "handed-off", "added", before, beforeResolved, 'd', false); break;
            case "new-before-cutoff": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "added", "2025-12-31T23:59:59Z", "2026-01-01T00:00:01Z", 'd', true); break;
            case "duplicate-unknown-original-time": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "duplicate", after, afterResolved, 'd', true); break;
            case "unattributed-duplicate-after-cutoff": R2Intent(h, 10, "r2-a", null, "handed-off", "duplicate", after, afterResolved, 'd', false); break;
            case "present-before-submission": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "present-before-add", after, afterResolved, 'd', true); break;
            case "reconciled-uncertain-chronology": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "reconciled", after, afterResolved, 'd', true); break;
            case "recovered-handoff":
                R2Intent(h, 10, "r2-a", "Fresh", "uncertain", null, after, null, 'd', false);
                h.Sql(h.Ledger, "INSERT INTO recovered_intents VALUES('r2-a','E1','happened','fixture-disposition')"); break;
            case "unknown-chronology": R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "added", "2026-01-10T00:00:05Z", after, 'd', true); break;
            case "invalid-exclusion":
                R2Intent(h, 10, "r2-a", null, "handed-off", "added", before, beforeResolved, 'd', false);
                p = p with { Exclusions = [.. p.Exclusions, R2Exclusion("r2-a", "reviewed")] }; break;
            case "exclusion-cannot-settle-outcome":
                R2Intent(h, 10, "r2-a", null, "reserved", null, before, null, 'd', false);
                p = p with { Exclusions = [.. p.Exclusions, R2Exclusion("r2-a")] }; break;
            case "exclusion-of-attributed-intent":
                R2Intent(h, 10, "r2-a", "Fresh", "handed-off", "added", after, afterResolved, 'd', true);
                p = p with { Exclusions = [.. p.Exclusions, R2Exclusion("r2-a")] }; break;
            case "exclusion-contradicted-by-event":
                R2Intent(h, 10, "r2-a", null, "handed-off", "added", before, beforeResolved, 'd', false);
                h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("handed-off", "r2-a", "E1", 10, "Fresh", null, "S01E08", "720p webdl h264", 0, Sha("r2-r2-a"), "added"));
                p = p with { Exclusions = [.. p.Exclusions, R2Exclusion("r2-a")] }; break;
            case "handoff-event-without-intent":
                h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("handed-off", "r2-orphan", "E1", 99, "Fresh", null, "S01E08", "720p webdl h264", 0, Sha("r2-orphan"), "added")); break;
            case "contradictory-intent-event-attribution":
                R2Intent(h, 10, "r2-a", "Incomplete", "handed-off", "added", after, afterResolved, 'd', false);
                h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId, new("handed-off", "r2-a", "E1", 10, "Fresh", null, "S01E08", "720p webdl h264", 0, Sha("r2-r2-a"), "added")); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        var intents = h.Rows(h.Ledger, "SELECT * FROM submission_intents ORDER BY sequence");
        var reservations = h.Rows(h.Ledger, "SELECT * FROM submission_reservations ORDER BY rowid");
        var recovered = h.Rows(h.Ledger, "SELECT * FROM recovered_intents ORDER BY rowid");
        if (refusal is null)
        {
            var audit = await AssertAdmitted(h, p, "r2-" + scenario);
            if (scenario == "valid-exclusion-of-unattributed") Assert.Contains(audit.Proposal.Exclusions, x => x.ExecutionId == "r2-a");
        }
        else await AssertRefused(h, p, refusal);
        // Original intents, reservations, recovery records and the production-shaped synthetic
        // chain (observations E4/E5, the confirmed E4 handoff and both reservations) are untouched.
        Assert.Equal(intents, h.Rows(h.Ledger, "SELECT * FROM submission_intents ORDER BY sequence"));
        Assert.Equal(reservations, h.Rows(h.Ledger, "SELECT * FROM submission_reservations ORDER BY rowid"));
        Assert.Equal(recovered, h.Rows(h.Ledger, "SELECT * FROM recovered_intents ORDER BY rowid"));
        Assert.Equal(2, h.Rows(h.Ledger, "SELECT entry_id FROM release_observations WHERE execution_id='fixture-confirmed-task'").Length);
        Assert.Single(h.Rows(h.Ledger, "SELECT * FROM submission_intents WHERE execution_id='fixture-confirmed-task' AND state='handed-off' AND provenance='added'"));
    }

    // ---------------- R3: coordinated reassessment ----------------

    private static async Task<(Harness H, BaselineProposal P)> EstablishedBaseline()
    {
        var h = await BaselineHarness(); var p = BaselineInput(h);
        await Baselines(h).Confirm(h.Owner, new(p, await PreviewBaseline(h, p), "r3-baseline", true), default);
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        return (h, p);
    }

    private static void ChangeConfiguration(Harness h) => File.AppendAllText(h.Fixture.YamlPath, "\n# synthetic context change\n");

    [Fact]
    public async Task R3_ExplicitReassessmentWaitsForTheCoordinatedBoundaryAndHonoursCancellation()
    {
        var (h, p) = await EstablishedBaseline(); await using var _ = h;
        ChangeConfiguration(h);
        var gate = h.Factory.Services.GetRequiredService<ExecutionGate>();
        // An execution, confirmation, recovery decision or authority operation holds this gate.
        await gate.Semaphore.WaitAsync();
        Task<object> pending;
        try
        {
            pending = Baselines(h).Reassess(h.Owner, p.SeriesId, default);
            using var cancel = new CancellationTokenSource();
            var cancelled = Baselines(h).Reassess(h.Owner, p.SeriesId, cancel.Token);
            await Task.Delay(300);
            Assert.False(pending.IsCompleted);
            Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
            // A change notification outside the boundary defers rather than racing it.
            Baselines(h).ReassessmentWait = TimeSpan.FromMilliseconds(100);
            Assert.Equal(1, Baselines(h).ReassessAll(default));
            Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
            Assert.Equal("baseline-context-changed", HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        }
        finally { gate.Semaphore.Release(); }
        await pending.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task R3_ConcurrentConfirmationAndReassessmentNeverChallengeAValidBaseline()
    {
        await using var h = await BaselineHarness(); var p = BaselineInput(h); var revision = await PreviewBaseline(h, p);
        var gate = h.Factory.Services.GetRequiredService<ExecutionGate>();
        await gate.Semaphore.WaitAsync();
        var work = new List<Task>();
        try
        {
            work.Add(Baselines(h).Reassess(h.Owner, p.SeriesId, default));
            work.Add(Baselines(h).Confirm(h.Owner, new(p, revision, "r3-concurrent", true), default));
            work.Add(Baselines(h).Reassess(h.Owner, p.SeriesId, default));
            work.Add(Task.Run(() => Baselines(h).ReassessAll(default)));
        }
        finally { gate.Semaphore.Release(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.NotNull(h.Store.Baseline(h.Owner, p.SeriesId));
        Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
    }

    [Fact]
    public async Task R3_ReassessmentDuringAnImportIsRefusedOrDeferredWithoutWriting()
    {
        var (h, p) = await EstablishedBaseline(); await using var _ = h;
        ChangeConfiguration(h);
        var imports = h.Factory.Services.GetRequiredService<SeriesImportService>();
        using (var turn = imports.TryHold(h.Owner))
        {
            Assert.NotNull(turn);
            var busy = await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).Reassess(h.Owner, p.SeriesId, default));
            Assert.Equal("series-import-busy", busy.Message);
            Assert.Equal(1, await Task.Run(() => Baselines(h).ReassessAll(default)));
            Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        }
        await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task R3_FailedInvalidationPersistenceStillRefusesAndPreventsTheMaterialMutation()
    {
        var (h, p) = await EstablishedBaseline(); await using var _ = h;
        ChangeConfiguration(h);
        h.Sql(h.State, "CREATE TRIGGER r3_invalidation_failure BEFORE INSERT ON native_baseline_invalidation BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => Baselines(h).Reassess(h.Owner, p.SeriesId, default));
        Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        Assert.Equal("baseline-context-changed", HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        // An import must fence before it mutates; a failed fence prevents the import.
        var runs = h.Rows(h.State, "SELECT * FROM native_import_runs ORDER BY rowid");
        var result = await Task.Run(() => h.Factory.Services.GetRequiredService<SeriesImportService>().Import(h.Owner, default));
        Assert.Equal(SeriesImportState.Failed, result.Import.State);
        Assert.Equal(runs, h.Rows(h.State, "SELECT * FROM native_import_runs ORDER BY rowid"));
        h.Sql(h.State, "DROP TRIGGER r3_invalidation_failure");
        await Baselines(h).Reassess(h.Owner, p.SeriesId, default);
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
    }

    [Fact]
    public async Task R3_ReadsNeverWriteBaselineInvalidations()
    {
        var (h, p) = await EstablishedBaseline(); await using var _ = h;
        ChangeConfiguration(h);
        var revision = h.Store.ReadEvidenceRevision(h.Owner);
        Assert.Equal("baseline-context-changed", HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, p.SeriesId, default));
        Assert.Contains(h.Unified("Fresh").Refusals, r => r.Code == "baseline-context-changed");
        h.Factory.Services.GetRequiredService<HistoricalFacts>().Read(h.Owner, p.SeriesId, default);
        Grant(h);
        using var response = await h.Client.GetAsync($"/api/management/native-series/{p.SeriesId}/evidence");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Empty(h.Store.BaselineInvalidations(h.Owner, p.SeriesId));
        Assert.Equal(revision, h.Store.ReadEvidenceRevision(h.Owner));
    }

    // ---------------- R5: external filesystem identity ambiguity ----------------

    /// <summary>Configured rules besides Fresh/Incomplete, natively registered extra identities,
    /// media file names, and the episodes expected to be recorded for Fresh.</summary>
    [Theory]
    [InlineData("unique-canonical", "", "", "Fresh.S01E07.720p.HDTV.x264.mkv", "S01E07", null)]
    [InlineData("unique-established-alias", "", "alias", "Fresh.Alias.S01E05.720p.HDTV.x264.mkv", "S01E05", null)]
    [InlineData("overlapping-registered-names", ", Fresh Start", "Fresh Start", "Fresh.Start.S01E01.720p.HDTV.x264.mkv", "", "ambiguous-media-identity")]
    [InlineData("competing-alternate-names", ", {Other: {alternate_name: [Fresh Show]}}", "", "Fresh.Show.S01E02.720p.HDTV.x264.mkv", "", "ambiguous-media-identity")]
    [InlineData("unregistered-competing-identity", ", Fresh Start", "", "Fresh.Start.S01E03.720p.HDTV.x264.mkv", "", "ambiguous-media-identity")]
    [InlineData("another-identity-only", "", "", "Seed.S01E04.720p.HDTV.x264.mkv", "", null)]
    [InlineData("multiple-tasks-same-identity", "", "second-task", "Fresh.S01E06.720p.HDTV.x264.mkv", "S01E06", null)]
    [InlineData("season-pack", "", "", "Fresh.S01.1080p.WEB-DL.x264.mkv", "", "ambiguous-media-identification")]
    [InlineData("multi-episode", "", "", "Fresh.S01E08E09.720p.HDTV.x264.mkv", "", "ambiguous-media-identification")]
    [InlineData("ambiguous-episode-identifier", "", "", "Fresh.107.720p.HDTV.x264.mkv", "", "ambiguous-media-identification")]
    public async Task R5_FilesystemPresenceIsRecordedOnlyForAUniqueIdentityAndCanonicalEpisode(string scenario, string rules,
        string registered, string file, string expected, string? gap)
    {
        var tasks = registered == "second-task"
            ? "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}, second_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN_2', transmission: true}}"
            : null;
        await using var h = await RegistrationHarness("[Fresh, Incomplete" + rules + "]", tasks);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var series = h.Store.ResolveSeries(h.Owner, "Fresh")!.Id;
        if (registered == "alias") h.Store.AddSeriesAlias(h.Owner, series, "Fresh Alias");
        else if (registered.Length > 0 && registered != "second-task") Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, registered)).Status);
        var mount = Mount(h);
        File.WriteAllText(Path.Combine(mount, file), "synthetic media metadata fixture " + scenario);
        var proposal = new FilesystemEvidenceProposal(series, "T1");
        var preview = JsonSerializer.SerializeToElement(await External(h).PreviewFilesystem(h.Owner, proposal, default));
        var episodes = preview.GetProperty("episodes").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(expected.Length == 0 ? [] : new[] { expected }, episodes);
        var gaps = preview.GetProperty("gaps").EnumerateArray().Select(g => g.GetString()).ToArray();
        if (gap is not null) Assert.Contains(gap, gaps);
        else Assert.Empty(gaps);
        var before = RegistrationFacts(h);
        var confirmation = new FilesystemEvidenceConfirmation(proposal, preview.GetProperty("revision").GetString()!, "r5-" + scenario, true);
        if (episodes.Length == 0)
            await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).ConfirmFilesystem(h.Owner, confirmation, default));
        else
        {
            await External(h).ConfirmFilesystem(h.Owner, confirmation, default);
            var item = Assert.Single(h.Store.ExternalEvidence(h.Owner, series));
            Assert.Equal(expected, item.Episode);
            Assert.Equal("filesystem-presence", item.Kind);
            Assert.Null(item.Quality); Assert.Null(item.ProperCount); Assert.Null(item.Acquired);
            Assert.Contains("filesystem-observation-not-acquisition", item.Body);
        }
        if (episodes.Length == 0) Assert.Empty(h.Store.ExternalEvidence(h.Owner, series));
        Assert.Equal(before, RegistrationFacts(h));
    }
}
