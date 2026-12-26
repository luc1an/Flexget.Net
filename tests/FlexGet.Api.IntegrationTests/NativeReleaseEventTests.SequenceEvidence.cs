using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4B.5B.4: what a sequence release is attributed to when a person adds it by hand, when its
/// files are already mounted, and when an operator records evidence about the past.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private static string TorrentFile(string title) => "https://fixture.invalid/manual/" + title + ".torrent";

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Manual(Harness h, string path, object body)
    {
        using var response = await h.Client.PostAsJsonAsync("/api/execution/manual/" + path, body);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static string? Id(JsonElement plan) => plan.GetProperty("id").GetString();

    /// <summary>A torrent file of several files.</summary>
    private static ITorrentPayload Files(string name, params string[] files)
    {
        static string Text(string value) => Encoding.UTF8.GetByteCount(value) + ":" + value;
        return TorrentMetainfo.Parse(Encoding.UTF8.GetBytes("d4:infod5:filesl" + string.Concat(files.Select(f => "d6:lengthi1e4:pathl" + Text(f) + "ee")) +
            "e4:name" + Text(name) + "12:piece lengthi16384e6:pieces20:01234567890123456789ee"));
    }

    // ---------- Manual addition ----------

    [Fact]
    public async Task SequenceManualAdditionFromASimulationIsTheVerifiedNumber()
    {
        await using var h = await Subscription();
        h.Acquirer.Payload = _ => TorrentMetainfo.Parse(TransmissionTests.Metainfo(Numeric + ".mkv"));
        var simulation = await Simulate(h, Numeric);
        Assert.True(Entry(simulation, Numeric).GetProperty("downloadAvailable").GetBoolean());
        var (status, plan) = await Manual(h, "inspect-simulation", new { simulationId = simulation.GetProperty("simulationId").GetString(), entryId = "E1" });
        Assert.True(status == HttpStatusCode.OK, plan.GetRawText());
        var c = plan.GetProperty("classification");
        Assert.Equal(("SeriesEpisode", "Show", "42"), (plan.GetProperty("selectedKind").GetString(), c.GetProperty("series").GetString(), c.GetProperty("sequenceNumber").GetString()));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (c.GetProperty("season").ValueKind, c.GetProperty("episode").ValueKind));
        Assert.Equal("/volume1/video/Series/Show/S" + DateTime.UtcNow.Year, plan.GetProperty("destination").GetString());
        // It is that number, or it is not added.
        foreach (var kind in new[] { "Unknown", "Movie", "SeriesSeasonPack" })
            Assert.Equal("manual-sequence-release-kind-fixed", Error((await Manual(h, "selection", new { planId = Id(plan), kind })).Body));
        var receipt = (await Manual(h, "confirm", new { planId = Id(plan), confirm = true })).Body;
        var entry = receipt.GetProperty("entries")[0];
        Assert.Equal("submitted", entry.GetProperty("status").GetString());
        var manual = entry.GetProperty("manual");
        Assert.Equal("42", manual.GetProperty("sequenceNumber").GetString());
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (manual.GetProperty("season").ValueKind, manual.GetProperty("episode").ValueKind));
        Assert.Equal(["Show|42|handed-off"], SequenceIntents(h));
        Assert.Equal(2, Reservations(h).Length);
        h.Acquirer.Payload = null;

        // A task leaves the number alone from now on, with the receipt and without it, and the next one is free.
        Assert.Equal("episode-manually-submitted", Entry(await Simulate(h, NumericOther), NumericOther).GetProperty("reason").GetString());
        using (await h.Client.DeleteAsync("/api/execution/history/" + Id(receipt))) { }
        Assert.NotEqual("submitted", Status(await h.Run([NumericOther]), NumericOther));
        Assert.Equal("submitted", Status(await h.Run([Number("43")]), Number("43")));
        Assert.Equal(2, Adds(h));
    }

    /// <summary>The address a simulated entry was opened by has to lead to the release it was verified as.</summary>
    [Theory]
    [InlineData("Show.043.720p.mkv")]
    [InlineData("Show.S01E42.720p.mkv")]
    [InlineData("Different.042.720p.mkv")]
    [InlineData(null)]
    public async Task SequenceManualAdditionOfAnotherPayloadThanSimulatedIsRefused(string? payload)
    {
        await using var h = await Subscription();
        var simulation = await Simulate(h, Numeric);
        h.Acquirer.Payload = _ => payload is null ? TorrentMetainfo.Magnet(Magnet(Numeric)) // no metadata to verify anything by
            : TorrentMetainfo.Parse(TransmissionTests.Metainfo(payload));
        var (status, body) = await Manual(h, "inspect-simulation", new { simulationId = simulation.GetProperty("simulationId").GetString(), entryId = "E1" });
        Assert.Equal((HttpStatusCode.Conflict, AcquisitionIdentity.SequenceUnverified), (status, Error(body)));
        Assert.Empty(IntentRows(h));
    }

    [Theory]
    [InlineData("Show")]
    [InlineData("Orbit")]
    public async Task SequenceManualAdditionCannotPassAHeldNumber(string name)
    {
        await using var h = await SequenceHarness();
        // Held by what Python downloaded, and by what a task submitted here.
        Assert.Equal("submitted", Status(await h.Run([Numeric]), Numeric));
        foreach (var number in new[] { "010", "42" })
        {
            var (_, plan) = await Manual(h, "inspect", new { url = TorrentFile(Number(number, "MAN", name)) });
            Assert.Equal("sequence-number-already-acquired", plan.GetProperty("restriction").GetString());
            var (status, body) = await Manual(h, "confirm", new { planId = Id(plan), confirm = true });
            Assert.Equal((HttpStatusCode.Conflict, "sequence-number-already-acquired"), (status, Error(body)));
        }
        // Nor by what was added by hand and is in no history: the reservation itself refuses it.
        async Task<JsonElement> Add(string title)
        {
            var (_, plan) = await Manual(h, "inspect", new { url = TorrentFile(title) });
            return (await Manual(h, "confirm", new { planId = Id(plan), confirm = true })).Body.GetProperty("entries")[0];
        }
        Assert.Equal("submitted", (await Add(Number("044", "MAN", name))).GetProperty("status").GetString());
        var held = Reservations(h);
        var second = await Add(Number("44", "MANUAL", name == "Show" ? "Orbit" : "Show"));
        Assert.Equal(("native-receipt-present", "durable-submission-reservation-present"), (second.GetProperty("status").GetString(), second.GetProperty("reason").GetString()));
        Assert.Equal(held, Reservations(h));
        Assert.Equal(2, Adds(h));
    }

    [Fact]
    public async Task SequenceManualAdditionIsRefusedUnlessEveryNameIsOneNumberOfOneSeries()
    {
        await using var h = await Harness.Start(series: ["Show", "Other", "Second Show"], yaml: "[Show, Other]", import: false);
        Operator(h);
        h.Sql(h.Fixture.DatabasePath, SequenceSource + """
            UPDATE series SET identified_by='sequence' WHERE id=3;
            INSERT INTO series_episodes VALUES(3,'3',0,3,'sequence',3);
            INSERT INTO episode_releases VALUES(3,3,'720p hdtv h264',0,1,'Second.Show.003','2020');
            INSERT INTO series_alternate_names VALUES(1,'Twin','twin',1);
            """);
        await h.Restart();
        Assert.Equal(HttpStatusCode.OK, (await InstallationTransition(h)).Status);
        await RemovePython(h);
        async Task Refused(string why, ITorrentPayload payload)
        {
            h.Acquirer.Payload = _ => payload;
            var (_, plan) = await Manual(h, "inspect", new { url = "https://fixture.invalid/any.torrent" });
            Assert.False(plan.GetProperty("classification").TryGetProperty("sequenceNumber", out _), why);
            (_, plan) = await Manual(h, "selection", new { planId = Id(plan), kind = "SeriesEpisode" });
            Assert.True(AcquisitionIdentity.SequenceUnverified == plan.GetProperty("restriction").GetString(), why);
            var (status, body) = await Manual(h, "confirm", new { planId = Id(plan), confirm = true });
            Assert.Equal((HttpStatusCode.Conflict, AcquisitionIdentity.SequenceUnverified), (status, Error(body)));
            Assert.Empty(IntentRows(h));
            Assert.Empty(Reservations(h));
        }
        await Refused("two series", Files("Show.042.720p", "Show.042.720p.mkv", "Second.Show.042.720p.mkv"));
        await Refused("two numbers", Files("Show.042.720p", "Show.042.720p.mkv", "Show.043.720p.mkv"));
        await Refused("a number and an episode", Files("Show.042.720p", "Show.042.720p.mkv", "Show.S01E42.720p.mkv"));
        await Refused("a file that says nothing", Files("Show.042.720p", "video.mkv"));
        await Refused("an episode", TorrentMetainfo.Parse(TransmissionTests.Metainfo("Show.S01E42.720p.mkv")));
        await Refused("a link's own name", TorrentMetainfo.Magnet(Magnet(Numeric) + "&dn=" + Numeric));

        // Several names of the one number are that number.
        h.Acquirer.Payload = _ => Files("Twin.042.720p", "Show.42.720p.mkv", "readme.nfo");
        var (_, agreed) = await Manual(h, "inspect", new { url = "https://fixture.invalid/any.torrent" });
        Assert.Equal("42", agreed.GetProperty("classification").GetProperty("sequenceNumber").GetString());
        var added = (await Manual(h, "confirm", new { planId = Id(agreed), confirm = true })).Body;
        Assert.Equal("submitted", added.GetProperty("entries")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task SequenceManualAdditionLeavesOtherAdditionsAsTheyWere()
    {
        await using var h = await Subscription();
        async Task<string?> Add(string title, string? kind = null)
        {
            var (_, plan) = await Manual(h, "inspect", new { url = TorrentFile(title) });
            Assert.False(plan.GetProperty("classification").TryGetProperty("sequenceNumber", out _));
            if (kind is not null) (_, plan) = await Manual(h, "selection", new { planId = Id(plan), kind });
            var entry = (await Manual(h, "confirm", new { planId = Id(plan), confirm = true })).Body.GetProperty("entries")[0];
            Assert.False(entry.GetProperty("manual").TryGetProperty("sequenceNumber", out _));
            return entry.GetProperty("status").GetString();
        }
        // Digits in a name no sequence series has, an episode, a movie, and a name without a number.
        Assert.Equal("submitted", await Add("Unrelated.042.720p.HDTV", "SeriesEpisode"));
        Assert.Equal("submitted", await Add("Unrelated.043.720p.HDTV", "Unknown"));
        Assert.Equal("submitted", await Add("Other.S01E05.720p.HDTV"));
        Assert.Equal("submitted", await Add("Some.Film.2020.1080p"));
        Assert.Equal("submitted", await Add("Show.extras", "Unknown"));
        Assert.Equal(["||handed-off", "||handed-off", "Other|S01E05|handed-off", "||handed-off", "||handed-off"], SequenceIntents(h));
        // An episode may be added by hand again; the series of numbers is not concerned by any of it.
        Assert.Equal("submitted", await Add("Other.S01E05.1080p.HDTV"));
        Assert.Equal("submitted", Status(await h.Run([Numeric]), Numeric));
    }

    [Theory]
    [InlineData("legacy", "sequence-manual-requires-native-history")]
    [InlineData("frozen", null)]
    [InlineData("import", "series-import-busy")]
    public async Task SequenceManualAdditionIsNotAdmittedPastTheHistory(string kind, string? reason)
    {
        await using var h = await Subscription(native: kind != "legacy");
        if (kind == "legacy") h.Import();
        if (kind == "frozen") FreezeAsEarlierBuild(h, h.Store.ResolveSeries(h.Owner, "Show")!.Id);
        using var turn = kind == "import" ? h.Factory.Services.GetRequiredService<SeriesImportService>().TryHold(h.Owner) : null;
        var (status, plan) = await Manual(h, "inspect", new { url = TorrentFile(Numeric) });
        if (status == HttpStatusCode.OK)
        {
            Assert.Equal("42", plan.GetProperty("classification").GetProperty("sequenceNumber").GetString());
            (status, plan) = await Manual(h, "confirm", new { planId = Id(plan), confirm = true });
        }
        Assert.Equal(HttpStatusCode.Conflict, status);
        if (reason is not null) Assert.Equal(reason, Error(plan));
        Assert.Empty(IntentRows(h));
        Assert.Equal(0, Adds(h));
    }

    // ---------- Mounted media ----------

    /// <summary>The assessed task: bare series, an inventory, a content filter and a templated folder.</summary>
    private static async Task<(Harness Harness, string Media)> Mounted(params string[] files)
    {
        var media = Directory.CreateTempSubdirectory("flexget-api-test-media-").FullName;
        foreach (var file in files)
            if (file.EndsWith('/')) Directory.CreateDirectory(Path.Combine(media, file));
            else File.WriteAllText(Path.Combine(media, file), "synthetic");
        var h = await Subscription(plugins: ", exists_series: {path: /synthetic-media, allow_different_qualities: better}, content_filter: {require: ['*.mkv', '*.avi']}",
            settings: new() { ["FLEXGET_SERIES_MOUNTS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["/synthetic-media"] = media }) },
            releases: "INSERT INTO series_alternate_names VALUES(1,'Orbit','orbit',1);", yaml: "[{Show: {alternate_name: [Orbit]}}, Other]");
        h.Feed.Link = TorrentFile;
        return (h, media);
    }

    [Theory]
    [InlineData("Show.42.720p.HDTV.x264.mkv", "filtered-out")]
    [InlineData("Show.042.1080p.HDTV.x264.mkv", "filtered-out")]
    [InlineData("Show.042v2.720p.HDTV.x264.mkv", "filtered-out")]
    // The policy takes a better quality, another number is another file, and a stranger is none.
    [InlineData("Show.42.480p.HDTV.x264.mkv", "submitted")]
    [InlineData("Show.43.720p.HDTV.x264.mkv", "submitted")]
    [InlineData("Different.42.720p.HDTV.x264.mkv", "submitted")]
    // As Python, which reads files by the name of the series and by no other it has.
    [InlineData("Orbit.042.720p.HDTV.x264.mkv", "submitted")]
    // The folders of the series of a library, which is what the assessed task scans.
    [InlineData("Show/", "submitted")]
    [InlineData("Another Show/", "submitted")]
    // A name of the series that is read as no number, or as an episode, decides nothing.
    [InlineData("Show.0042.1080p.HDTV.x264.mkv", "blocked")]
    [InlineData("Show.2x05.720p.HDTV.x264.mkv", "blocked")]
    [InlineData("Show.S01E42.720p.HDTV.x264.mkv", "blocked")]
    public async Task SequenceMountedMediaDecidesByTheNumber(string file, string status)
    {
        var (h, media) = await Mounted(file);
        await using var _ = h;
        try
        {
            var record = await h.Run([Numeric]);
            Assert.Equal(status, Status(record, Numeric));
            if (status == "filtered-out") Assert.Equal("EpisodeExists", Entry(record, Numeric).GetProperty("reason").GetString());
            Assert.Equal(status == "submitted" ? 1 : 0, Adds(h));
            Assert.Equal(status == "blocked" ? "blocked" : "submitted", Status(await h.Run([Number("044")]), Number("044")));
        }
        finally { Directory.Delete(media, true); }
    }

    [Theory]
    [InlineData("Show.042.720p.HDTV.x264.mkv", "submitted")]
    [InlineData("Show.042v2.720p.HDTV.x264.mkv", "filtered-out")]
    [InlineData("Show.042v3.720p.HDTV.x264.mkv", "filtered-out")]
    public async Task SequenceMountedMediaYieldsToAHigherProperOnly(string file, string status)
    {
        var (h, media) = await Mounted(file);
        await using var _ = h;
        try
        {
            Assert.Equal(status, Status(await h.Run([NumericProper]), NumericProper));
        }
        finally { Directory.Delete(media, true); }
    }

    [Fact]
    public async Task SequenceMountedMediaThatCannotBeReadAcquiresNothing()
    {
        var (h, media) = await Mounted();
        await using var _ = h;
        Directory.Delete(media, true);
        Assert.Equal("blocked", Status(await h.Run([Numeric]), Numeric));
        Assert.Equal((0, 0), (Adds(h), h.Acquirer.Calls));
        // An inventory past its bound is as little known as a missing one.
        Directory.CreateDirectory(media);
        try
        {
            for (var i = 0; i <= InventoryLimits.Default.MaximumEntries; i++) File.WriteAllText(Path.Combine(media, i + ".mkv"), "");
            Assert.Equal("blocked", Status(await h.Run([Numeric]), Numeric));
            Assert.Equal((0, 0), (Adds(h), h.Acquirer.Calls));
        }
        finally { Directory.Delete(media, true); }
    }

    // ---------- Evidence about the past ----------

    [Fact]
    public async Task SequenceExternalEvidenceIsTakenOnlyInTheNumberingOfTheSeries()
    {
        await using var h = await Subscription();
        ExternalEpisodeProposal Presence(string series, string episode) => new(h.Store.ResolveSeries(h.Owner, series)!.Id, episode, "operator-presence",
            "synthetic-external-library", "Synthetic attestation", "Synthetic reviewed evidence");
        async Task<string> Refused(string series, string episode) =>
            (await Assert.ThrowsAsync<RecoveryProblem>(() => External(h).Preview(h.Owner, Presence(series, episode), default))).Message;
        Assert.Equal("external-identification-mismatch", await Refused("Show", "S01E42"));
        Assert.Equal("external-identification-mismatch", await Refused("Other", "42"));
        Assert.Equal("external-evidence-input-invalid", await Refused("Show", "042"));
        await RegisterExternal(h, Presence("Show", "42"));
        var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
        Assert.Equal("42", Assert.Single(h.Store.ExternalEvidence(h.Owner, id)).Episode);
        Assert.Empty(h.Store.ExternalEvidence("another-owner", id));
        // Presence has no place in an order: the series is withheld, as an episodic one is.
        Assert.Contains(h.Unified().Refusals, r => r.Code == "external-episode-evidence-unordered");
        Assert.NotEqual("submitted", Status(await h.Run([Number("43")]), Number("43")));
    }

    [Fact]
    public async Task SequenceMediaObservationRecordsNumbersAndNoEpisodes()
    {
        var (h, media) = await Mounted("Show.042.720p.mkv", "Orbit.43.720p.mkv", "Show.S01E07.720p.mkv", "Different.44.mkv", "Other.S01E01.mkv");
        await using var _ = h;
        try
        {
            async Task<string[]> Observed(string series)
            {
                var view = JsonSerializer.SerializeToElement(await External(h).PreviewFilesystem(h.Owner, new(h.Store.ResolveSeries(h.Owner, series)!.Id, "T1"), default));
                return [.. view.GetProperty("episodes").EnumerateArray().Select(e => e.GetString()!)];
            }
            Assert.Equal(["42", "43"], await Observed("Show"));
            Assert.Equal(["S01E01"], await Observed("Other"));
        }
        finally { Directory.Delete(media, true); }
    }

    /// <summary>A sequence series whose history could not be taken over: its valid rows are numbers, and nothing else.</summary>
    [Theory]
    [InlineData("42", "ordered-release-evidence")]
    [InlineData("41", "contradictory")]
    [InlineData("S01E42", "mapping-insufficient")]
    public async Task SequenceHistoricalReconciliationMapsARowToItsOwnNumber(string identifier, string outcome)
    {
        await using var h = await Harness.Start(series: ["Show", "Other"], yaml: "[Show, Other]", import: false);
        h.Sql(h.Fixture.DatabasePath, SequenceSource + """
            UPDATE series_episodes SET number=2 WHERE id=1;
            INSERT INTO series_episodes VALUES(2,'042',0,42,'sequence',1);
            INSERT INTO episode_releases VALUES(7,2,'720p hdtv h264',0,0,'Show.042.720p.HDTV.x264','2020');
            """);
        new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
        var series = h.Store.ResolveSeries(h.Owner, "Show")!;
        Assert.Equal(NativeHistoryState.Incomplete, series.HistoryState);
        var view = RJson(await Reconciler(h).Preview(h.Owner, new(series.Id, [Map(2, "episode", identifier)], "Synthetic proposal"), default));
        var row = view.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("sourceRowId").GetInt64() == 2);
        Assert.Equal(outcome, row.GetProperty("outcome").GetString());
        Assert.Equal(outcome == "ordered-release-evidence", view.GetProperty("eligible").GetBoolean());
    }
}
