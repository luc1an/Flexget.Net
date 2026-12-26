using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.Notifications;
using FlexGet.Scheduling;
using FlexGet.TemplateCompiler;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4B.5B.4: sequence releases through the whole application: the plan and its confirmation, the
/// scheduler, the killed process, and what each of them leaves behind. Only the tracker, the
/// daemon and the mail server are fakes.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private const string Destination = "/downloads/series/{{series_name}}/Season {{series_season}}";
    private static readonly string TemplatedTask = "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', " +
        "transmission: {path: '" + Destination + "'}}}";

    private static string Number(string number, string group = "AAA", string name = "Show") => $"{name}.{number}.720p.HDTV.x264-{group}";

    /// <summary>
    /// Native authority over the subscription S4A-08 is about, with invented names: a bare series
    /// the library has as a sequence, whose begin is one placeholder and which has no release.
    /// </summary>
    private static async Task<Harness> Subscription(string begin = "1", string plugins = "", string? tasks = null, Clock? clock = null,
        Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null, string releases = "", bool native = true, string yaml = "[Show, Other]")
    {
        var h = await Harness.Start(series: ["Show", "Other"], yaml: yaml, plugins: plugins, tasks: tasks ?? TemplatedTask, clock: clock, settings: settings,
            services: services, import: false);
        Operator(h);
        h.Sql(h.Fixture.DatabasePath, SequenceSource + $"UPDATE series_episodes SET identifier='{begin}',number={begin} WHERE id=1;" + releases);
        await h.Restart();
        if (!native) return h;
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        await RemovePython(h);
        Grant(h);
        return h;
    }

    private static (string?, string?) Outcome(JsonElement record, string title)
    {
        var entry = Entry(record, title);
        return (entry.GetProperty("status").GetString(), entry.GetProperty("reason").GetString());
    }

    private static string Folder(string series, int year) => $"/downloads/series/{series}/Season {year}";

    // ---------- Begin-only history ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequenceBeginOnlyHistoryAcquiresFromItsBeginAndBecomesHistory(bool scheduled)
    {
        await using var h = await Subscription("10");
        string below = Number("009"), at = Number("010"), above = Number("011");
        var series = h.Store.ResolveSeries(h.Owner, "Show")!;
        Assert.Equal((NativeHistoryState.Complete, "10"), (series.HistoryState, series.BeginIdentifier));
        Assert.Empty(h.Unified().Releases);

        h.Feed.Titles = [below, at, above];
        JsonElement record;
        if (scheduled)
        {
            Assert.Equal(ScheduleOccurrenceState.Finished, (await Scheduled(h, "sequence", "fixture_task")).State);
            record = JsonSerializer.SerializeToElement(h.History.List(h.Owner).Single(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        else record = await h.Run([below, at, above]);

        Assert.Equal("filtered-out", Status(record, below));
        Assert.Equal(SequenceAdded, Outcome(record, at));
        Assert.Equal(SequenceAdded, Outcome(record, above));
        Assert.Equal(["Show|10|handed-off", "Show|11|handed-off"], SequenceIntents(h));
        // Each was discovered before it was handed off, once, and what was below the begin was seen too.
        Assert.Equal(["discovered|9|0", "discovered|10|0", "discovered|11|0", "handed-off|10|0", "handed-off|11|0"], SequenceEvents(h));
        Assert.Equal([Folder("Show", DateTime.UtcNow.Year), Folder("Show", DateTime.UtcNow.Year)], h.Daemon.Directories);
        var unified = h.Unified();
        Assert.Empty(unified.Refusals);
        Assert.Equal([("9", false), ("10", true), ("11", true)], unified.Releases.Select(r => (r.Episode, r.Held)));

        // It is still what was imported, never an empty start, and it decides what follows.
        await h.Restart();
        Assert.Equal(series, h.Store.ResolveSeries(h.Owner, "Show"));
        string[] next = [Number("10", "BBBB"), Number("011", "CCCCC"), Number("12")];
        var again = await h.Run(next);
        Assert.Equal(["filtered-out", "filtered-out", "submitted"], next.Select(t => Status(again, t)));
        Assert.Equal(3, h.Daemon.Directories.Count);
        Assert.Equal(0, h.Events.Replay(h.Owner));
    }

    /// <summary>
    /// What the begin was verified by changes while the execution is already at the daemon: before
    /// the reservation, and after it and before the add.
    /// </summary>
    [Theory]
    [InlineData("verify", "begin")]
    [InlineData("find", "begin")]
    [InlineData("verify", "numbering")]
    [InlineData("find", "numbering")]
    [InlineData("verify", "source")]
    [InlineData("find", "source")]
    [InlineData("verify", "frozen")]
    [InlineData("verify", "authority")]
    [InlineData("find", "authority")]
    public async Task SequenceEvidenceChangedDuringTheSubmissionSendsNothing(string at, string change)
    {
        await using var h = await Subscription();
        var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
        var done = false;
        h.Daemon.At = call =>
        {
            if (call != at || done) return;
            done = true;
            switch (change)
            {
                case "begin": h.Store.SetSeriesBegin(h.Owner, id, "40"); break;
                case "numbering": h.Sql(h.State, $"UPDATE native_series SET identification='ep' WHERE id='{id}'"); break;
                // The same begin, imported from something else.
                case "source": h.Sql(h.State, $"UPDATE native_import_runs SET source_fingerprint='sha256:{new string('0', 64)}'"); break;
                case "frozen": FreezeAsEarlierBuild(h, id); break;
                default: h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", "another-account", h.History.IntentWatermark()); break;
            }
        };
        var record = await h.Run([Numeric]);
        Assert.True(done);
        Assert.Contains(Status(record, Numeric), new[] { "failed", "blocked" });
        Assert.Equal(0, Adds(h));
        Assert.Empty(Reservations(h));
        Assert.Equal(at == "verify" ? [] : ["Show|42|not-submitted"], SequenceIntents(h));
        Assert.DoesNotContain(h.Unified().Releases, r => r.Held);
    }

    [Fact]
    public async Task SequenceSubmissionAndImportOfTheSameHistoryExcludeEachOther()
    {
        await using var h = await Subscription();
        var imports = h.Factory.Services.GetRequiredService<SeriesImportService>();
        var codes = new List<string>();
        // From the evaluation before the reservation until the add was answered, at every step.
        h.Daemon.At = _ => codes.Add(Assert.Throws<SeriesImportProblem>(() => imports.Import(h.Owner, default)).Message);
        Assert.Equal("submitted", Status(await h.Run([Numeric]), Numeric));
        Assert.Equal(Enumerable.Repeat("series-import-busy", 4), codes);
        h.Daemon.At = null;

        using (imports.TryHold(h.Owner))
        {
            var held = await h.Run([Number("043"), Unrelated]);
            Assert.Equal(("blocked", "series-import-busy"), Outcome(held, Number("043")));
            // An episode was never held to this, and is not now.
            Assert.Equal("submitted", Status(held, Unrelated));
        }
        // Another account's import concerns another history. Withheld is not a failure to remember.
        using (imports.TryHold("another-owner"))
            Assert.Equal("submitted", Status(await h.Run([Number("043")]), Number("043")));
        Assert.Equal(["Show|42|handed-off", "Other|S01E01|handed-off", "Show|43|handed-off"], SequenceIntents(h));
    }

    [Theory]
    [InlineData("frozen")]
    [InlineData("incomplete")]
    [InlineData("unverified")]
    public async Task SequenceBeginOnlyHistoryThatIsNotVerifiedAuthorizesNothing(string kind)
    {
        await using var h = await Subscription();
        var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
        if (kind == "frozen") FreezeAsEarlierBuild(h, id);
        else if (kind == "incomplete") h.Sql(h.State, $"UPDATE native_series SET history_state='incomplete' WHERE id='{id}'");
        else h.Sql(h.State, $"UPDATE native_series_source SET digest=NULL,digest_format=NULL WHERE series_id='{id}'");
        using (var confirmed = await ConfirmPlan(h, await PlanOnly(h, Numeric)))
            if (confirmed.IsSuccessStatusCode) Assert.Equal("blocked", Status(await confirmed.Content.ReadFromJsonAsync<JsonElement>(), Numeric));
            else Assert.Contains("series-authority-outstanding", await confirmed.Content.ReadAsStringAsync());
        Assert.Empty(IntentRows(h));
        Assert.Empty(Reservations(h));
        Assert.Equal(0, h.Acquirer.Calls);
    }

    /// <summary>Python still owns its library before the activation: only what it downloaded is a history there.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SequenceUnderLegacyAuthorityNeedsADownloadedRelease(int? release)
    {
        var downloaded = release == 1;
        await using var h = await Subscription(native: false, releases: release is null ? ""
            : $"INSERT INTO episode_releases VALUES(7,1,'720p hdtv h264',0,{release},'Show.001.720p.HDTV.x264','2020');");
        var record = await h.Run([Numeric]);
        Assert.Equal(downloaded ? SequenceAdded : ("blocked", AcquisitionIdentity.BeginOnlyUnverified), Outcome(record, Numeric));
        Assert.Equal(downloaded ? 1 : 0, Adds(h));
        if (downloaded) Assert.NotEqual("submitted", Status(await h.Run([NumericOther]), NumericOther));
        Assert.Equal(downloaded ? 1 : 0, Adds(h));
    }

    // ---------- Controlled and scheduled execution ----------

    [Fact]
    public async Task SequenceExecutionsKeepOneReleasePerNumberAndFollowPropers()
    {
        await using var h = await SequenceHarness("[{Show: {propers: yes}}, Other]");
        var plan = await PlanOnly(h, Numeric, NumericOther, Number("43"), Unrelated);
        Assert.Equal("eligible", Status(plan, Number("43")));
        Assert.Empty(IntentRows(h));
        using (var confirmed = await ConfirmPlan(h, plan)) Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        // One release of 42, the next number and the episode of the other series, each its own identity.
        Assert.Equal(["Other|S01E01|handed-off", "Show|42|handed-off", "Show|43|handed-off"], SequenceIntents(h).Order());
        Assert.Equal(3, Adds(h));

        // The same number with another torrent, padded or not, by either way in.
        foreach (var title in new[] { Number("42", "CCCCC"), Number("0042", "DDDDDD") })
            Assert.NotEqual("submitted", Status(await h.Run([title]), title));
        Assert.Equal(3, Adds(h));
        h.Feed.Titles = [Number("042", "EEEEEEE"), NumericProper];
        Assert.Equal(ScheduleOccurrenceState.Finished, (await Scheduled(h, "proper", "fixture_task")).State);
        Assert.Equal(4, Adds(h));
        Assert.Equal([("42", 0), ("42", 1)], h.Unified().Releases.Where(r => r is { Held: true, Episode: "42" }).Select(r => (r.Episode, r.ProperCount)));
        const string sameProper = "Show.42v2.720p.HDTV.x264-CC";
        Assert.NotEqual("submitted", Status(await h.Run([sameProper]), sameProper));
        Assert.Equal(4, Adds(h));
    }

    [Fact]
    public async Task SequenceExecutionThroughAnAliasIsTheOneOfTheCanonicalSeries()
    {
        await using var h = await SequenceHarness("[Orbit, Other]");
        var title = Number("042", name: "Orbit");
        Assert.Equal("submitted", Status(await h.Run([title]), title));
        Assert.Equal(["Show|42|handed-off"], SequenceIntents(h));
        // The other name is another task configuration, and the same number.
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("[Orbit, Other]", "[Show, Other]", StringComparison.Ordinal));
        Assert.NotEqual("submitted", Status(await h.Run([NumericOther]), NumericOther));
        Assert.Equal(1, Adds(h));
    }

    [Fact]
    public async Task SequenceOfARepeatedDownloadHistoryIsWithheldAsAnEpisodeIs()
    {
        await using var h = await SequenceHarness(releases: """
            INSERT INTO series_episodes VALUES(2,'042',0,42,'sequence',1);
            INSERT INTO episode_releases VALUES(1,2,'720p hdtv h264',0,1,'Show.042.a','2020'),(2,2,'720p hdtv h264',0,1,'Show.042.b','2020');
            """);
        Assert.Equal(("blocked", RepeatedDownloadExecution.WithheldReason), Outcome(await h.Run([Number("43")]), Number("43")));
        Assert.Empty(IntentRows(h));
        Assert.Equal(0, h.Acquirer.Calls);
    }

    /// <summary>A content filter turns to the next release of the same number, and to no other number.</summary>
    [Fact]
    public async Task SequenceContentRejectionFallsBackWithinTheNumber()
    {
        await using var h = await Subscription(plugins: ", content_filter: {require: ['*.mkv']}");
        h.Feed.Link = TorrentFile;
        // The first has no video that is wanted.
        h.Acquirer.Payload = url => url.Contains("-AAA.", StringComparison.Ordinal) ? TorrentMetainfo.Parse(TransmissionTests.Metainfo(Numeric + ".avi")) : null;
        var plan = await PlanOnly(h, Numeric, NumericOther);
        Assert.Equal("candidate", Entry(plan, NumericOther).GetProperty("fallback").GetString());
        using var confirmed = await ConfirmPlan(h, plan);
        var record = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["filtered-out", "submitted"], new[] { Numeric, NumericOther }.Select(t => Status(record, t)));
        Assert.Equal(["Show|42|handed-off"], SequenceIntents(h));
    }

    /// <summary>A magnet says nothing about its files: only a strict filter, as Python's, refuses it for that.</summary>
    [Theory]
    [InlineData("true", "filtered-out")]
    [InlineData("false", "submitted")]
    public async Task SequenceMagnetWithoutFilesMeetsTheContentFilterAsAnEpisodeDoes(string strict, string status)
    {
        await using var h = await Subscription(plugins: ", content_filter: {require: ['*.mkv'], strict: " + strict + "}");
        const string episode = "Other.S01E05.720p.HDTV.x264-AAA";
        var record = await h.Run([Numeric, episode]);
        Assert.Equal([status, status], new[] { Numeric, episode }.Select(t => Status(record, t)));
        Assert.Equal(status == "submitted" ? 2 : 0, Adds(h));
    }

    // ---------- Destination and notification metadata ----------

    /// <summary>
    /// Pinned FlexGet calls the current UTC year the season of a sequence release. The year moves
    /// the folder, never the identity, and a submission that is concluded later is not moved.
    /// </summary>
    [Fact]
    public async Task SequenceDestinationFollowsTheUtcYearAndTheIdentityDoesNot()
    {
        var clock = new Clock { Offset = new DateTimeOffset(2030, 12, 31, 23, 50, 0, TimeSpan.Zero) - DateTimeOffset.UtcNow };
        await using var h = await Subscription(clock: clock);
        Assert.Equal("submitted", Status(await h.Run([Number("7")]), Number("7")));
        var lost = await h.Run([Numeric], "response-lost");
        Assert.Equal("reconciliation-required", Status(lost, Numeric));
        Assert.Equal([Folder("Show", 2030), Folder("Show", 2030)], h.Daemon.Directories);
        var keys = Reservations(h);

        clock.Offset += TimeSpan.FromMinutes(11);
        Assert.Equal((2031, 1, 1), (clock.GetUtcNow().Year, clock.GetUtcNow().Month, clock.GetUtcNow().Day));
        await h.Restart();
        Grant(h);
        Assert.Equal("completed", (await h.Reconcile(lost)).GetProperty("status").GetString());
        // Concluded where it was sent: nothing was added or resolved again.
        Assert.Equal(2, h.Daemon.Directories.Count);
        Assert.Equal(keys, Reservations(h));
        Assert.Equal([("7", true), ("42", true)], h.Unified().Releases.Select(r => (r.Episode, r.Held)));
        // The same number next year is the same release, and the next number goes to the new folder.
        Assert.NotEqual("submitted", Status(await h.Run([NumericOther]), NumericOther));
        Assert.Equal("submitted", Status(await h.Run([Number("43"), Unrelated]), Number("43")));
        Assert.Equal([Folder("Show", 2031), Folder("Other", 1)], h.Daemon.Directories.Skip(2));
    }

    [Fact]
    public async Task SequenceDestinationWithAnotherPlaceholderStaysRefused()
    {
        await using var h = await Subscription(tasks: TemplatedTask.Replace("{{series_season}}", "{{series_episode}}", StringComparison.Ordinal));
        h.Feed.Titles = [Numeric];
        using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
        Assert.False(response.IsSuccessStatusCode);
        Assert.Contains("transmission-directory-unsupported", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, Adds(h));
    }

    private sealed class Mail : INotificationTransport, INotificationTransportFactory
    {
        public readonly List<NotificationRequest> Sent = [];
        public string Mechanism => "email";
        public Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
        { Sent.Add(request); return Task.FromResult(NotificationTransportResult.Delivered); }
        public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration) => new(this, NotificationStatus.Delivered);
    }

    [Fact]
    public async Task SequenceNotificationNamesNoEpisode()
    {
        var mail = new Mail();
        await using var h = await Subscription(services: s => { s.RemoveAll<INotificationTransportFactory>(); s.AddSingleton<INotificationTransportFactory>(mail); },
            plugins: ", notify: {entries: {what: [entries], title: '{{title}}', message: '{{series_name}}|{{series_season}}|{{series_episode}}|', " +
                "via: [{email: {to: someone@example.com, smtp_host: mail.invalid}}]}}");
        await h.Run([Numeric, Unrelated]);
        Assert.Equal(2, Adds(h));
        Assert.Equal([$"Show|{DateTime.UtcNow.Year}||", "Other|1|S01E01|"], mail.Sent.Select(r => r.Body.Trim()));
    }

    // ---------- Interruption of the whole execution ----------

    private static string KilledExecution(Harness h) => Assert.Single(h.History.List(h.Owner), r => r.Status is not "completed").Id;

    [Theory]
    // Admitted and not reserved; reserved; from the checkpoint on it may have been sent.
    [InlineData("verify", null)]
    [InlineData("find", "not-submitted")]
    [InlineData("checkpoint-pending-written", "uncertain")]
    [InlineData("add", "uncertain")]
    [InlineData("added", "uncertain")]
    // The outcome is durable; its event and the end of the receipt are not.
    [InlineData("BeforeEvent:handed-off", "handed-off")]
    public async Task SequenceExecutionOfAKilledProcessIsWhatItsLedgerSays(string point, string? state)
    {
        await using var h = await Subscription();
        await KillAt(h, "sequence-run", point);
        await Reopen(h);

        Assert.Equal("paired", Pairing(h).Inspect().State);
        Assert.Equal(state is null ? [] : [$"Show|42|{state}"], SequenceIntents(h));
        var held = Reservations(h);
        Assert.Equal(state is null or "not-submitted" ? 0 : 2, held.Length);
        h.Events.Project(h.Owner);
        Assert.Equal(state is null ? ["discovered|42|0"] : ["discovered|42|0", state + "|42|0"], SequenceEvents(h));
        Assert.Equal(0, h.Events.Replay(h.Owner));
        // Nothing the number was verified by was changed by the interruption.
        var series = h.Store.ResolveSeries(h.Owner, "Show")!;
        Assert.Equal((NativeHistoryState.Complete, "1"), (series.HistoryState, series.BeginIdentifier));

        var id = state == "uncertain" ? KilledExecution(h) : "";
        var again = await h.Run([NumericOther]);
        if (state is null or "not-submitted")
        {
            Assert.Equal("submitted", Status(again, NumericOther));
            Assert.Equal(1, Adds(h));
            return;
        }
        Assert.NotEqual("submitted", Status(again, NumericOther));
        Assert.Equal(0, Adds(h));
        Assert.Equal(held, Reservations(h));
        if (state != "uncertain") return;

        // Not being there is no proof, however often it is asked; being there concludes it once.
        for (var i = 0; i < 2; i++)
            Assert.Equal("reconciliation-required", (await PostOk(h, $"/api/execution/history/{id}/reconcile", new { })).GetProperty("status").GetString());
        Assert.Equal(held, Reservations(h));
        Assert.NotEqual("submitted", Status(await h.Run([Number("42", "CCCCC")]), Number("42", "CCCCC")));
        h.Daemon.Torrents.Add(TorrentMetainfo.Magnet(Magnet(Numeric)).Hash);
        for (var i = 0; i < 2; i++)
            Assert.Equal("completed", (await PostOk(h, $"/api/execution/history/{id}/reconcile", new { })).GetProperty("status").GetString());
        Assert.Equal(["Show|42|handed-off"], SequenceIntents(h));
        Assert.Equal([("42", true)], h.Unified().Releases.Where(x => x.Held).Select(x => (x.Episode, x.Held)));
        Assert.Equal(0, Adds(h));
        Assert.Equal("submitted", Status(await h.Run([Number("43")]), Number("43")));
    }

    [Fact]
    public async Task SequenceProperExecutionOfAKilledProcessKeepsBothHolders()
    {
        await using var h = await Subscription(yaml: "[{Show: {propers: yes}}, Other]");
        Assert.Equal("submitted", Status(await h.Run([Numeric]), Numeric));
        var original = Reservations(h);
        await KillAt(h, "sequence-run-proper", "added");
        await Reopen(h);
        Assert.Equal(["Show|42|handed-off", "Show|42|uncertain"], SequenceIntents(h));
        Assert.Equal(original, original.Intersect(Reservations(h)));
        var id = KilledExecution(h);
        const string higher = "Show.042v3.720p.HDTV.x264-AAAAA";
        Assert.NotEqual("submitted", Status(await h.Run([higher]), higher));
        h.Daemon.Torrents.Add(TorrentMetainfo.Magnet(Magnet(NumericProper)).Hash);
        await PostOk(h, $"/api/execution/history/{id}/reconcile", new { });
        Assert.Equal([("42", 0), ("42", 1)], h.Unified().Releases.Where(x => x.Held).Select(x => (x.Episode, x.ProperCount)));
    }
}
