using FlexGet.Api.Execution;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// A higher proper beside an earlier reservation of its episode, at the ledger and the
/// submission boundary. A crash is an exception the submission service does not handle,
/// after which the ledger is closed and opened again.
/// </summary>
public sealed class ProperReservationTests : IDisposable
{
    private sealed class Crash : Exception;

    private sealed class Transmission : ITransmissionClient
    {
        public int Adds, Accepted;
        public bool Present;
        public Func<ITorrentPayload, TorrentSubmission>? OnAdd;
        public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation) => Task.FromResult(new TransmissionSession(17, true));
        public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation) =>
            Task.FromResult(Present ? new TorrentSubmission(7, hash, true) : null);
        public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
        {
            Adds++;
            return Task.FromResult(OnAdd?.Invoke(payload) ?? new(7, payload.Hash, false));
        }
    }

    private const string Owner = "owner";
    private const string Quality = "720p hdtv h264";
    private const string Refused = "durable-submission-reservation-present";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-proper-" + Guid.NewGuid().ToString("N"));
    private readonly Transmission transmission = new();
    private readonly IConfiguration configuration;
    private ExecutionHistoryStore store;

    public ProperReservationTests()
    {
        Directory.CreateDirectory(folder);
        configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FLEXGET_EXECUTION_DB"] = Ledger,
            ["FLEXGET_STATE_DB"] = Path.Combine(folder, "state.sqlite"),
            ["FLEXGET_TRANSMISSION_ENABLED"] = "true",
            ["FLEXGET_TRANSMISSION_RPC_URL"] = "http://127.0.0.1:9091/transmission/rpc"
        }).Build();
        store = new(configuration);
    }

    public void Dispose()
    {
        store.Dispose();
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    private string Ledger => Path.Combine(folder, "executions.sqlite");

    private void Reopen()
    {
        store.Dispose();
        store = new(configuration);
    }

    private static string Hash(string execution) => Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(execution)));
    private string[] Episode(string endpoint = "endpoint-a") => [store.Identity(endpoint + ":episode:show:S01E01")];
    private static ReleaseIdentity Release(int proper, string quality = Quality) =>
        new("Show", "Show", "S01E01", quality, proper, ReleaseIdentity.Digest($"title {proper} {quality}"));

    private static ExecutionRecord Record(string id) => new(id, "fixture_task", "src", "execute", "running", DateTimeOffset.UtcNow, null,
        [new("E1", "title", "accepted", "acquiring", "fixture", Hash(id))]);

    /// <summary>One submission of one release of the episode, under its own execution and torrent.</summary>
    private ExecutionEntry Submit(string execution, int proper, string quality = Quality, string owner = Owner,
        bool propers = true, Action? beforeSend = null, Action? beforeReserve = null)
    {
        var record = Record(execution);
        store.Save(owner, record);
        var keys = Episode();
        return new TransmissionSubmissionService(transmission, store, configuration).Submit(owner, record, 0,
            TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + Hash(execution)), TransmissionSettings.Read(configuration), keys,
            beforeSend ?? (() => { }), default, beforeReserve, Release(proper, quality), new(keys, propers));
    }

    private (string Status, string Reason) Outcome(string execution, int proper, string quality = Quality, string owner = Owner, bool propers = true)
    {
        var entry = Submit(execution, proper, quality, owner, propers);
        return (entry.Status, entry.Reason);
    }

    private static readonly (string, string) Added = ("submitted", "transmission-confirmed");
    private static (string, string) Held(string reason = Refused) => ("native-receipt-present", reason);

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
    private string[] Claims() => Rows("SELECT execution_id FROM episode_proper_claims ORDER BY rowid");

    [Fact]
    public void AHigherProperIsAddedOnceBesideTheReservationThatStays()
    {
        Assert.Equal(Added, Outcome("original", 0));
        var first = Reservations();

        Assert.Equal(Added, Outcome("proper", 1));
        // The same release again, the original again, and another title of the same proper.
        Assert.Equal(Held(), Outcome("proper-again", 1));
        Assert.Equal(Held(), Outcome("original-again", 0));
        Assert.Equal(Added, Outcome("second-proper", 2));
        Assert.Equal(Held(), Outcome("lower", 1));

        Assert.Equal(3, transmission.Adds);
        Assert.Equal(first, Reservations().Take(first.Length));
        Assert.Equal(["proper", "second-proper"], Claims());
        Assert.Equal([0, 1, 2], store.SubmissionIntents(Owner).Select(i => i.ProperCount!.Value));
        Assert.All(store.SubmissionIntents(Owner), i => Assert.Equal(("handed-off", 64), (i.State, i.TitleDigest!.Length)));
        Reopen();
        Assert.Equal(Held(), Outcome("after-restart", 2));
    }

    [Fact]
    public void TheSameTorrentIsNeverAdmittedAgain()
    {
        Submit("original", 0);
        var keys = Episode();
        var record = Record("same-torrent");
        store.Save(Owner, record);
        var entry = new TransmissionSubmissionService(transmission, store, configuration).Submit(Owner, record, 0,
            TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + Hash("original")), TransmissionSettings.Read(configuration), keys,
            () => { }, default, null, Release(3), new(keys, true));
        Assert.Equal(Held(), (entry.Status, entry.Reason));
        Assert.Equal(1, transmission.Adds);
    }

    [Theory]
    [InlineData(1, "1080p webdl h264", "proper-of-another-quality")]
    [InlineData(0, "1080p webdl h264", Refused)]
    public void AnotherQualityIsNeverAnUpgrade(int proper, string quality, string reason)
    {
        Submit("original", 0);
        Assert.Equal(Held(reason), Outcome("other", proper, quality));
        Assert.Equal(1, transmission.Adds);
    }

    [Fact]
    public void PropersTurnedOffInTheRuleAdmitNothing()
    {
        Submit("original", 0);
        Assert.Equal(Held("propers-disabled"), Outcome("proper", 1, propers: false));
        Assert.Equal(1, transmission.Adds);
    }

    [Fact]
    public void AnotherOwnerGetsNoProperOfWhatThisOneHolds()
    {
        Submit("original", 0);
        Assert.Equal(Held("proper-blocked-other-owner"), Outcome("theirs", 1, owner: "someone-else"));
        Assert.Equal(Added, Outcome("mine", 1));
        Assert.Equal(2, transmission.Adds);
    }

    /// <summary>Reservation identities carry the endpoint, so another daemon starts clean.</summary>
    [Fact]
    public void AnotherEndpointIsItsOwnReservation()
    {
        Assert.True(store.Reserve(Episode("endpoint-a"), "a", "E1", Hash("a"), "endpoint-a", new(Owner, "task", Release(0))));
        var other = Episode("endpoint-b");
        Assert.True(store.Reserve(other, "b", "E1", Hash("b"), "endpoint-b", new(Owner, "task", Release(0)) { Proper = new(other, true) }));
        // The earlier one is unconfirmed on a, and that still blocks a.
        var first = Episode("endpoint-a");
        Assert.False(store.Reserve(first, "c", "E1", Hash("c"), "endpoint-a", new(Owner, "task", Release(1)) { Proper = new(first, true) }));
        Assert.Empty(Claims());
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("present-before-add")]
    public void ATorrentTransmissionAlreadyHadIsAConfirmedHandoff(string kind)
    {
        if (kind == "duplicate") transmission.OnAdd = payload => new(7, payload.Hash, true);
        else transmission.Present = true;
        Submit("original", 0);
        transmission.OnAdd = null;
        transmission.Present = false;

        Assert.Equal(Added, Outcome("proper", 1));
    }

    [Fact]
    public void ADefinitelyRefusedOriginalLeavesNothingToBeAProperOf()
    {
        transmission.OnAdd = _ => throw new ExecutionProblem("transmission-rpc-failed", definitelyNotSubmitted: true);
        Submit("original", 0);
        transmission.OnAdd = null;

        Assert.Equal(Added, Outcome("proper", 1));
        // An ordinary reservation, not a claim beside one.
        Assert.Empty(Claims());
        Assert.Equal(2, Reservations().Length);
    }

    [Fact]
    public void ADefinitelyRefusedProperReleasesOnlyItsOwnClaim()
    {
        Submit("original", 0);
        var before = Reservations();
        transmission.OnAdd = _ => throw new ExecutionProblem("transmission-rpc-failed", definitelyNotSubmitted: true);
        Assert.Equal(("failed", "transmission-rpc-failed"), Outcome("refused", 1));
        transmission.OnAdd = null;

        Assert.Empty(Claims());
        Assert.Equal(before, Reservations());
        Assert.Equal(Added, Outcome("retried", 1));
    }

    [Fact]
    public void AnOriginalStillReservedHoldsTheProper()
    {
        (string, string)? during = null;
        Submit("original", 0, beforeSend: () => during = Outcome("proper", 1));
        Assert.Equal(Held("proper-awaits-confirmed-submission"), during);
        Assert.Equal(1, transmission.Adds);
    }

    [Theory]
    [InlineData("original")]
    [InlineData("proper")]
    public void AnUncertainSubmissionBlocksUntilItIsReconciled(string uncertain)
    {
        if (uncertain == "proper") Submit("first", 0);
        // The add succeeds and its answer is lost.
        transmission.OnAdd = _ => throw new ExecutionProblem("transmission-response-or-connection-invalid");
        var level = uncertain == "proper" ? 1 : 0;
        Assert.Equal("reconciliation-required", Submit("lost", level).Status);
        transmission.OnAdd = null;
        var adds = transmission.Adds;

        Assert.Equal(Held("proper-awaits-confirmed-submission"), Outcome("next", level + 1));
        Reopen();
        Assert.Equal(Held("proper-awaits-confirmed-submission"), Outcome("next-after-restart", level + 1));
        Assert.Equal(adds, transmission.Adds);

        store.SaveOutcome(Owner, store.Get(Owner, "lost")!, "E1", IntentOutcome.Reconciled);
        Assert.Equal(Added, Outcome("after-reconciliation", level + 1));
    }

    [Theory]
    [InlineData("before-reservation")]
    [InlineData("after-reservation")]
    [InlineData("after-submitting")]
    [InlineData("after-acceptance")]
    [InlineData("before-receipt")]
    [InlineData("after-receipt")]
    public void ACrashOfTheOriginalAdmitsAProperOnlyWhenWhatWasSentIsKnown(string at)
    {
        Crashing("original", 0, at);
        Reopen();
        var outcome = Outcome("proper", 1);

        var unknown = at is "after-submitting" or "after-acceptance" or "before-receipt";
        Assert.Equal(unknown ? Held("proper-awaits-confirmed-submission") : Added, outcome);
        // Beside a confirmed handoff the proper holds a claim; where nothing was sent it
        // holds an ordinary reservation.
        Assert.Equal(at == "after-receipt" ? ["proper"] : [], Claims());
    }

    [Theory]
    [InlineData("before-reservation")]
    [InlineData("after-reservation")]
    [InlineData("after-submitting")]
    [InlineData("after-acceptance")]
    [InlineData("before-receipt")]
    [InlineData("after-receipt")]
    public void ACrashOfTheProperIsRecoveredWithoutTouchingTheOriginal(string at)
    {
        Submit("original", 0);
        var before = Reservations();
        Crashing("proper", 1, at);
        for (var restart = 0; restart < 3; restart++) Reopen();
        var adds = transmission.Adds;

        var unknown = at is "after-submitting" or "after-acceptance" or "before-receipt";
        Assert.Equal(at == "after-receipt" ? Held() : unknown ? Held("proper-awaits-confirmed-submission") : Added, Outcome("again", 1));
        Assert.Equal(unknown ? Held("proper-awaits-confirmed-submission") : Added, Outcome("higher", 2));
        Assert.Equal(before, Reservations().Take(before.Length));
        if (unknown || at == "after-receipt") Assert.Equal("proper", Claims()[0]);
        else Assert.DoesNotContain("proper", Claims());
        if (unknown) Assert.Equal(adds, transmission.Adds);
    }

    /// <summary>Stops the submission at one point, as a process that died there would.</summary>
    private void Crashing(string execution, int proper, string at)
    {
        transmission.OnAdd = at switch
        {
            // Nothing arrived.
            "after-submitting" => _ => throw new Crash(),
            // Transmission took the torrent and its answer never arrived.
            "after-acceptance" => _ => { transmission.Accepted++; throw new Crash(); },
            _ => null
        };
        if (at == "before-receipt")
        {
            // The answer arrived and the write of the outcome never happened.
            using var db = new SqliteConnection($"Data Source={Ledger};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER stop BEFORE UPDATE ON submission_intents WHEN NEW.state='handed-off' BEGIN SELECT RAISE(ABORT,'stopped'); END";
            command.ExecuteNonQuery();
        }
        if (at == "after-receipt") Submit(execution, proper);
        else if (at == "before-reservation") Assert.Throws<Crash>(() => Submit(execution, proper, beforeReserve: () => throw new Crash()));
        else if (at == "after-reservation") Assert.Throws<Crash>(() => Submit(execution, proper, beforeSend: () => throw new Crash()));
        else if (at == "before-receipt")
        {
            Assert.Throws<SqliteException>(() => Submit(execution, proper));
            using var db = new SqliteConnection($"Data Source={Ledger};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TRIGGER stop";
            command.ExecuteNonQuery();
        }
        else Assert.Throws<Crash>(() => Submit(execution, proper));
        transmission.OnAdd = null;
    }

    /// <summary>A reservation made before intents existed, or one whose release was not established.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReservationWithoutReleaseIdentityBlocksAndIsKept(bool intent)
    {
        Assert.True(store.Reserve(Episode(), "old", "E1", Hash("old"), "endpoint-a", intent ? new(Owner, "task", new()) : null));
        if (intent)
        {
            store.Save(Owner, Record("old") with { Status = "completed" });
            store.SaveOutcome(Owner, store.Get(Owner, "old")!, "E1", IntentOutcome.Added);
        }
        var before = Reservations();
        Reopen();

        Assert.Equal(Held("proper-blocked-unidentified-reservation"), Outcome("proper", 1));
        Reopen();
        Assert.Equal(before, Reservations());
        Assert.Empty(Claims());
        Assert.Equal(0, transmission.Adds);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    public async Task ConcurrentSubmissionsOfOneEpisodeAdmitOne(int first, int second)
    {
        var keys = Episode();
        for (var round = 0; round < 10; round++)
        {
            using var db = new SqliteConnection($"Data Source={Ledger};Pooling=False");
            db.Open();
            using (var command = db.CreateCommand())
            {
                command.CommandText = "DELETE FROM submission_reservations";
                command.ExecuteNonQuery();
            }
            var results = await Race(keys, "r" + round, i => i % 2 == 0 ? first : second);
            Assert.Single(results, won => won);
        }
    }

    [Fact]
    public async Task ConcurrentSubmissionsOfOneProperAdmitOne()
    {
        Submit("original", 0);
        var results = await Race(Episode(), "proper", _ => 1);
        Assert.Single(results, won => won);
        Assert.Single(Claims());
    }

    private async Task<bool[]> Race(string[] keys, string name, Func<int, int> proper)
    {
        using var barrier = new Barrier(8);
        return await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(() =>
        {
            barrier.SignalAndWait();
            return store.Reserve([.. keys, store.Identity(name + i)], name + "-" + i, "E1", Hash(name + i), "endpoint-a",
                new(Owner, "task", Release(proper(i))) { Proper = new(keys, true) });
        }, TaskCreationOptions.LongRunning)));
    }

    [Fact]
    public void AnOlderLedgerGainsTheClaimTableAndANewerOneIsRefused()
    {
        Submit("original", 0);
        // A finished receipt, so that opening the ledger again has nothing to recover.
        store.Save(Owner, store.Get(Owner, "original")! with { Status = "completed" });
        var before = (Reservations(), Rows("SELECT * FROM executions"), Rows("SELECT * FROM submission_intents"));
        store.Dispose();
        Rows("DROP TABLE episode_proper_claims; DROP TABLE episode_claim_schema");
        store = new(configuration);

        Assert.Equal(before.Item1, Reservations());
        Assert.Equal(before.Item2, Rows("SELECT * FROM executions"));
        Assert.Equal(before.Item3, Rows("SELECT * FROM submission_intents"));
        Assert.Equal(["1"], Rows("SELECT version FROM episode_claim_schema"));
        Assert.Equal(Added, Outcome("proper", 1));

        store.Dispose();
        Rows("UPDATE episode_claim_schema SET version=2");
        Assert.Throws<InvalidDataException>(() => new ExecutionHistoryStore(configuration));
        Rows("UPDATE episode_claim_schema SET version=1");
        store = new(configuration);
    }
}
