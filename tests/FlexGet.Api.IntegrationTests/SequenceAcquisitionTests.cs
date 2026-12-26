using System.Net;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4B.5B.3: the durable identity, reservation and outcome of a sequence release, below the
/// admission of an execution. The real RPC client runs over
/// a fake daemon; the submission service, the ledger and the reconciliation are the production
/// ones, and the ledger is closed and opened again as a restart would.
/// </summary>
public sealed class SequenceAcquisitionTests : IDisposable
{
    private const string Owner = "owner";
    private const string Quality = "720p hdtv h264";
    private const string Held = "durable-submission-reservation-present";
    private const string Added = "{\"result\":\"success\",\"arguments\":{\"torrent-added\":{\"id\":7,\"hashString\":\"{hash}\"}}}";

    private sealed class Crash : Exception;

    /// <summary>The fake daemon. Each RPC call gets its own handler, as the client disposes it.</summary>
    private sealed class Handler(SequenceAcquisitionTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            switch (body.RootElement.GetProperty("method").GetString())
            {
                case "session-get": return Reply("{\"result\":\"success\",\"arguments\":{\"rpc-version\":17,\"start-added-torrents\":true}}");
                case "torrent-get":
                    var wanted = body.RootElement.GetProperty("arguments").GetProperty("ids").EnumerateArray().Select(i => i.GetString()!).ToArray();
                    return Reply("{\"result\":\"success\",\"arguments\":{\"torrents\":[" + string.Join(',', wanted.Where(test.torrents.Contains)
                        .Select(hash => $"{{\"id\":7,\"hashString\":\"{hash}\"}}")) + "]}}");
                case "torrent-add":
                    Interlocked.Increment(ref test.adds);
                    var hash = body.RootElement.GetProperty("arguments").GetProperty("filename").GetString()![^40..];
                    return await test.onAdd(hash, cancellation);
                default: throw new InvalidOperationException("unexpected-rpc");
            }
        }
    }

    private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-s4b5b3-" + Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> torrents = [];
    private IConfiguration configuration;
    private ExecutionHistoryStore store;
    private int adds;
    private Func<string, CancellationToken, Task<HttpResponseMessage>> onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));

    public SequenceAcquisitionTests()
    {
        Directory.CreateDirectory(folder);
        configuration = Configuration(9091);
        store = new(configuration);
    }

    public void Dispose()
    {
        store.Dispose();
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    private IConfiguration Configuration(int port) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FLEXGET_EXECUTION_DB"] = Ledger,
        ["FLEXGET_STATE_DB"] = Path.Combine(folder, "state.sqlite"),
        ["FLEXGET_TRANSMISSION_ENABLED"] = "true",
        ["FLEXGET_TRANSMISSION_RPC_URL"] = $"http://127.0.0.1:{port}/transmission/rpc"
    }).Build();

    private string Ledger => Path.Combine(folder, "executions.sqlite");
    private TransmissionSettings Settings => TransmissionSettings.Read(configuration) with { TimeoutSeconds = 1 };
    private TransmissionClient Client => new(() => new Handler(this));
    private TransmissionSubmissionService Service => new(Client, store, configuration);

    private static HttpResponseMessage Reply(string body, string hash = "", int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(body.Replace("{hash}", hash, StringComparison.Ordinal), Encoding.UTF8, "application/json") };

    private static string Hash(string value) => Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(value)));

    private void Reopen()
    {
        store.Dispose();
        store = new(configuration);
    }

    /// <summary>The number as the parser and the typed contract read it, whatever its padding.</summary>
    private static string Number(string spelling)
    {
        var parsed = OfflineSeriesParser.Parse($"Orbit.{spelling}.720p.HDTV.x264-AAA", "Orbit", new(SeriesIdentification.Sequence)).Value!;
        Assert.Equal("sequence", parsed.IdType);
        return parsed.PackIdentifier;
    }

    private string[] Keys(string number, params string[] names) => AcquisitionIdentity.Keys(store.Identity, Service.Endpoint(Settings),
        sequence: true, number, names.Length > 0 ? names : ["Orbit"]);

    private string[] EpisodeKeys(string episode, string name = "Orbit") =>
        AcquisitionIdentity.Keys(store.Identity, Service.Endpoint(Settings), sequence: false, episode, name);

    private static ExecutionRecord Record(string id, string hash) => new(id, "fixture_task", "src", "execute", "running", DateTimeOffset.UtcNow, null,
        [new("E1", "title " + id, "accepted", "acquiring", "fixture", hash)]);

    /// <summary>One submission of one release, under its own execution and, unless given, its own torrent.</summary>
    private ExecutionEntry Submit(string execution, string[] keys, string identifier, int proper = 0, string quality = Quality, string owner = Owner,
        string? hash = null, string name = "Orbit", bool propers = true, Action? beforeSend = null)
    {
        hash ??= Hash(execution);
        var record = Record(execution, hash);
        store.Save(owner, record);
        var service = Service;
        var settings = Settings;
        // Off the test's synchronization context: the service blocks on the asynchronous client.
        return Task.Run(() => service.Submit(owner, record, 0, TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + hash), settings, keys, beforeSend ?? (() => { }),
            default, null, new ReleaseIdentity(name, "Orbit", identifier, quality, proper, ReleaseIdentity.Digest("title " + execution)),
            new(keys, propers))).GetAwaiter().GetResult();
    }

    private (string, string) Sequence(string execution, string spelling, int proper = 0, string quality = Quality, string owner = Owner,
        string? hash = null, bool propers = true, Action? beforeSend = null)
    {
        var number = Number(spelling);
        var entry = Submit(execution, Keys(number), number, proper, quality, owner, hash, propers: propers, beforeSend: beforeSend);
        return (entry.Status, entry.Reason);
    }

    private static readonly (string, string) Confirmed = ("submitted", "transmission-confirmed");
    private static (string, string) Refused(string reason = Held) => ("native-receipt-present", reason);

    private string[] Rows(string query)
    {
        using var db = new SqliteConnection($"Data Source={Ledger};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = query;
        using var row = command.ExecuteReader();
        var rows = new List<string>();
        while (row.Read()) rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
        return [.. rows];
    }

    private string[] Reservations() => Rows("SELECT identity,execution_id,entry_id,hash,endpoint FROM submission_reservations ORDER BY rowid");
    private string[] Claims() => Rows("SELECT identity,execution_id FROM episode_proper_claims ORDER BY rowid");
    private string State(string execution) => Assert.Single(store.SubmissionIntents(Owner), i => i.ExecutionId == execution).State;

    // ---------- Identity ----------

    [Fact]
    public void ASequenceIdentityIsItsOwnNamespaceAndTheEpisodicOneIsUnchanged()
    {
        static string[] Plain(bool sequence, string identifier, params string[] names) =>
            AcquisitionIdentity.Keys(value => value, "endpoint", sequence, identifier, names);
        Assert.Equal(["endpoint:sequence:orbit:42"], Plain(true, "42", "Orbit"));
        Assert.Equal(["endpoint:sequence:orbit:42", "endpoint:sequence:sfera:42"], Plain(true, "42", "Orbit", "Sfera", "ORBIT"));
        Assert.Equal(["endpoint:episode:orbit:S01E02", "endpoint:episode:sfera:S01E02"], Plain(false, "S01E02", "Orbit", "Sfera"));
        // Exactly the bytes every build before this one hashed.
        foreach (var episode in new[] { "S01E02", "S100E01", "S01E01-E02", "S01" })
            Assert.Equal([store.Identity(Service.Endpoint(Settings) + ":episode:show name:" + episode)], EpisodeKeys(episode, "Show Name"));
        foreach (var invalid in new[] { "042", "", " 42", "+42", "42 ", "S01E02", "2147483648", "４２", "-1" })
            Assert.Equal(AcquisitionIdentity.SequenceUnverified, Assert.Throws<ExecutionProblem>(() => Plain(true, invalid, "Orbit")).Message);
    }

    /// <summary>Why a stored identifier needs no mode beside it: no value is canonical in both numberings.</summary>
    [Fact]
    public void AStoredIdentifierSaysItsOwnNumbering()
    {
        string[] sequence = ["0", "1", "42", "999", "2147483647"], episodic = ["S01E01", "S00E42", "S100E1000"],
            neither = ["2020-01-01", "042", "S1E1", "S01", "special", ""];
        Assert.All(sequence, v => Assert.Equal((true, false), (AcquisitionIdentity.IsSequence(v), NativeStateStore.IsCanonicalEpisode(v))));
        Assert.All(episodic, v => Assert.Equal((false, true), (AcquisitionIdentity.IsSequence(v), NativeStateStore.IsCanonicalEpisode(v))));
        Assert.All(neither, v => Assert.Equal((false, false), (AcquisitionIdentity.IsSequence(v), NativeStateStore.IsCanonicalEpisode(v))));
        Assert.All(sequence, v => Assert.Equal((true, false), (AcquisitionIdentity.Contradicts("ep", v), AcquisitionIdentity.Contradicts("sequence", v))));
        Assert.All(episodic, v => Assert.Equal((false, true), (AcquisitionIdentity.Contradicts("auto", v), AcquisitionIdentity.Contradicts("sequence", v))));
    }

    [Fact]
    public void ADecidedSequenceReleaseIsCapturedOnlyUnderItsVerifiedSeries()
    {
        static LegacySeriesIdentities.Resolution Library(string mode, bool ambiguous = false) => new(new Dictionary<string, LegacySeriesIdentities.Row>
        { ["Sfera"] = new(1, "Orbit", mode, mode, null, true) }, ambiguous ? new HashSet<string> { "Sfera" } : new HashSet<string>());
        var reported = OfflineSeriesParser.Parse("Sfera.042v2.720p.HDTV.x264-AAA", "Sfera", new(SeriesIdentification.Sequence)).Value!;
        DecidedRelease Decided(string identifier = "42", string type = "sequence", bool special = false) =>
            new(type, identifier, null, null, 1, false, special, reported.Quality.Name, reported.ProperCount);
        ReleaseIdentity Of(DecidedRelease decided, LegacySeriesIdentities.Resolution library, DecidedRelease? other = null) =>
            RssSimulations.DecidedIdentity(decided, other, reported, "Sfera", library);

        Assert.Equal(new ReleaseIdentity("Sfera", "Orbit", "42", reported.Quality.Name, 1), Of(Decided(), Library("sequence")));
        // A configuration alone, another verified mode and an ambiguous name establish no number.
        Assert.Null(Of(Decided(), LegacySeriesIdentities.Resolution.Empty).Episode);
        Assert.Null(Of(Decided(), Library("ep")).Episode);
        Assert.Null(Of(Decided(), Library("sequence", ambiguous: true)).Episode);
        // Contradicting orders or readings, and a special, leave it out as they do for an episode.
        Assert.Null(Of(Decided(), Library("sequence"), Decided("43")).Episode);
        Assert.Null(Of(Decided("042"), Library("sequence")).Episode);
        Assert.Null(Of(Decided(special: true), Library("sequence")).Episode);
        Assert.Null(Of(Decided(type: "ep"), Library("sequence")).Episode);
    }

    // ---------- Reservations ----------

    [Fact]
    public void PaddingAndAliasesCompeteForOneReservationAndOtherNumbersDoNot()
    {
        Assert.Equal(Confirmed, Sequence("first", "042"));
        Assert.Equal(Refused(), Sequence("unpadded", "42"));
        // Another torrent of the number through an alias: the canonical name is always among the keys.
        Assert.Equal("native-receipt-present", Submit("alias", Keys("42", "Orbit", "Sfera"), "42", name: "Sfera").Status);
        Assert.Equal(Confirmed, Sequence("next", "043"));
        Assert.Equal(Confirmed, Sequence("longer", "420"));
        // The same torrent under another number is the same torrent.
        Assert.Equal(Refused(), Sequence("same-torrent", "044", hash: Hash("first")));
        Assert.Equal(3, adds);
        Assert.Equal(["42", "43", "420"], store.SubmissionIntents(Owner).Select(i => i.Episode));
    }

    [Fact]
    public void AnAliasReservationProtectsTheCanonicalSeries()
    {
        Assert.Equal("submitted", Submit("alias", Keys("42", "Orbit", "Sfera"), "42", name: "Sfera").Status);
        Assert.Equal(Refused(), Sequence("canonical", "042"));
        Assert.Equal(1, adds);
    }

    [Fact]
    public void AnEpisodeAndANumberOfOneSeriesNameAreDistinct()
    {
        Assert.Equal("submitted", Submit("episode", EpisodeKeys("S00E42"), "S00E42").Status);
        Assert.Equal(Confirmed, Sequence("number", "42"));
        Assert.Equal("native-receipt-present", Submit("episode-again", EpisodeKeys("S00E42"), "S00E42").Status);
        Assert.Equal(Refused(), Sequence("number-again", "042"));
        Assert.Equal(2, adds);
        Assert.Empty(Claims());
    }

    [Fact]
    public async Task ConcurrentSubmissionsOfOneNumberAddItOnce()
    {
        const int Racers = 8;
        var service = Service;
        var settings = Settings;
        var keys = Keys("42");
        var records = Enumerable.Range(0, Racers).Select(i => Record("race-" + i, Hash("race-" + i))).ToArray();
        foreach (var record in records) store.Save(Owner, record);
        using var start = new Barrier(Racers);
        var outcomes = await Task.WhenAll(records.Select(record => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return service.Submit(Owner, record, 0, TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + record.Entries[0].InfoHash), settings, keys, () => { },
                default, null, new("Orbit", "Orbit", "42", Quality, 0, ReleaseIdentity.Digest(record.Id)), new(keys, true)).Status;
        }, TaskCreationOptions.LongRunning)));

        Assert.Equal(("submitted", Racers - 1), (Assert.Single(outcomes, o => o != "native-receipt-present"), outcomes.Count(o => o == "native-receipt-present")));
        Assert.Equal(1, adds);
        // The losers left nothing behind, not even their torrents.
        Assert.Equal(2, Reservations().Length);
        Assert.Single(store.SubmissionIntents(Owner));
    }

    [Fact]
    public void AnotherOwnerIsRefusedAndAnotherEndpointIsSeparate()
    {
        Assert.Equal(Confirmed, Sequence("mine", "42"));
        Assert.Equal(Refused(), Sequence("theirs", "42", owner: "someone-else"));
        Assert.Equal(Refused("proper-blocked-other-owner"), Sequence("their-proper", "42", proper: 1, owner: "someone-else"));
        Assert.Empty(store.SubmissionIntents("someone-else"));

        var here = Keys("42");
        configuration = Configuration(9092);
        Reopen();
        Assert.NotEqual(here, Keys("42"));
        Assert.Equal(Confirmed, Sequence("elsewhere", "42"));
        Assert.Equal(2, adds);
    }

    [Fact]
    public void APaddedNumberIsNeverStored()
    {
        var entry = Submit("padded", [store.Identity("any")], "042");
        Assert.Equal(("failed", AcquisitionIdentity.SequenceUnverified), (entry.Status, entry.Reason));
        Assert.Equal(0, adds);
        Assert.Empty(Reservations());
        Assert.Empty(store.SubmissionIntents(Owner));
    }

    // ---------- Propers and quality ----------

    [Fact]
    public void OnlyAHigherProperOfTheQualityStandsBesideTheReservation()
    {
        Assert.Equal(Confirmed, Sequence("original", "42"));
        var first = Reservations();
        Assert.Equal(Refused(), Sequence("same-quality", "042"));
        Assert.Equal(Refused("propers-disabled"), Sequence("disabled", "42", proper: 1, propers: false));
        Assert.Equal(Confirmed, Sequence("proper", "042", proper: 1));
        Assert.Equal(Refused(), Sequence("equal", "42", proper: 1));
        Assert.Equal(Refused(), Sequence("lower", "42"));
        // The ledger takes no other quality of a held number, as of a held episode.
        Assert.Equal(Refused("proper-of-another-quality"), Sequence("better", "42", proper: 2, quality: "1080p webdl h264"));
        Assert.Equal(Confirmed, Sequence("second-proper", "42", proper: 2));
        Assert.Equal(first, Reservations().Take(first.Length));
        Assert.Equal(["proper", "second-proper"], Claims().Select(c => c.Split('|')[1]));
        Reopen();
        Assert.Equal(Refused(), Sequence("after-restart", "42", proper: 2));
        Assert.Equal(3, adds);
    }

    [Fact]
    public void AProperIsNotAuthorizedByAnotherSeriesNumberOrNumbering()
    {
        Assert.Equal(Confirmed, Sequence("original", "42"));
        var held = Keys("42");
        Assert.Equal("proper-blocked-unidentified-reservation", Submit("episode", held, "S00E42", proper: 1).Reason);
        Assert.Equal("proper-blocked-unidentified-reservation", Submit("number", held, "43", proper: 1).Reason);
        // A claim for the keys of another series covers none of the held ones.
        store.Save(Owner, Record("series", Hash("series")));
        Assert.False(store.Reserve(held, "series", "E1", Hash("series"), "endpoint", new(Owner, "task",
            new("Other", "Other", "42", Quality, 1, ReleaseIdentity.Digest("x"))) { Proper = new(Keys("42", "Other"), true) }));
        Assert.Empty(Claims());
        Assert.Equal(1, adds);
    }

    [Fact]
    public async Task CompetingPropersOfOneNumberAreClaimedOnce()
    {
        Assert.Equal(Confirmed, Sequence("original", "42"));
        var keys = Keys("42");
        using var start = new Barrier(6);
        var won = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return store.Reserve(keys, "proper-" + i, "E1", Hash("proper-" + i), "endpoint",
                new(Owner, "task", new("Orbit", "Orbit", "42", Quality, 1, ReleaseIdentity.Digest("proper-" + i))) { Proper = new(keys, true) });
        }, TaskCreationOptions.LongRunning)));
        Assert.Single(won, w => w);
        Assert.Single(Claims());
        // Until its outcome is known, not even a higher one follows.
        Assert.Equal(Refused("proper-awaits-confirmed-submission"), Sequence("higher", "42", proper: 2));
    }

    // ---------- Outcomes ----------

    [Fact]
    public void TheIntentIsDurableBeforeTheDaemonIsAsked()
    {
        string[] seen = [];
        onAdd = (hash, _) =>
        {
            seen = Rows("SELECT i.kind,i.canonical_series,i.episode,i.state,(SELECT count(*) FROM submission_reservations r WHERE r.execution_id=i.execution_id) FROM submission_intents i");
            return Task.FromResult(Reply(Added, hash));
        };
        Assert.Equal(Confirmed, Sequence("first", "042"));
        Assert.Equal(["task|Orbit|42|reserved|2"], seen);
        Reopen();
        var stored = Assert.Single(store.SubmissionIntents(Owner));
        Assert.Equal(("42", "handed-off", "added"), (stored.Episode, stored.State, stored.Provenance));
        // Handed off to the daemon: nothing says that the transfer completed.
        Assert.Equal(("submitted", 7L), (store.Get(Owner, "first")!.Entries[0].Status, store.Get(Owner, "first")!.Entries[0].TorrentId));
    }

    [Theory]
    [InlineData("{\"result\":\"invalid or corrupt torrent file\",\"arguments\":{}}", 200, "transmission-rpc-failed")]
    [InlineData("", 401, "transmission-authentication-failed")]
    [InlineData("", 403, "transmission-access-denied")]
    public void ADefiniteRejectionReleasesOnlyItsOwnNumber(string body, int status, string reason)
    {
        Assert.Equal(Confirmed, Sequence("other", "41"));
        var unrelated = Reservations();
        onAdd = (_, _) => Task.FromResult(Reply(body, status: status));
        Assert.Equal(("failed", reason), Sequence("refused", "42"));
        Assert.Equal("not-submitted", State("refused"));
        Assert.Equal(unrelated, Reservations());
        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        Assert.Equal(Confirmed, Sequence("again", "042"));
    }

    [Theory]
    // Ambiguous: a success that names no torrent, or another one; no result at all.
    [InlineData("{\"result\":\"success\",\"arguments\":{}}")]
    [InlineData("{\"result\":\"success\",\"arguments\":{\"torrent-added\":{\"id\":7,\"hashString\":\"0000000000000000000000000000000000000000\"}}}")]
    [InlineData("{\"result\":null,\"arguments\":{}}")]
    [InlineData("{\"arguments\":{}}")]
    // Malformed.
    [InlineData("")]
    [InlineData("<html>gateway</html>")]
    [InlineData("{\"result\":\"success\"")]
    // The transport, after the request was sent.
    [InlineData("!reset")]
    [InlineData("!timeout")]
    [InlineData("!500")]
    public void AnOutcomeThatIsNotKnownKeepsTheNumberReservedThroughARestart(string answer)
    {
        onAdd = async (hash, token) =>
        {
            if (answer == "!reset") throw new HttpRequestException("connection-reset");
            if (answer == "!500") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (answer == "!timeout") await Task.Delay(Timeout.Infinite, token);
            return Reply(answer, hash);
        };
        Assert.Equal("reconciliation-required", Sequence("first", "042").Item1);
        Assert.Equal((1, "uncertain"), (adds, State("first")));
        var held = Reservations();
        Assert.Equal(2, held.Length);

        Reopen();
        Reopen();
        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        Assert.Equal(("uncertain", "42"), (State("first"), store.SubmissionIntents(Owner)[0].Episode));
        Assert.Equal("reconciliation-required", store.Get(Owner, "first")!.Entries[0].Status);
        Assert.Equal(Refused(), Sequence("retry", "42"));
        Assert.Equal(Refused("proper-awaits-confirmed-submission"), Sequence("proper", "42", proper: 1));
        Assert.Equal(Refused(), Sequence("torrent", "77", hash: Hash("first")));
        Assert.Equal(held, Reservations());
        Assert.Equal(1, adds);
    }

    // ---------- Interruption and reconciliation ----------

    [Fact]
    public void AnInterruptionBeforeDispatchReleasesTheNumberAndOneAfterItDoesNot()
    {
        Assert.Throws<Crash>(() => Sequence("before", "42", beforeSend: () => throw new Crash()));
        Assert.Equal("reserved", State("before"));
        Assert.Equal(2, Reservations().Length);
        Reopen();
        Assert.Equal("not-submitted", State("before"));
        Assert.Empty(Reservations());
        Assert.Equal(0, adds);

        onAdd = (_, _) => throw new Crash();
        Assert.Throws<Crash>(() => Sequence("after", "42"));
        Reopen();
        Assert.Equal("uncertain", State("after"));
        Assert.Equal("process-interrupted", store.Get(Owner, "after")!.Entries[0].Reason);
        Assert.Equal(2, Reservations().Length);
        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        Assert.Equal(Refused(), Sequence("again", "042"));
        Assert.Equal(1, adds);
    }

    [Fact]
    public async Task ReconciliationConfirmsTheTorrentItFindsAndConcludesNothingFromItsAbsence()
    {
        onAdd = (_, _) => Task.FromResult(Reply("{\"result\":null}"));
        Assert.Equal("reconciliation-required", Sequence("first", "042").Item1);
        // Read as a manual receipt, so that no task configuration is needed here.
        store.Save(Owner, store.Get(Owner, "first")! with
        {
            Origin = "manual", ReconciliationTarget = store.Identity(Settings.Endpoint.AbsoluteUri),
            Status = "reconciliation-required", FinishedAt = DateTimeOffset.UtcNow
        });
        var held = Reservations();
        Task<ExecutionRecord> Reconcile(string owner = Owner) => new ExecutionReconciliationService(new ImportedSources(configuration), configuration, Client,
            store, new ExecutionGate(), new NativeStateStore(configuration, TimeProvider.System)).Reconcile(owner, "first", default);

        Assert.Equal("execution-unavailable", (await Assert.ThrowsAsync<ExecutionProblem>(() => Reconcile("someone-else"))).Message);
        Assert.Equal("reconciliation-required", (await Reconcile()).Entries[0].Status);
        Assert.Equal("uncertain", State("first"));

        torrents.Add(Hash("first"));
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("transmission-reconciled-no-learning", (await Reconcile()).Entries[0].Reason);
            var intent = Assert.Single(store.SubmissionIntents(Owner));
            Assert.Equal(("handed-off", "reconciled", "42"), (intent.State, intent.Provenance, intent.Episode));
            Assert.Equal(held, Reservations());
            Reopen();
        }
        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        Assert.Equal(Refused(), Sequence("again", "42"));
        Assert.Equal(Confirmed, Sequence("proper", "42", proper: 1));
        Assert.Equal(2, adds);
    }

    [Fact]
    public void AnInterruptedProperKeepsItsClaimAndTheOriginalReservation()
    {
        Assert.Equal(Confirmed, Sequence("original", "42"));
        var first = Reservations();
        onAdd = (_, _) => throw new Crash();
        Assert.Throws<Crash>(() => Sequence("proper", "042", proper: 1));
        // A crash keeps the receipt of the original as it was: running, with its entry submitted.
        Reopen();
        Assert.Equal(("handed-off", "uncertain"), (State("original"), State("proper")));
        Assert.Equal(first, Reservations().Take(first.Length));
        Assert.Equal("proper", Assert.Single(Claims()).Split('|')[1]);
        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        Assert.Equal(Refused("proper-awaits-confirmed-submission"), Sequence("higher", "42", proper: 2));
        Assert.Equal(2, adds);
    }

    // ---------- Evidence read back into an evaluation ----------

    [Fact]
    public void LedgerEvidenceIsReadOnlyInItsOwnNumbering()
    {
        static EpisodeAcceptanceSnapshot Project(string mode, string identifier, bool manual)
        {
            var identities = new LegacySeriesIdentities.Resolution(new Dictionary<string, LegacySeriesIdentities.Row>
            {
                ["Orbit"] = new(1, "Orbit", mode, mode, null, false), ["Other"] = new(2, "Other", "ep", "ep", null, false)
            }, new HashSet<string>());
            var state = new SyntheticState("legacy-snapshot", true, seriesHistories:
                [new EpisodeAcceptanceSnapshot("Orbit", true, true, true, [], identification: mode), new EpisodeAcceptanceSnapshot("Other", true, true, true, [])]);
            var projected = LedgerEvidence.WithHandoffs(state, manual ? [] : [new(1, "Orbit", "Orbit", identifier, Quality, 0, new string('a', 64))],
                identities, manual: manual ? [("Orbit", identifier)] : null).SeriesHistories;
            Assert.True(projected[1] is { Complete: true, Handoffs.Count: 0, Unestablished.Count: 0 });
            return projected[0];
        }
        Assert.Equal("42", Assert.Single(Project("sequence", "42", manual: false).Handoffs).Identifier);
        Assert.Equal("42", Assert.Single(Project("sequence", "42", manual: true).Unestablished));
        Assert.Equal("S01E42", Assert.Single(Project("ep", "S01E42", manual: false).Handoffs).Identifier);
        foreach (var manual in new[] { true, false })
        {
            Assert.True(Project("sequence", "S01E42", manual) is { Complete: false, Identification: "sequence" });
            Assert.True(Project("ep", "42", manual) is { Complete: false, Identification: "ep" });
        }
    }

    // ---------- Manual attribution ----------

    [Fact]
    public void AManualNumberIsAttributedOnlyToTheOneVerifiedSequenceSeriesItNames()
    {
        var state = new NativeStateStore(configuration, TimeProvider.System);
        var orbit = state.RegisterSeries(Owner, "Orbit", NativeIdentification.Sequence);
        state.AddSeriesAlias(Owner, orbit.Id, "Sfera");
        state.RegisterSeries(Owner, "Show", NativeIdentification.Episode);
        var today = new DateOnly(2026, 12, 13);
        ManualAttribution? Attribute(string name, string? kind = "SeriesEpisode", string owner = Owner, bool magnet = false)
        {
            var payload = magnet ? TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('a', 40) + "&dn=" + name)
                : TorrentMetainfo.Parse(TransmissionTests.Metainfo(name));
            return AcquisitionIdentity.Attribute(state, owner, payload, new TorrentClassifier().Classify(payload, default, today), kind, today);
        }
        (string?, string?) Of(ManualAttribution? a) => (a?.Series.Id, a?.Identifier);
        Assert.Equal((orbit.Id, "42"), Of(Attribute("Orbit.042.720p.HDTV.x264-AAA.mkv")));
        Assert.Equal((orbit.Id, "42"), Of(Attribute("Sfera.42.720p.HDTV.x264-AAA.mkv")));
        // Episodic: the sequence series is named, and there is no number of it.
        Assert.Equal((orbit.Id, null), Of(Attribute("Orbit.S01E42.720p.HDTV.x264-AAA.mkv")));
        Assert.Equal("S01E42", Attribute("Show.S01E42.720p.HDTV.x264-AAA.mkv")!.Identifier);
        // A name nothing but the link says: the series is concerned, and nothing is verified.
        Assert.Equal((orbit.Id, null), Of(Attribute("Orbit.042.720p.HDTV.x264-AAA", magnet: true)));
        // Digits alone, an episodic series, no number, another owner, another chosen kind.
        Assert.Null(Attribute("Unrelated.042.720p.HDTV.x264-AAA.mkv"));
        Assert.Null(Attribute("Show.042.720p.HDTV.x264-AAA.mkv"));
        Assert.Null(Attribute("Orbit.720p.HDTV.x264-AAA.mkv"));
        Assert.Null(Attribute("Orbit.042.720p.HDTV.x264-AAA.mkv", owner: "someone-else"));
        Assert.Null(Attribute("Orbit.042.720p.HDTV.x264-AAA.mkv", kind: "Unknown"));

        // It is protected by the very keys an automatic submission of the number takes.
        var attributed = Attribute("Sfera.042.720p.HDTV.x264-AAA.mkv")!;
        Assert.Equal("submitted", Submit("by-hand", Keys(attributed.Identifier!, attributed.Series.CanonicalName, "Sfera"), attributed.Identifier!).Status);
        Assert.Equal(Refused(), Sequence("automatic", "42"));
        Assert.Equal(1, adds);
    }
}
