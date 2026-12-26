using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Recovery;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4B.5B.3: sequence releases through the application's own services: the decision evidence as
/// an execution captures it, the keys and proper claim the coordinator derives from it, the
/// submission service, the ledger, the projection and the recovery. The whole coordinator is
/// exercised by the integration tests of S4B.5B.4.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private const string Numeric = "Show.042.720p.HDTV.x264-AAA";
    private const string NumericOther = "Show.42.720p.HDTV.x264-BBBB";
    private const string NumericProper = "Show.042v2.720p.HDTV.x264-AAAA";
    // Receipt ids the public reconciliation accepts.
    private const string KilledReceipt = "exec-0000000000000000000000000000dead";
    private const string LostReceipt = "exec-00000000000000000000000000000105";

    /// <summary>Native authority over a verified sequence series with one downloaded number, 10.</summary>
    private static async Task<Harness> SequenceHarness(string yaml = "[Show, Other]", string releases =
        "INSERT INTO episode_releases VALUES(7,1,'720p hdtv h264',0,1,'Show.010.720p.HDTV.x264','2020');")
    {
        var h = await Harness.Start(series: ["Show", "Other"], yaml: yaml, import: false);
        Operator(h);
        h.Sql(h.Fixture.DatabasePath, SequenceSource + "UPDATE series_episodes SET identifier='010',number=10 WHERE id=1;" +
            "INSERT INTO series_alternate_names VALUES(1,'Orbit','orbit',1);" + releases);
        await h.Restart();
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        await RemovePython(h);
        Grant(h);
        return h;
    }

    private static ExecutionCapture Capture(Harness h, string execution, params string[] titles)
    {
        ExecutionCapture? captured = null;
        h.Factory.Services.GetRequiredService<RssSimulations>().RunForExecution(h.Owner, new("fixture_task",
            "<rss version='2.0'><channel><title>F</title>" + string.Concat(titles.Select(title => $"<item><title>{title}</title><link>{Magnet(title)}</link></item>")) +
            "</channel></rss>", DateTimeOffset.UtcNow, true), default, value => captured = value, executionId: execution);
        return captured!;
    }

    /// <summary>
    /// What an execution does with an accepted release once it is admitted, by the same services.
    /// <paramref name="decided"/> runs between the decision and the submission, and
    /// <paramref name="settled"/> when the outcome is durable and the receipt is still open.
    /// </summary>
    private static async Task<(string Status, string Reason)> Acquire(Harness h, string execution, string title, string mode = "ok",
        Action? settled = null, string decision = "accepted", Action? decided = null)
    {
        var services = h.Factory.Services;
        var capture = Capture(h, execution, title);
        var entry = capture.Report.Entries.Single();
        Assert.Equal((decision, "sequence"), (entry.Decision, entry.SeriesIdentification));
        var submissions = services.GetRequiredService<TransmissionSubmissionService>();
        var settings = TransmissionSettings.Read(services.GetRequiredService<IConfiguration>(), capture.Configuration);
        var release = capture.Releases[entry.Id] with { TitleDigest = ReleaseIdentity.Digest(title) };
        var keys = TaskExecutionCoordinator.EpisodeKeys(h.History, capture, entry, submissions.Endpoint(settings));
        var payload = TorrentMetainfo.Magnet(Magnet(title));
        var record = new ExecutionRecord(execution, "fixture_task", "src", "execute", "running", DateTimeOffset.UtcNow, null,
            [new(entry.Id, title, "accepted", "acquiring", entry.Reason, payload.Hash)]);
        h.History.Save(h.Owner, record);
        h.Outbox.RecordDiscoveries(h.Owner, execution, [new(entry.Id, release, null, h.Store.LatestCompletedImportRun(h.Owner))]);
        h.Daemon.Mode = mode;
        decided?.Invoke();
        var result = await Task.Run(() => submissions.Submit(h.Owner, record, 0, payload, settings with { Directory = "/volume1/video/Series" }, keys, () => { },
            default, null, release, TaskExecutionCoordinator.ProperFor(capture, entry, keys)));
        settled?.Invoke();
        h.History.Save(h.Owner, record with
        {
            Status = result.Status == "reconciliation-required" ? result.Status : result.Status is "failed" or "blocked" ? "partial" : "completed",
            FinishedAt = DateTimeOffset.UtcNow
        });
        h.Events.Project(h.Owner);
        return (result.Status, result.Reason);
    }

    private static readonly (string, string) SequenceAdded = ("submitted", "transmission-confirmed");
    private static string[] SequenceEvents(Harness h) =>
        h.Rows(h.State, "SELECT kind,episode,proper_count FROM native_release_event WHERE canonical_series='Show' ORDER BY sequence");
    private static string[] SequenceIntents(Harness h) =>
        h.Rows(h.Ledger, "SELECT canonical_series,episode,state FROM submission_intents ORDER BY sequence");

    [Fact]
    public async Task SequenceAcquisitionIsHeldInNativeHistoryAndDecidesWhatFollows()
    {
        await using var h = await SequenceHarness();
        // The number is the identity, and the year is no part of it.
        var capture = Capture(h, "look", Numeric);
        Assert.Equal(("Show", "Show", "42", 0), capture.Releases["E1"] is var r ? (r.ConfiguredSeries, r.CanonicalSeries, r.Episode, r.ProperCount) : default);
        Assert.Equal((capture.Report.SimulationTime.Year, "42"), (capture.CanonicalSeries["E1"].Season, capture.Report.Entries.Single().Episode));

        Assert.Equal(SequenceAdded, await Acquire(h, "first", Numeric));
        Assert.Equal(["Show|42|handed-off"], SequenceIntents(h));
        Assert.Equal(["discovered|42|0", "handed-off|42|0"], SequenceEvents(h));
        var unified = h.Unified();
        Assert.Empty(unified.Refusals);
        Assert.Equal([(true, "10", true), (false, "42", true)], unified.Releases.Select(x => (x.Imported, x.Episode, x.Held)));

        // Native history alone now refuses the number again, and lets its proper and the next one follow.
        Assert.Equal("rejected", Capture(h, "again", NumericOther).Report.Entries.Single().Decision);
        Assert.Equal(SequenceAdded, await Acquire(h, "proper", NumericProper));
        Assert.Equal("proper", Assert.Single(h.Rows(h.Ledger, "SELECT DISTINCT execution_id FROM episode_proper_claims")));
        Assert.Equal("rejected", Capture(h, "proper-again", "Show.42v2.720p.HDTV.x264-CC").Report.Entries.Single().Decision);
        Assert.Equal(2, Adds(h));

        // A release that was only seen is in the order and not held.
        h.Outbox.RecordDiscoveries(h.Owner, "seen", [new("E1", Capture(h, "seen", "Show.043.720p.HDTV.x264-AAA").Releases["E1"] with
            { TitleDigest = Sha("Show.043.720p.HDTV.x264-AAA") }, null, h.Store.LatestCompletedImportRun(h.Owner))]);
        Assert.Equal(1, h.Events.Replay(h.Owner));
        var order = h.Unified().Releases.Select(x => (x.Episode, x.ProperCount, x.Held)).ToArray();
        Assert.Equal([("10", 0, true), ("42", 0, true), ("42", 1, true), ("43", 0, false)], order);

        // Replaying, and starting again, adds no evidence and submits nothing.
        var events = SequenceEvents(h);
        Assert.Equal(0, h.Events.Replay(h.Owner));
        await h.Restart();
        Assert.Equal(0, h.Events.Replay(h.Owner));
        Assert.Equal(events, SequenceEvents(h));
        Assert.Equal(order, h.Unified().Releases.Select(x => (x.Episode, x.ProperCount, x.Held)));
        Assert.Equal(2, Adds(h));

        // An execution reads it all, and the proper is a repeated download of the number: the
        // policy of that, which an operator decides about, is the one an episode has.
        Assert.Equal(("blocked", RepeatedDownloadExecution.WithheldReason), Outcome(await h.Run(["Show.044.720p.HDTV.x264-AAA"]), "Show.044.720p.HDTV.x264-AAA"));
        Assert.Equal(2, Adds(h));
    }

    [Fact]
    public async Task SequenceAcquisitionThroughAnAliasIsTheOneOfTheCanonicalSeries()
    {
        await using var h = await SequenceHarness("[Orbit, Other]");
        const string byAlias = "Orbit.042.720p.HDTV.x264-AAA";
        Assert.Equal(SequenceAdded, await Acquire(h, "alias", byAlias));
        Assert.Equal(["Orbit|Show|42"], h.Rows(h.Ledger, "SELECT configured_series,canonical_series,episode FROM submission_intents"));
        // A task that names the series itself derives the key this one holds.
        var endpoint = h.Factory.Services.GetRequiredService<TransmissionSubmissionService>().Endpoint(
            TransmissionSettings.Read(h.Factory.Services.GetRequiredService<IConfiguration>()));
        Assert.True(h.History.HasIdentity(AcquisitionIdentity.Keys(h.History.Identity, endpoint, sequence: true, "42", "Show").Single()));
        Assert.False(h.History.HasIdentity(AcquisitionIdentity.Keys(h.History.Identity, endpoint, sequence: true, "43", "Show").Single()));
        Assert.Equal([("10", true), ("42", true)], h.Unified("Orbit").Releases.Select(x => (x.Episode, x.Held)));
        Assert.Equal("rejected", Capture(h, "again", "Orbit.42.720p.HDTV.x264-BBBB").Report.Entries.Single().Decision);
    }

    /// <summary>The last downloaded occurrence gives the count a proper has to exceed, not the highest.</summary>
    [Theory]
    [InlineData(1, 0, "accepted")]
    [InlineData(0, 1, "rejected")]
    public async Task SequenceProperFollowsTheOrderOfImportedOccurrences(int earlier, int later, string decision)
    {
        await using var h = await SequenceHarness(releases: $"""
            INSERT INTO series_episodes VALUES(2,'042',0,42,'sequence',1);
            INSERT INTO episode_releases VALUES(1,2,'720p hdtv h264',{earlier},1,'Show.042.a','2020'),(2,2,'720p hdtv h264',{later},1,'Show.042.b','2020');
            """);
        var entry = Capture(h, "look", NumericProper).Report.Entries.Single();
        Assert.Equal(decision, entry.Decision);
        // The installation's guard about repeated downloads concerns a number as it does an episode.
        Assert.True(entry.TaskHasRepeatedDownloads);
        var configuration = h.Factory.Services.GetRequiredService<IConfiguration>();
        Assert.True(RepeatedDownloadExecution.Withholds(configuration, entry));
        if (decision != "accepted") return;
        Assert.Equal(SequenceAdded, await Acquire(h, "proper", NumericProper));
        Assert.Equal([("42", earlier, true), ("42", later, true)], h.Unified().Releases.Take(2).Select(x => (x.Episode, x.ProperCount, x.Held)));
    }

    [Theory]
    [InlineData("[{Show: {identified_by: sequence, upgrade: yes}}, Other]", true)]
    [InlineData("[{Show: {identified_by: sequence}}, Other]", false)]
    public async Task SequenceQualityUpgradeFollowsTheRuleAndTheLedgerKeepsTheHeldNumber(string yaml, bool upgrades)
    {
        await using var h = await SequenceHarness(yaml);
        const string better = "Show.010.1080p.HDTV.x264-AAA";
        Assert.Equal(upgrades ? "accepted" : "rejected", Capture(h, "look", better).Report.Entries.Single().Decision);
        if (!upgrades) return;
        // Python downloaded number 10, so nothing here reserves it. Once something does, another
        // quality is no proper of it, whatever the rule says: the policy episodes have.
        Assert.Equal(SequenceAdded, await Acquire(h, "upgrade", better));
        Assert.Equal("native-receipt-present", (await Acquire(h, "upgrade-again", "Show.10.2160p.WEB-DL.x264-AAA")).Status);
        Assert.Equal(1, Adds(h));
    }

    // ---------- Recovery ----------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SequenceUncertainSubmissionIsConcludedOnlyByItsOwnerAndOnce(bool happened)
    {
        await using var h = await SequenceHarness();
        Assert.Equal("reconciliation-required", (await Acquire(h, "lost", Numeric, "response-lost")).Status);
        h.Daemon.Torrents.Clear();
        await h.Restart();
        Grant(h);
        var held = Reservations(h);
        Assert.Equal(2, held.Length);
        Assert.Contains(h.Unified().Refusals, r => r is { Code: "submission-uncertain", Episode: "42" });
        Assert.Equal("undecided", Capture(h, "again", NumericOther).Report.Entries.Single().Decision);

        var conflict = await Conflict(h, "uncertain-submission");
        Assert.Equal("42", conflict.GetProperty("episode").GetString());
        var request = Request(conflict, happened ? "happened" : "not-happened", request: "sequence-request-1");
        var recovery = h.Factory.Services.GetRequiredService<RecoveryService>();
        Assert.Equal("recovery-conflict-unknown", (await Assert.ThrowsAsync<RecoveryProblem>(() => recovery.Decide("another-owner", "operator",
            new(conflict.GetProperty("key").GetString()!, conflict.GetProperty("revision").GetString()!, "not-happened", "not theirs", "sequence-request-2", true), default))).Message);
        Assert.Equal(held, Reservations(h));

        for (var i = 0; i < 2; i++)
        {
            var (status, body) = await Send(h, request);
            Assert.True(status == HttpStatusCode.OK, body.ToString());
        }
        Assert.Single(h.Rows(h.Ledger, "SELECT id FROM recovery_dispositions"));
        Assert.Equal(happened ? held : [], Reservations(h));
        Assert.Equal(["discovered|42|0", "uncertain|42|0", (happened ? "handed-off" : "not-submitted") + "|42|0"], SequenceEvents(h));
        Assert.Equal(0, h.Events.Replay(h.Owner));
        Assert.Equal([("10", true), ("42", happened)], h.Unified().Releases.Select(x => (x.Episode, x.Held)));
        Assert.Equal(1, Adds(h));
        if (happened) Assert.Equal("rejected", Capture(h, "after", NumericOther).Report.Entries.Single().Decision);
        else Assert.Equal(SequenceAdded, await Acquire(h, "after", NumericOther));
    }

    [Fact]
    public async Task SequenceReconciliationFindsTheTorrentAndProjectsItOnce()
    {
        await using var h = await SequenceHarness();
        await Acquire(h, LostReceipt, Numeric, "response-lost");
        var hashes = h.Daemon.Torrents.ToArray();
        h.Daemon.Torrents.Clear();
        async Task<JsonElement> Reconciled() => await PostOk(h, "/api/execution/history/" + LostReceipt + "/reconcile", new { });

        // Absence is no rejection, however often it is seen.
        for (var i = 0; i < 2; i++) Assert.Equal("reconciliation-required", (await Reconciled()).GetProperty("status").GetString());
        Assert.Equal(["Show|42|uncertain"], SequenceIntents(h));
        Assert.Equal(2, Reservations(h).Length);

        foreach (var hash in hashes) h.Daemon.Torrents.Add(hash);
        for (var i = 0; i < 2; i++) Assert.Equal("completed", (await Reconciled()).GetProperty("status").GetString());
        Assert.Equal(["Show|42|handed-off"], SequenceIntents(h));
        Assert.Equal(["discovered|42|0", "uncertain|42|0", "reconciled|42|0"], SequenceEvents(h));
        Assert.Equal([("10", true), ("42", true)], h.Unified().Releases.Select(x => (x.Episode, x.Held)));
        Assert.Equal(1, Adds(h));
    }

    /// <summary>
    /// A conclusion records what happened to the submission as it was recorded. Where the series
    /// is numbered in another way, that is never read as one of its releases.
    /// </summary>
    [Theory]
    [InlineData("42", "ep")]
    [InlineData("S00E42", "sequence")]
    public async Task SequenceRecoveryOfAnotherNumberingIsNeverHistoryOfTheSeries(string identifier, string series)
    {
        await using var h = await SequenceHarness();
        var target = series == "sequence" ? "Show" : "Other";
        Assert.Equal(series, h.Store.ResolveSeries(h.Owner, target)!.Identification is "auto" ? "ep" : h.Store.ResolveSeries(h.Owner, target)!.Identification);
        var submissions = h.Factory.Services.GetRequiredService<TransmissionSubmissionService>();
        var settings = TransmissionSettings.Read(h.Factory.Services.GetRequiredService<IConfiguration>());
        var payload = TorrentMetainfo.Magnet(Magnet(Numeric));
        var release = new ReleaseIdentity(target, target, identifier, "720p hdtv h264", 0, Sha(Numeric));
        var record = new ExecutionRecord("mixed", "fixture_task", "src", "execute", "running", DateTimeOffset.UtcNow, null,
            [new("E1", Numeric, "accepted", "acquiring", "fixture", payload.Hash)]);
        h.History.Save(h.Owner, record);
        h.Outbox.RecordDiscoveries(h.Owner, "mixed", [new("E1", release, null, h.Store.LatestCompletedImportRun(h.Owner))]);
        h.Daemon.Mode = "response-lost";
        await Task.Run(() => submissions.Submit(h.Owner, record, 0, payload, settings with { Directory = "/volume1/video/Series" },
            AcquisitionIdentity.Keys(h.History.Identity, submissions.Endpoint(settings), series != "sequence", identifier, target), () => { }, default, null, release));
        h.History.Save(h.Owner, record with { Status = "reconciliation-required", FinishedAt = DateTimeOffset.UtcNow });
        h.Events.Project(h.Owner);
        var held = Reservations(h);
        await h.Restart();
        Grant(h);

        await Decide(h, "uncertain-submission", "happened");
        Assert.Contains(h.Unified(target).Refusals, r => r.Code == "release-identification-mismatch" && r.Episode == identifier);
        Assert.Null(h.Unified(target).Snapshot(h.Store.ResolveSeries(h.Owner, target)!, target));
        // Nothing was released, rewritten or translated, and the other series is not concerned.
        Assert.Equal(held, Reservations(h));
        Assert.Equal([$"{target}|{identifier}|uncertain"], SequenceIntents(h));
        Assert.DoesNotContain(h.Unified(target == "Show" ? "Other" : "Show").Refusals, r => r.Code == "release-identification-mismatch");
        var title = series == "sequence" ? Numeric : Unrelated;
        Assert.Equal("undecided", Capture(h, "after", title).Report.Entries.Single().Decision);
    }

    // ---------- Process interruption ----------

    [Theory]
    // Reserved, and the daemon was not asked to add anything yet.
    [InlineData("find", "not-submitted")]
    // From here the receipt says "submitting", and the add may have been made.
    [InlineData("checkpoint-pending-written", "uncertain")]
    [InlineData("add", "uncertain")]
    [InlineData("added", "uncertain")]
    // The outcome is durable and the execution never finished its receipt.
    [InlineData("settled", "handed-off")]
    public async Task SequenceSubmissionOfAKilledProcessIsWhatItsLedgerSays(string point, string state)
    {
        await using var h = await SequenceHarness();
        await KillAt(h, "sequence", point);
        await Reopen(h);

        Assert.Equal("paired", Pairing(h).Inspect().State);
        Assert.Equal([$"Show|42|{state}"], SequenceIntents(h));
        var held = Reservations(h);
        Assert.Equal(state == "not-submitted" ? 0 : 2, held.Length);
        h.Events.Project(h.Owner);
        Assert.Equal(["discovered|42|0", state + "|42|0"], SequenceEvents(h));
        Assert.Equal(0, h.Events.Replay(h.Owner));
        if (state == "not-submitted")
        {
            Assert.Equal(SequenceAdded, await Acquire(h, "again", NumericOther));
            Assert.Equal(1, Adds(h));
            return;
        }
        // No second submission of the number, and nothing is sent to find that out.
        Assert.Equal(state == "uncertain" ? "undecided" : "rejected", Capture(h, "again", NumericOther).Report.Entries.Single().Decision);
        var again = await Acquire(h, "again", NumericOther, decision: state == "uncertain" ? "undecided" : "rejected");
        Assert.Equal("native-receipt-present", again.Status);
        Assert.Equal(0, Adds(h));
        Assert.Equal(held, Reservations(h));
        if (state != "uncertain") return;

        h.Daemon.Torrents.Add(TorrentMetainfo.Magnet(Magnet(Numeric)).Hash);
        Assert.Equal("completed", (await PostOk(h, "/api/execution/history/" + KilledReceipt + "/reconcile", new { })).GetProperty("status").GetString());
        Assert.Equal([$"Show|42|handed-off"], SequenceIntents(h));
        Assert.Equal([("10", true), ("42", true)], h.Unified().Releases.Where(x => x.Held).Select(x => (x.Episode, x.Held)));
    }

    [Fact]
    public async Task SequenceProperOfAKilledProcessKeepsBothHolders()
    {
        await using var h = await SequenceHarness();
        Assert.Equal(SequenceAdded, await Acquire(h, "original", Numeric));
        var original = Reservations(h);
        await KillAt(h, "sequence-proper", "added");
        await Reopen(h);

        Assert.Equal(["Show|42|handed-off", "Show|42|uncertain"], SequenceIntents(h));
        Assert.Equal(original, Reservations(h).Where(row => row.StartsWith("original|", StringComparison.Ordinal)));
        Assert.Equal(KilledReceipt, Assert.Single(h.Rows(h.Ledger, "SELECT DISTINCT execution_id FROM episode_proper_claims")));
        h.Daemon.Torrents.Add(TorrentMetainfo.Magnet(Magnet(NumericProper)).Hash);
        await PostOk(h, "/api/execution/history/" + KilledReceipt + "/reconcile", new { });
        Assert.Equal([("10", 0), ("42", 0), ("42", 1)], h.Unified().Releases.Where(x => x.Held).Select(x => (x.Episode, x.ProperCount)));
        Assert.Equal(SequenceAdded, await Acquire(h, "next-proper", "Show.042v3.720p.HDTV.x264-AAAAA"));
    }

    // ---------- Admission ----------

    [Fact]
    public async Task SequenceInternalSubmissionObeysTheInstallationAuthority()
    {
        await using var h = await SequenceHarness();
        // Decided while this account had the installation, and submitted when it no longer has.
        Assert.Equal(("blocked", "native-execution-owner-restricted"), await Acquire(h, "restricted", Numeric, decided: () =>
            h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", "another-account", h.History.IntentWatermark())));
        // And nothing decides for it any more.
        Assert.Equal("native-execution-owner-restricted", Assert.Throws<SimulationProblem>(() => Capture(h, "after", Numeric)).Message);
        Assert.Empty(IntentRows(h));
        Assert.Empty(Reservations(h));
        Assert.Equal(0, Adds(h));
    }
}
