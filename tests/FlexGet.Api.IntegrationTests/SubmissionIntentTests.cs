using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// Durable submission intents. A crash is an exception the submission service does not
/// handle, after which the ledger is closed and opened again, as a new process would.
/// </summary>
public sealed class SubmissionIntentTests : IDisposable
{
    private sealed class Crash : Exception;

    private sealed class Transmission : ITransmissionClient
    {
        public int Adds, Finds;
        public Action? OnVerify;
        public TorrentSubmission? Present;
        public Func<ITorrentPayload, TorrentSubmission>? OnAdd;

        public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation)
        {
            OnVerify?.Invoke();
            return Task.FromResult(new TransmissionSession(17, true));
        }
        public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation)
        {
            Finds++;
            return Task.FromResult(Present);
        }
        public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
        {
            Adds++;
            return Task.FromResult(OnAdd?.Invoke(payload) ?? new(7, payload.Hash, false));
        }
    }

    private const string Owner = "owner";
    private const string Title = "Show S01E01 1080p";
    private static readonly string Hash = new('a', 40);
    private static readonly ReleaseIdentity Release = new("Show", "Show", "S01E01", "1080p", 0, ReleaseIdentity.Digest(Title));

    private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-intent-" + Guid.NewGuid().ToString("N"));
    private readonly Transmission transmission = new();
    private readonly IConfiguration configuration;
    private ExecutionHistoryStore store;

    public SubmissionIntentTests()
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
    private TransmissionSettings Settings => TransmissionSettings.Read(configuration);
    private TransmissionSubmissionService Service => new(transmission, store, configuration);

    private void Reopen()
    {
        store.Dispose();
        store = new(configuration);
    }

    private static ExecutionRecord Record(string id, string status = "acquiring", string origin = "task", string? target = null) =>
        new(id, "fixture_task", "src", "execute", "running", DateTimeOffset.UtcNow, null,
            [new("E1", Title, "accepted", status, "fixture", Hash)], Origin: origin, ReconciliationTarget: target);

    private ExecutionEntry Submit(ExecutionRecord record, string episode = "episode-key", Action? beforeSend = null,
        Action? beforeReserve = null, CancellationToken cancellation = default, ReleaseIdentity? release = null)
    {
        store.Save(Owner, record);
        return Service.Submit(Owner, record, 0, TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + Hash), Settings,
            [store.Identity(episode)], beforeSend ?? (() => { }), cancellation, beforeReserve, release ?? Release);
    }

    private object? Scalar(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Ledger};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private long Reservations(string execution = "x") =>
        (long)Scalar($"SELECT COUNT(*) FROM submission_reservations WHERE execution_id='{execution}'")!;

    /// <summary>Intent state and provenance, receipt status and reason, reservations.</summary>
    private (string? State, string? Provenance, string Status, string Reason, long Reservations) Observed(string execution = "x")
    {
        var intent = store.SubmissionIntents(Owner).SingleOrDefault(i => i.ExecutionId == execution);
        var entry = store.Get(Owner, execution)!.Entries[0];
        return (intent?.State, intent?.Provenance, entry.Status, entry.Reason, Reservations(execution));
    }

    /// <summary>As observed now, and the same after the ledger is opened again, twice.</summary>
    private void Durable(string? state, string? provenance, string status, string reason, long reservations)
    {
        var expected = (state, provenance, status, reason, reservations);
        Assert.Equal(expected, Observed());
        // A receipt that is still running is recovered on open, so it is completed first.
        var record = store.Get(Owner, "x")!;
        store.Save(Owner, record with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow });
        Reopen();
        Assert.Equal(expected, Observed());
        Reopen();
        Assert.Equal(expected, Observed());
    }

    [Fact]
    public void ASuccessfulSubmissionRecordsTheReleaseAndNothingSensitive()
    {
        Submit(Record("x"));
        var intent = Assert.Single(store.SubmissionIntents(Owner));
        Assert.Equal(("x", "E1", Owner, "task"), (intent.ExecutionId, intent.EntryId, intent.Owner, intent.Kind));
        Assert.Equal(("Show", "Show", "S01E01", "1080p", 0), (intent.ConfiguredSeries, intent.CanonicalSeries, intent.Episode, intent.Quality, intent.ProperCount));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Title))), intent.TitleDigest);
        Assert.Equal((store.Identity("http://127.0.0.1:9091"), Hash), (intent.Endpoint, intent.Hash));
        Assert.True(intent.Sequence > 0);
        Assert.NotNull(intent.Resolved);
        var stored = (string)Scalar("SELECT group_concat(quote(execution_id)||quote(configured_series)||quote(title_digest)||quote(endpoint)||quote(hash)) FROM submission_intents")!;
        Assert.DoesNotContain(Title, stored);
        Assert.DoesNotContain("magnet", stored);
        Assert.DoesNotContain("127.0.0.1", stored);
        Assert.Equal(1L, Scalar("SELECT version FROM submission_intent_schema"));
        Durable("handed-off", "added", "submitted", "transmission-confirmed", 2);
        Assert.Equal(1, transmission.Adds);
    }

    [Fact]
    public void ADuplicateAnswerIsAHandoffOfItsOwnProvenance()
    {
        transmission.OnAdd = payload => new(7, payload.Hash, true);
        Submit(Record("x"));
        Durable("handed-off", "duplicate", "already-present", "transmission-confirmed", 2);
    }

    [Fact]
    public void ATorrentFoundBeforeTheAddIsNotAnAdd()
    {
        transmission.Present = new(7, Hash, true);
        Submit(Record("x"));
        Durable("handed-off", "present-before-add", "already-present", "transmission-duplicate", 2);
        Assert.Equal(0, transmission.Adds);
    }

    [Fact]
    public void AFailedFollowUpOptionDoesNotUndoTheHandoff()
    {
        transmission.OnAdd = payload => new(7, payload.Hash, false, PostOptionsComplete: false);
        Submit(Record("x"));
        Durable("handed-off", "added", "reconciliation-required", "transmission-post-options-incomplete", 2);
    }

    [Fact]
    public void ADefiniteRejectionReleasesInTheSameWrite()
    {
        transmission.OnAdd = _ => throw new ExecutionProblem("transmission-rpc-failed", definitelyNotSubmitted: true);
        Submit(Record("x"));
        Durable("not-submitted", null, "failed", "transmission-rpc-failed", 0);
    }

    [Theory]
    [InlineData("transmission-timeout")]
    [InlineData("transmission-response-or-connection-invalid")]
    [InlineData("transmission-hash-mismatch")]
    public void AnUnknownResultStaysUncertainWhetherOrNotTransmissionAccepted(string problem)
    {
        transmission.OnAdd = _ => throw new ExecutionProblem(problem);
        Submit(Record("x"));
        Durable("uncertain", null, "reconciliation-required", problem, 2);
        Assert.Null(Assert.Single(store.SubmissionIntents(Owner)).Resolved);
        Assert.Equal(1, transmission.Adds);
    }

    [Fact]
    public void AFailureBeforeTheReservationHasNoIntent()
    {
        transmission.OnVerify = () => throw new ExecutionProblem("transmission-response-or-connection-invalid");
        Submit(Record("x"));
        Durable(null, null, "failed", "transmission-response-or-connection-invalid", 0);
    }

    [Fact]
    public void CancellationFollowsTheSameBoundary()
    {
        // Before the reservation.
        Submit(Record("x"), cancellation: new(canceled: true));
        Durable(null, null, "failed", "execution-cancelled", 0);

        // After the reservation, before the add.
        using var source = new CancellationTokenSource();
        Submit(Record("y"), "second", beforeSend: () => { source.Cancel(); source.Token.ThrowIfCancellationRequested(); });
        Assert.Equal(("not-submitted", (string?)null, "failed", "execution-cancelled", 0L), Observed("y"));
        Assert.Equal(0, transmission.Adds);

        // During the add.
        transmission.OnAdd = _ => throw new OperationCanceledException();
        Submit(Record("z"), "third");
        Assert.Equal(("uncertain", (string?)null, "reconciliation-required", "execution-cancelled", 2L), Observed("z"));
    }

    [Theory]
    [InlineData("before-reservation")]
    [InlineData("after-reservation")]
    [InlineData("after-submitting")]
    [InlineData("after-acceptance")]
    public void ACrashRecoversOnlyAsFarAsTheLedgerEstablishes(string at)
    {
        var accepted = 0;
        transmission.OnAdd = _ =>
        {
            // "after-submitting" stops before Transmission received anything.
            if (at == "after-acceptance") accepted++;
            throw new Crash();
        };
        if (at is "after-submitting" or "after-acceptance")
            Assert.Throws<Crash>(() => Submit(Record("x")));
        else
            Assert.Throws<Crash>(() => Submit(Record("x"),
                beforeReserve: at == "before-reservation" ? () => throw new Crash() : null,
                beforeSend: () => throw new Crash()));

        var sent = at is "after-submitting" or "after-acceptance";
        Assert.Equal((at == "before-reservation" ? null : "reserved", sent ? "submitting" : "acquiring", at == "before-reservation" ? 0L : 2L),
            (Observed().State, Observed().Status, Observed().Reservations));
        var adds = transmission.Adds;
        for (var restart = 0; restart < 3; restart++)
        {
            Reopen();
            Assert.Equal(
                sent ? ("uncertain", (string?)null, "reconciliation-required", "process-interrupted", 2L)
                    : (at == "before-reservation" ? null : "not-submitted", null, "failed", "process-interrupted-before-submission", 0L),
                Observed());
        }
        Assert.Equal((adds, at == "after-acceptance" ? 1 : 0), (transmission.Adds, accepted));
        // The same plan is never sent again; a new one only where nothing can have been sent.
        Assert.Equal(!sent, store.Reserve([store.Identity("episode-key")], "next", "E1", Hash, "endpoint"));
    }

    [Fact]
    public void TheSubmittingReceiptIsDurableBeforeTheAddStarts()
    {
        transmission.OnAdd = payload =>
        {
            // Read through another connection: what a new process would find now.
            using var reader = new ExecutionHistoryStore(configuration, readOnly: true);
            Assert.Equal("submitting", reader.Get(Owner, "x")!.Entries[0].Status);
            Assert.Equal("reserved", Scalar("SELECT state FROM submission_intents"));
            return new(7, payload.Hash, false);
        };
        Submit(Record("x"));
        Assert.Equal(1, transmission.Adds);
    }

    [Theory]
    [InlineData("handed-off")]
    [InlineData("uncertain")]
    [InlineData("not-submitted")]
    public void AnOutcomeThatCannotBeWrittenLeavesReceiptIntentAndReservationAsTheyWere(string outcome)
    {
        transmission.OnAdd = outcome switch
        {
            "uncertain" => _ => throw new ExecutionProblem("transmission-timeout"),
            "not-submitted" => _ => throw new ExecutionProblem("transmission-rpc-failed", definitelyNotSubmitted: true),
            _ => null
        };
        Scalar("CREATE TRIGGER injected BEFORE UPDATE ON submission_intents BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => Submit(Record("x")));

        Assert.Equal(("reserved", (string?)null, "submitting", "submission-in-progress", 2L), Observed());
        Scalar("DROP TRIGGER injected");
        Reopen();
        Assert.Equal(("uncertain", (string?)null, "reconciliation-required", "process-interrupted", 2L), Observed());
        Assert.Equal(1, transmission.Adds);
    }

    [Fact]
    public void AnIntentThatCannotBeWrittenLeavesNoReservation()
    {
        Scalar("CREATE TRIGGER injected BEFORE INSERT ON submission_intents BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => Submit(Record("x")));
        Assert.Equal(0, Reservations());
        Assert.Empty(store.SubmissionIntents(Owner));
        Assert.Equal(0, transmission.Adds);
    }

    [Fact]
    public void ARefusedReservationWritesNoIntentForAnyOwner()
    {
        Submit(Record("x"));
        var second = Record("y");
        store.Save("other", second);
        var entry = Service.Submit("other", second, 0, TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + new string('b', 40)),
            Settings, [store.Identity("episode-key")], () => { }, default, release: Release);

        Assert.Equal("native-receipt-present", entry.Status);
        Assert.Empty(store.SubmissionIntents("other"));
        Assert.Equal(0, Reservations("y"));
        Assert.Equal(1, transmission.Adds);
    }

    [Fact]
    public void OneSubmissionHasOneIntentAndNeverAcquiresTwice()
    {
        var intent = new SubmissionIntent(Owner, "task", Release);
        Assert.True(store.Reserve(["one"], "x", "E1", Hash, "endpoint", intent));
        Assert.False(store.Reserve(["one"], "x", "E1", Hash, "endpoint", intent));
        // Not even other identities, and not after the first ones were released.
        Assert.False(store.Reserve(["two"], "x", "E1", Hash, "endpoint", intent));
        store.Save(Owner, Record("x"));
        store.SaveOutcome(Owner, Record("x", "failed"), "E1", IntentOutcome.NotSubmitted, ["one"]);
        Assert.False(store.Reserve(["one"], "x", "E1", Hash, "endpoint", intent));
        Assert.Equal(0, Reservations());
        Assert.Single(store.SubmissionIntents(Owner));
    }

    [Fact]
    public async Task ConcurrentReservationsOfOneEpisodeProduceOneIntent()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            store.Reserve(["episode", "hash-" + i], "x" + i, "E1", Hash, "endpoint", new(Owner, "task", Release)))));
        Assert.Single(results, won => won);
        Assert.Single(store.SubmissionIntents(Owner));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM submission_reservations"));
    }

    [Fact]
    public void SequencesOnlyAscend()
    {
        foreach (var id in new[] { "a", "b", "c" })
            Assert.True(store.Reserve([id], id, "E1", Hash, "endpoint", new(Owner, "task", new())));
        Scalar("DELETE FROM submission_intents WHERE execution_id='c'");
        Reopen();
        Assert.True(store.Reserve(["d"], "d", "E1", Hash, "endpoint", new(Owner, "task", new())));
        var sequences = store.SubmissionIntents(Owner).Select(i => i.Sequence).ToArray();
        Assert.Equal([1L, 2L, 4L], sequences);
    }

    [Fact]
    public void FinalStatesCannotBeContradicted()
    {
        void Open(string id)
        {
            store.Save(Owner, Record(id));
            Assert.True(store.Reserve([id], id, "E1", Hash, "endpoint", new(Owner, "task", Release)));
        }
        void Move(string id, IntentOutcome outcome, string status = "changed") =>
            store.SaveOutcome(Owner, Record(id, status), "E1", outcome);
        void Refused(string id, IntentOutcome outcome)
        {
            var before = Observed(id);
            Assert.Equal("submission-intent-contradiction",
                Assert.Throws<InvalidOperationException>(() => Move(id, outcome, "contradiction")).Message);
            Assert.Equal(before, Observed(id));
        }

        Open("handed");
        Move("handed", IntentOutcome.Added);
        Move("handed", IntentOutcome.Added);
        Refused("handed", IntentOutcome.Reconciled);
        Refused("handed", IntentOutcome.Uncertain);
        Refused("handed", IntentOutcome.NotSubmitted);

        Open("closed");
        Move("closed", IntentOutcome.NotSubmitted);
        Refused("closed", IntentOutcome.Added);
        Refused("closed", IntentOutcome.Uncertain);

        // Only a future operator disposition may close an uncertain one as not submitted.
        Open("unknown");
        Move("unknown", IntentOutcome.Uncertain);
        Move("unknown", IntentOutcome.Uncertain);
        Refused("unknown", IntentOutcome.NotSubmitted);
        Move("unknown", IntentOutcome.Reconciled);

        foreach (var sql in new[]
        {
            "UPDATE submission_intents SET state='uncertain',provenance=NULL,resolved=NULL WHERE execution_id='handed'",
            "UPDATE submission_intents SET state='reserved',provenance=NULL,resolved=NULL WHERE execution_id='closed'",
            "UPDATE submission_intents SET provenance='reconciled' WHERE execution_id='handed'"
        })
            Assert.Throws<SqliteException>(() => Scalar(sql));

        Assert.Throws<ArgumentException>(() => store.SaveOutcome(Owner, Record("handed"), "E1", IntentOutcome.Added, ["handed"]));
    }

    [Fact]
    public void OnlyAnOpenReservationMayBeSent()
    {
        store.Save(Owner, Record("x"));
        Assert.Throws<InvalidOperationException>(() => store.BeginRemoteSubmission(Owner, Record("x", "submitting"), "E1", ["one"]));
        Assert.True(store.Reserve(["one"], "x", "E1", Hash, "endpoint", new(Owner, "task", Release)));
        // Another owner's receipt write reaches no row, and must not pass for a recorded one.
        Assert.Throws<InvalidOperationException>(() => store.BeginRemoteSubmission("other", Record("x", "submitting"), "E1", ["one"]));
        Assert.Equal("acquiring", store.Get(Owner, "x")!.Entries[0].Status);
        // Nothing, or more than is reserved, is not a complete reservation and writes nothing.
        Assert.False(store.BeginRemoteSubmission(Owner, Record("x", "submitting"), "E1", []));
        Assert.False(store.BeginRemoteSubmission(Owner, Record("x", "submitting"), "E1", ["one", "two"]));
        Assert.Equal("acquiring", store.Get(Owner, "x")!.Entries[0].Status);
        Assert.True(store.BeginRemoteSubmission(Owner, Record("x", "submitting"), "E1", ["one", "one"]));
        Assert.Equal("submitting", store.Get(Owner, "x")!.Entries[0].Status);
        store.SaveOutcome(Owner, Record("x", "failed"), "E1", IntentOutcome.NotSubmitted);
        Assert.Throws<InvalidOperationException>(() => store.BeginRemoteSubmission(Owner, Record("x", "submitting"), "E1", ["one"]));
    }

    /// <summary>Every column of every reservation row.</summary>
    private string ReservationRows() => Scalar("SELECT group_concat(row,';') FROM (SELECT identity||'|'||execution_id||'|'||" +
        "entry_id||'|'||hash||'|'||endpoint AS row FROM submission_reservations ORDER BY identity)") as string ?? "";

    [Theory]
    // Missing altogether, and each of the two identities on its own.
    [InlineData("DELETE FROM submission_reservations")]
    [InlineData("DELETE FROM submission_reservations WHERE identity=@episode")]
    [InlineData("DELETE FROM submission_reservations WHERE identity<>@episode")]
    // Held, but not by this submission or not for what it is about to send.
    [InlineData("UPDATE submission_reservations SET execution_id='another'")]
    [InlineData("UPDATE submission_reservations SET execution_id='another' WHERE identity=@episode")]
    [InlineData("UPDATE submission_reservations SET entry_id='E2' WHERE identity=@episode")]
    [InlineData("UPDATE submission_reservations SET hash='other' WHERE identity=@episode")]
    [InlineData("UPDATE submission_reservations SET endpoint='other' WHERE identity=@episode")]
    public void AnIncompleteReservationIsNeverSent(string damage)
    {
        var left = "";
        var entry = Submit(Record("x"), beforeSend: () =>
        {
            // The last step before the boundary, after the reservation was made.
            Scalar(damage.Replace("@episode", "'" + store.Identity("episode-key") + "'"));
            left = ReservationRows();
        });

        Assert.Equal(("failed", "submission-reservation-incomplete"), (entry.Status, entry.Reason));
        Assert.Equal(0, transmission.Adds);
        var intent = Assert.Single(store.SubmissionIntents(Owner));
        Assert.Equal(("not-submitted", (string?)null), (intent.State, intent.Provenance));
        Assert.NotNull(intent.Resolved);
        // What was there is left exactly as it was, now and after recovery.
        for (var restart = 0; restart < 2; restart++)
        {
            var receipt = store.Get(Owner, "x")!.Entries[0];
            Assert.Equal(("failed", "submission-reservation-incomplete"), (receipt.Status, receipt.Reason));
            Assert.Equal("not-submitted", Assert.Single(store.SubmissionIntents(Owner)).State);
            Assert.Equal(left, ReservationRows());
            Reopen();
        }
        Assert.Equal(0, transmission.Adds);
    }

    private async Task<ExecutionRecord> Reconcile()
    {
        var service = new ExecutionReconciliationService(new ImportedSources(configuration), configuration, transmission, store,
            new ExecutionGate(), new NativeStateStore(configuration, TimeProvider.System));
        return await service.Reconcile(Owner, "x", default);
    }

    private ExecutionRecord Manual() => Record("x", origin: "manual", target: store.Identity(Settings.Endpoint.AbsoluteUri));

    [Fact]
    public async Task ReconciliationHandsOffAFoundTorrentOnceAndLeavesAMissingOneUncertain()
    {
        transmission.OnAdd = _ => throw new ExecutionProblem("transmission-timeout");
        Submit(Manual());
        store.Save(Owner, store.Get(Owner, "x")! with { Status = "reconciliation-required", FinishedAt = DateTimeOffset.UtcNow });

        await Reconcile();
        await Reconcile();
        Assert.Equal(("uncertain", (string?)null, "reconciliation-required", "transmission-timeout", 2L), Observed());

        transmission.Present = new(7, Hash, true);
        await Reconcile();
        await Reconcile();
        Reopen();
        Assert.Equal(("handed-off", "reconciled", "already-present", "transmission-reconciled-no-learning", 2L), Observed());
        Assert.Equal(1, transmission.Adds);
        Assert.Equal("manual", Assert.Single(store.SubmissionIntents(Owner)).Kind);
    }

    /// <summary>The ledger as a build without intents left it.</summary>
    private void RemoveIntentTables()
    {
        store.Dispose();
        Scalar("DROP TABLE submission_intents; DROP TABLE submission_intent_schema");
        store = new(configuration);
    }

    [Fact]
    public async Task ALedgerWithoutIntentsMigratesAndItsRecordsStayProtected()
    {
        var running = Record("x", "submitting", "manual", store.Identity(Settings.Endpoint.AbsoluteUri));
        store.Save(Owner, running);
        Assert.True(store.Reserve([store.Identity("old")], "x", "E1", Hash, store.Identity("http://127.0.0.1:9091")));
        store.SaveStateKeys(Owner, "x", "E1", ["tmdb_id=42"]);
        var rows = "SELECT (SELECT COUNT(*) FROM executions)||','||(SELECT COUNT(*) FROM submission_reservations)||','||" +
            "(SELECT COUNT(*) FROM execution_state_keys)||','||(SELECT hex(key) FROM execution_meta)";
        var before = Scalar(rows);

        RemoveIntentTables();

        Assert.Equal(before, Scalar(rows));
        Assert.Empty(store.SubmissionIntents(Owner));
        Assert.True(store.HasIdentity(store.Identity("old")));
        Assert.Equal((null, null, "reconciliation-required", "process-interrupted", 1L), Observed());

        // The old receipt reconciles as before, and gains no invented intent.
        transmission.Present = new(7, Hash, true);
        await Reconcile();
        Assert.Equal((null, null, "already-present", "transmission-reconciled-no-learning", 1L), Observed());
        Assert.False(store.Reserve([store.Identity("old")], "y", "E1", Hash, "endpoint"));
    }

    [Theory]
    [InlineData("UPDATE submission_intent_schema SET version=4")]
    [InlineData("ALTER TABLE submission_intents ADD COLUMN unexpected TEXT")]
    public void AnUnknownIntentSchemaIsRefusedAndLeftAlone(string change)
    {
        Submit(Record("x"));
        store.Dispose();
        Scalar(change);
        var before = Scalar("SELECT group_concat(sql,';') FROM sqlite_master") + "|" + Scalar("SELECT COUNT(*) FROM submission_intents");

        Assert.Throws<InvalidDataException>(() => new ExecutionHistoryStore(configuration));

        Assert.Equal(before, Scalar("SELECT group_concat(sql,';') FROM sqlite_master") + "|" + Scalar("SELECT COUNT(*) FROM submission_intents"));
    }

    [Fact]
    public async Task ConcurrentOpeningInitializesOneLedger()
    {
        store.Dispose();
        File.Delete(Ledger);
        var opened = new List<ExecutionHistoryStore>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            try { var next = new ExecutionHistoryStore(configuration); lock (opened) opened.Add(next); }
            catch (ExecutionProblem e) { Assert.Equal("execution-ledger-ownership-unavailable", e.Message); }
        })));
        store = Assert.Single(opened);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM submission_intent_schema"));
        Assert.True(store.Reserve(["one"], "x", "E1", Hash, "endpoint", new(Owner, "task", Release)));
    }

    [Fact]
    public void RemovingHistoryKeepsTheIntent()
    {
        Submit(Record("x"));
        store.Save(Owner, store.Get(Owner, "x")! with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow });
        store.Remove(Owner, "x");
        Reopen();
        Assert.Null(store.Get(Owner, "x"));
        Assert.Equal("handed-off", Assert.Single(store.SubmissionIntents(Owner)).State);
        Assert.False(store.Reserve([store.Identity("episode-key")], "y", "E1", Hash, "endpoint"));
    }

    [Fact]
    public void TitleDigestsAreExact()
    {
        var variants = new[] { "Show S01E01", "show S01E01", "Show  S01E01", " Show S01E01 ", "Show.S01E01", "Show S01E01 é", "Show S01E01 é" };
        Assert.Equal(variants.Length, variants.Select(ReleaseIdentity.Digest).Distinct().Count());
        Assert.All(variants, v => Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(v))), ReleaseIdentity.Digest(v)));
        Assert.Null(ReleaseIdentity.Digest("Show \ud800"));
    }

    private static DecidedRelease Decided(string identifier = "S01E01", int proper = 0, string quality = "1080p",
        bool pack = false, int episodes = 1) => new("ep", identifier, 1, 1, episodes, pack, false, quality, proper);

    private static SeriesIdentity Reported(string title) => OfflineSeriesParser.Parse(title, "Show",
        new(ReferenceDate: new DateOnly(2026, 11, 26))).Value!;

    [Fact]
    public void ReleaseIdentityIsTakenFromTheDecisionOnlyWhenNothingContradictsIt()
    {
        var reported = Reported("Show S01E01 1080p");
        ReleaseIdentity Of(DecidedRelease? decided, DecidedRelease? other = null, SeriesIdentity? report = null, string? name = "Show") =>
            RssSimulations.DecidedIdentity(decided, other, report ?? reported, name, LegacySeriesIdentities.Resolution.Empty);

        Assert.Equal(new ReleaseIdentity("Show", null, "S01E01", "1080p", 0), Of(Decided()));
        Assert.Equal(new ReleaseIdentity("Show", null, "S01E01", "1080p", 0), Of(Decided(), Decided()));
        var namesOnly = new ReleaseIdentity("Show");
        Assert.Equal(namesOnly, Of(Decided(), Decided(proper: 1)));
        Assert.Equal(namesOnly, Of(Decided(proper: 1)));
        Assert.Equal(namesOnly, Of(Decided(quality: "720p")));
        Assert.Equal(namesOnly, Of(Decided("S01E02")));
        Assert.Equal(namesOnly, RssSimulations.DecidedIdentity(Decided(), null, null, "Show", LegacySeriesIdentities.Resolution.Empty));
        // Several episodes have no single canonical identifier.
        Assert.Null(Of(Decided(pack: true)).Episode);
        Assert.Equal(new ReleaseIdentity(), Of(null));
        Assert.Equal(new ReleaseIdentity(), Of(Decided(), name: null));
    }
}
