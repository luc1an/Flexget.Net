using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Conflict review and recovery decisions (architecture §38).</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static void Grant(Harness h) => h.Factory.Services.GetRequiredService<IConfiguration>()[RecoveryOperators.Setting] =
            JsonSerializer.Serialize(new[] { h.Owner });

        private static async Task<JsonElement[]> Conflicts(Harness h)
        {
            var body = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/recovery/conflicts?perPage=100");
            return [.. body.GetProperty("items").EnumerateArray()];
        }

        private static async Task<JsonElement> Conflict(Harness h, string type) =>
            (await Conflicts(h)).Single(c => c.GetProperty("type").GetString() == type);

        private static string[] Options(JsonElement conflict) =>
            [.. conflict.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("disposition").GetString()!)];

        private static object Request(JsonElement conflict, string disposition, string? request = null, string? series = null,
            string? supersedes = null, string? revision = null) => new
        {
            key = conflict.GetProperty("key").GetString(), revision = revision ?? conflict.GetProperty("revision").GetString(),
            disposition, reason = "reviewed by the fixture operator", requestId = request ?? Guid.NewGuid().ToString("N"),
            confirm = true, series, supersedes
        };

        private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(Harness h, object request)
        {
            using var response = await h.Client.PostAsJsonAsync("/api/management/recovery/dispositions", request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default);
        }

        private static async Task<JsonElement> Decide(Harness h, string type, string disposition, string? series = null)
        {
            var (status, body) = await Send(h, Request(await Conflict(h, type), disposition, series: series));
            Assert.True(status == HttpStatusCode.OK, body.ToString());
            return body;
        }

        private static async Task<string?> Refused(Harness h, object request)
        {
            var (status, body) = await Send(h, request);
            Assert.NotEqual(HttpStatusCode.OK, status);
            return body.ValueKind == JsonValueKind.Object ? body.GetProperty("error").GetString() : null;
        }

        private static string[] Reservations(Harness h) => h.Rows(h.Ledger,
            "SELECT execution_id,identity FROM submission_reservations UNION ALL SELECT execution_id,identity FROM episode_proper_claims ORDER BY 1,2");

        private static async Task<Harness> Uncertain(string title = A, bool gone = true)
        {
            var h = await Harness.Start();
            await h.Run([title], "response-lost");
            // The torrent is not in Transmission any more, which on its own proves nothing.
            if (gone) h.Daemon.Torrents.Clear();
            Grant(h);
            return h;
        }

        // ---------- Uncertain submissions ----------

        [Fact]
        public async Task AnUncertainSubmissionThatHappenedIsHeldAndTheUncertaintyStaysOnRecord()
        {
            await using var h = await Uncertain();
            var database = SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath));
            var held = Reservations(h);
            var calls = h.Daemon.Calls.Count;
            var conflict = await Conflict(h, "uncertain-submission");
            Assert.Equal(["happened", "not-happened"], Options(conflict));

            var disposition = await Decide(h, "uncertain-submission", "happened");

            Assert.Equal("complete", disposition.GetProperty("state").GetString());
            Assert.Equal("uncertain", disposition.GetProperty("evidence").GetProperty("recordedState").GetString());
            Assert.Equal(["uncertain"], h.Rows(h.Ledger, "SELECT state FROM submission_intents"));
            Assert.Equal(["happened"], h.Rows(h.Ledger, "SELECT outcome FROM recovered_intents"));
            Assert.Equal(("handed-off", "operator-attested"),
                (h.History.SubmissionIntents(h.Owner).Single().State, h.History.SubmissionIntents(h.Owner).Single().Provenance));
            Assert.Equal(held, Reservations(h));
            // Both facts are events: nothing is rewritten.
            Assert.Equal(["discovered", "uncertain", "handed-off"], h.Rows(h.State, "SELECT kind FROM native_release_event ORDER BY sequence"));
            Assert.Equal(Expected((A, true)), h.Order());
            // Deciding contacted nothing.
            Assert.Equal(calls, h.Daemon.Calls.Count);
            Assert.Equal(database, SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath)));

            await h.Restart();
            Grant(h);
            Assert.DoesNotContain(await Conflicts(h), c => !c.GetProperty("resolved").GetBoolean());
            Assert.Equal(("filtered-out", "EpisodeQualityDownloaded"), Assert.Single(Statuses(await h.Run([Proper.Replace("PROPER.", "")]))));
            // Held like any handoff: its proper follows it.
            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([Proper]))).Item1);
        }

        [Fact]
        public async Task AnUncertainSubmissionThatDidNotHappenIsReleasedAndNothingIsRetried()
        {
            await using var h = await Uncertain();
            var adds = Adds(h);

            await Decide(h, "uncertain-submission", "not-happened");

            Assert.Empty(Reservations(h));
            Assert.Equal(adds, Adds(h));
            Assert.Equal(["uncertain"], h.Rows(h.Ledger, "SELECT state FROM submission_intents"));
            Assert.Equal(["discovered", "uncertain", "not-submitted"], h.Rows(h.State, "SELECT kind FROM native_release_event ORDER BY sequence"));
            var receipt = h.History.List(h.Owner).Single();
            Assert.Equal(("blocked", "operator-attested-not-submitted"), (receipt.Entries[0].Status, receipt.Entries[0].Reason));
            Assert.DoesNotContain(h.Unified().Refusals, r => r.Code is "submission-uncertain" or "intent-event-conflict");

            // A later ordinary run decides about the release again.
            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([A]))).Item1);
            Assert.Equal(adds + 1, Adds(h));
        }

        [Theory]
        [InlineData("present", "recovery-torrent-present")]
        [InlineData("target", "transmission-target-changed")]
        [InlineData("unreachable", "recovery-transmission-unavailable")]
        public async Task NotHappenedIsRefusedWhenTransmissionDisprovesOrCannotAnswer(string situation, string code)
        {
            await using var h = await Uncertain(gone: situation != "present");
            var held = Reservations(h);
            if (situation == "target")
                h.Factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_TRANSMISSION_RPC_URL"] = "http://127.0.0.2:9091/transmission/rpc";
            if (situation == "unreachable") h.Daemon.Mode = "unreachable";

            var error = await Refused(h, Request(await Conflict(h, "uncertain-submission"), "not-happened"));

            Assert.Equal(code, error);
            Assert.Equal(held, Reservations(h));
            Assert.Empty(h.Rows(h.Ledger, "SELECT * FROM recovery_dispositions"));
        }

        [Fact]
        public async Task ReleasingAnUncertainProperKeepsTheConfirmedOriginal()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            var original = Reservations(h);
            await h.Run([Proper], "response-lost");
            h.Daemon.Torrents.Remove(TorrentMetainfo.Magnet(Magnet(Proper)).Hash);
            Grant(h);
            Assert.True(Reservations(h).Length > original.Length);

            await Decide(h, "uncertain-submission", "not-happened");

            Assert.Equal(original, Reservations(h));
            Assert.Equal("filtered-out", Assert.Single(Statuses(await h.Run([A]))).Item1);
            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([Proper]))).Item1);
        }

        [Fact]
        public async Task AProperWaitsForAnUncertainOriginalUntilItIsDecided()
        {
            await using var h = await Uncertain();
            Assert.Equal("proper-awaits-confirmed-submission", Assert.Single(Statuses(await h.Run([Proper]))).Item2);

            await Decide(h, "uncertain-submission", "happened");

            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([Proper]))).Item1);
        }

        [Fact]
        public async Task ALaterHappenedSupersedesNotHappenedAndTakesTheReservationBack()
        {
            await using var h = await Uncertain();
            var held = Reservations(h);
            var first = await Decide(h, "uncertain-submission", "not-happened");
            var conflict = await Conflict(h, "uncertain-submission");
            Assert.Equal(["happened"], Options(conflict));
            Assert.True(conflict.GetProperty("resolved").GetBoolean());
            Assert.Equal("recovery-already-resolved", await Refused(h, Request(conflict, "happened")));

            var (status, _) = await Send(h, Request(conflict, "happened", supersedes: first.GetProperty("id").GetString()));

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(held, Reservations(h));
            var history = (await h.Client.GetFromJsonAsync<JsonElement>("/api/management/recovery/dispositions")).GetProperty("items");
            Assert.Equal([("happened", false), ("not-happened", true)], history.EnumerateArray()
                .Select(d => (d.GetProperty("disposition").GetString(), d.GetProperty("superseded").GetBoolean())));
            // Nothing frees it again.
            var settled = await Conflict(h, "uncertain-submission");
            Assert.Empty(Options(settled));
            Assert.Equal("recovery-disposition-not-allowed", await Refused(h, Request(settled, "not-happened")));
        }

        [Fact]
        public async Task ARequestBindsToItsEvidenceAndRepeatsNothing()
        {
            await using var h = await Uncertain(gone: false);
            var reviewed = await Conflict(h, "uncertain-submission");
            var request = Guid.NewGuid().ToString("N");
            Assert.Equal("recovery-evidence-stale", await Refused(h, Request(reviewed, "happened", revision: new string('0', 64))));
            Assert.Equal("recovery-disposition-not-allowed", await Refused(h, Request(reviewed, "reviewed")));
            Assert.Equal("recovery-input-invalid", await Refused(h, Request(reviewed, "happened", request: "x")));

            var (first, recorded) = await Send(h, Request(reviewed, "happened", request));
            var (second, repeated) = await Send(h, Request(reviewed, "happened", request));

            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first, second));
            Assert.Equal(recorded.GetProperty("id").GetString(), repeated.GetProperty("id").GetString());
            Assert.Single(h.Rows(h.Ledger, "SELECT * FROM recovery_dispositions"));
            Assert.Equal("recovery-request-reused", await Refused(h, Request(reviewed, "not-happened", request)));
            // The records cannot be changed or removed.
            Assert.ThrowsAny<Exception>(() => h.Sql(h.Ledger, "UPDATE recovery_dispositions SET reason='x'"));
            Assert.ThrowsAny<Exception>(() => h.Sql(h.Ledger, "DELETE FROM recovery_dispositions"));
            Assert.ThrowsAny<Exception>(() => h.Sql(h.Ledger, "DELETE FROM recovered_intents"));
        }

        [Fact]
        public async Task AReconciliationMadeMeanwhileMakesTheReviewStale()
        {
            await using var h = await Uncertain(gone: false);
            var reviewed = await Conflict(h, "uncertain-submission");
            await h.Reconcile(JsonSerializer.SerializeToElement(h.History.List(h.Owner).Single(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var error = await Refused(h, Request(reviewed, "not-happened"));

            Assert.Equal("recovery-conflict-unknown", error);
            Assert.Single(Reservations(h).Select(r => r.Split('|')[0]).Distinct());
        }

        [Fact]
        public async Task TwoContradictoryDecisionsCannotBothSucceed()
        {
            await using var h = await Uncertain();
            var reviewed = await Conflict(h, "uncertain-submission");

            var results = await Task.WhenAll(Send(h, Request(reviewed, "happened")), Send(h, Request(reviewed, "not-happened")));

            Assert.Single(results, r => r.Status == HttpStatusCode.OK);
            Assert.Single(h.Rows(h.Ledger, "SELECT * FROM recovery_dispositions"));
        }

        [Fact]
        public async Task AnExecutionOrImportInProgressRefusesADecision()
        {
            await using var h = await Uncertain();
            var reviewed = await Conflict(h, "uncertain-submission");
            var gate = h.Factory.Services.GetRequiredService<ExecutionGate>();
            Assert.True(gate.Semaphore.Wait(0));
            try { Assert.Equal("execution-busy", await Refused(h, Request(reviewed, "happened"))); }
            finally { gate.Semaphore.Release(); }
            using (h.Factory.Services.GetRequiredService<SeriesImportService>().TryHold(h.Owner))
                Assert.Equal("series-import-busy", await Refused(h, Request(reviewed, "happened")));
            Assert.Empty(h.Rows(h.Ledger, "SELECT * FROM recovery_dispositions"));
        }

        [Fact]
        public async Task AnInterruptedProjectionIsReportedPendingUntilItIsApplied()
        {
            await using var h = await Uncertain();
            h.Events.Observe = (_, _) => throw new IOException("stopped");

            var disposition = await Decide(h, "uncertain-submission", "happened");

            Assert.Equal("pending-projection", disposition.GetProperty("state").GetString());
            await h.Restart();
            Grant(h);
            Assert.Contains(h.Unified().Refusals, r => r.Code == "handoff-not-projected");
            var id = disposition.GetProperty("id").GetString();
            using var applied = await h.Client.PostAsJsonAsync($"/api/management/recovery/dispositions/{id}/apply", new { });
            Assert.Equal("complete", (await applied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
            var events = h.Stored();
            using var again = await h.Client.PostAsJsonAsync($"/api/management/recovery/dispositions/{id}/apply", new { });
            Assert.Equal(events, h.Stored());
            Assert.Equal(1, Adds(h));
        }

        // ---------- Who may ----------

        [Fact]
        public async Task OnlyAListedRecoveryOperatorWithATokenAndOnlyForTheirOwnEvidence()
        {
            await using var h = await Uncertain();
            var reviewed = await Conflict(h, "uncertain-submission");
            var settings = h.Factory.Services.GetRequiredService<IConfiguration>();
            using (var anonymous = h.Factory.CreateClient(new() { AllowAutoRedirect = false }))
                Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/management/recovery/conflicts")).StatusCode);

            // An import operator is not a recovery operator, and nobody is one by default.
            foreach (var value in new string?[] { null, "[]", "[\"*\"]", "not json", JsonSerializer.Serialize(new[] { "someone-else" }) })
            {
                settings[RecoveryOperators.Setting] = value;
                settings[SeriesImportOperators.Setting] = JsonSerializer.Serialize(new[] { h.Owner });
                Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync("/api/management/recovery/conflicts")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await Send(h, Request(reviewed, "happened"))).Status);
            }
            Grant(h);
            var token = h.Client.DefaultRequestHeaders.GetValues("X-CSRF-TOKEN").Single();
            h.Client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync("/api/management/recovery/dispositions", Request(reviewed, "happened"))).StatusCode);
            h.Client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
            Assert.Empty(h.Rows(h.Ledger, "SELECT * FROM recovery_dispositions"));

            // Another owner has nothing of this one, and cannot decide about it.
            var recovery = h.Factory.Services.GetRequiredService<RecoveryService>();
            Assert.Empty(recovery.Inventory("another-owner", default).Conflicts);
            var problem = await Assert.ThrowsAsync<RecoveryProblem>(() => recovery.Decide("another-owner", "another-owner",
                new(reviewed.GetProperty("key").GetString()!, reviewed.GetProperty("revision").GetString()!, "not-happened", "r", "request-0001", true), default));
            Assert.Equal("recovery-conflict-unknown", problem.Message);
            Assert.NotEmpty(Reservations(h));
        }

        // ---------- Attestations ----------

        [Fact]
        public async Task AManualAdditionIsDeclaredOrAttributedAndTheDeclarationCanBeWithdrawn()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            h.Sql(h.Ledger, """
                INSERT INTO submission_intents(execution_id,entry_id,owner,kind,endpoint,hash,state,provenance,created,resolved)
                SELECT 'manual-execution','E1',owner,'manual',endpoint,'ffffffffffffffffffffffffffffffffffffffff',state,provenance,created,resolved FROM submission_intents
                """);
            Grant(h);
            var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            Assert.Contains("manual-submission-unattributed", Codes(h, series));
            var runtime = Statuses(await Plan(h, A, Second));

            var declared = await Decide(h, "manual-submission", "unrelated");
            Assert.DoesNotContain("manual-submission-unattributed", Codes(h, series));
            var conflict = await Conflict(h, "manual-submission");
            Assert.Equal(["unrelated", "attributed", "revoke"], Options(conflict));

            var (status, attributed) = await Send(h, Request(conflict, "attributed", series: series, supersedes: declared.GetProperty("id").GetString()));
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("manual-submission-attributed", Codes(h, series));

            var (revoked, _) = await Send(h, Request(await Conflict(h, "manual-submission"), "revoke", supersedes: attributed.GetProperty("id").GetString()));
            Assert.Equal(HttpStatusCode.OK, revoked);
            // A superseded declaration does not come back.
            Assert.Contains("manual-submission-unattributed", Codes(h, series));
            // No decision changes what an ordinary run does.
            Assert.Equal(runtime, Statuses(await Plan(h, A, Second)));
        }

        private static string[] Codes(Harness h, string series)
        {
            var recovery = h.Factory.Services.GetRequiredService<RecoveryService>();
            return [.. UnifiedReleaseHistory.Read(h.Store, h.History, h.Owner, series, default, recovery.Inventory(h.Owner, default).Resolved)
                .Refusals.Select(r => r.Code)];
        }

        [Fact]
        public async Task AReservationWithoutAnIntentIsReviewedAndStaysReserved()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            h.Sql(h.Ledger, "DELETE FROM submission_intents");
            Grant(h);
            var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            var held = Reservations(h);
            Assert.Contains("submission-without-intent", Codes(h, series));

            await Decide(h, "unidentified-submission", "reviewed");

            Assert.DoesNotContain("submission-without-intent", Codes(h, series));
            Assert.Equal(held, Reservations(h));
            Assert.Equal("native-receipt-present", Assert.Single(Statuses(await Plan(h, A))).Item1);
        }

        [Fact]
        public async Task AnExecutionWithoutDiscoveriesIsReviewed()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            h.Sql(h.Ledger, "DELETE FROM release_observation_batches");
            Grant(h);
            var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            Assert.Contains("execution-without-discovery-record", Codes(h, series));

            await Decide(h, "unobserved-execution", "reviewed");

            Assert.DoesNotContain("execution-without-discovery-record", Codes(h, series));
        }

        [Fact]
        public async Task ReviewedSightingsStopWithholdingUntilThereIsANewOne()
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            string Insert(string execution) => $"""
                INSERT INTO release_observations(execution_id,entry_id,owner,configured_series,canonical_series,unverified)
                VALUES('{execution}','E9','{h.Owner}','Show','Show','unsupported-discovery-path')
                """;
            h.Sql(h.Ledger, Insert("one"));
            h.Events.Replay(h.Owner);
            Grant(h);
            var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            Assert.Contains("unsupported-discovery-path", Codes(h, series));

            await Decide(h, "unverified-discovery", "reviewed");
            Assert.DoesNotContain("unsupported-discovery-path", Codes(h, series));

            h.Sql(h.Ledger, Insert("two"));
            h.Events.Replay(h.Owner);
            var conflict = await Conflict(h, "unverified-discovery");
            Assert.True(conflict.GetProperty("stale").GetBoolean());
            Assert.False(conflict.GetProperty("resolved").GetBoolean());
            Assert.Contains("unsupported-discovery-path", Codes(h, series));
        }

        [Theory]
        [InlineData("discovered", true)]
        [InlineData("handed-off", false)]
        public async Task EventsOfAnotherLedgerAreSetAsideOnlyWhenTheyHoldNothing(string kind, bool allowed)
        {
            await using var h = await Harness.Start();
            await h.Run([A]);
            h.Sql(h.State, $"""
                INSERT INTO native_release_event(id,owner,ledger_id,kind,execution_id,entry_id,ledger_sequence,recorded)
                VALUES('foreign','{h.Owner}','Lforeign','{kind}','x','E1',1,'2026')
                """);
            Grant(h);
            var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            var conflict = await Conflict(h, "foreign-ledger-events");
            Assert.Equal(allowed ? ["acknowledged"] : [], Options(conflict));

            if (allowed) await Decide(h, "foreign-ledger-events", "acknowledged");
            else Assert.Equal("recovery-disposition-not-allowed", await Refused(h, Request(conflict, "acknowledged")));

            Assert.Equal(!allowed, Codes(h, series).Contains("events-of-another-ledger"));
        }

        // ---------- What no decision resolves ----------

        [Theory]
        [InlineData("handoff-without-discovery", "record-it-in-python-and-import")]
        [InlineData("imported-history-unavailable", "import")]
        [InlineData("open-submission", "restart-recovery-records-it-as-uncertain")]
        public async Task AConflictThatNoDecisionResolvesSaysWhatDoes(string type, string procedure)
        {
            await using var h = await Harness.Start(observe: type != "handoff-without-discovery");
            if (type != "imported-history-unavailable") await h.Run([A]);
            if (type == "handoff-without-discovery") new ReleaseEvents(h.Store, h.History,
                h.Factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ReleaseEvents>>()).Replay(h.Owner);
            if (type == "imported-history-unavailable") h.Sql(h.State, "UPDATE native_series SET history_state='pending'");
            if (type == "open-submission") h.Sql(h.Ledger, """
                INSERT INTO submission_intents(execution_id,entry_id,owner,kind,configured_series,endpoint,hash,state,created)
                SELECT 'open','E1',owner,'task','Show',endpoint,hash,'reserved',created FROM submission_intents
                """);
            Grant(h);

            var conflict = (await Conflicts(h)).First(c => c.GetProperty("type").GetString() == type);

            Assert.Empty(Options(conflict));
            Assert.Equal(procedure, conflict.GetProperty("procedure").GetString());
            Assert.Equal("recovery-disposition-not-allowed", await Refused(h, Request(conflict, "reviewed")));
        }

        public static TheoryData<string, string> Unresolvable() => new()
        {
            { "partial-import", "run-the-import-again" },
            { "import-conflict", "correct-the-source-and-import" },
            { "season-pack-unsupported", "unsupported" },
            { "series-identity-ambiguous", "correct-the-source-or-aliases-and-import" },
            { "imported-title-unknown", "import-a-copy-with-the-title-or-accept-a-new-generation" },
            { "native-and-imported-order-unknown", "no-safe-recovery-the-order-was-never-recorded" },
            { "intent-event-conflict", "no-safe-recovery-restore-a-consistent-backup" },
            { "intent-receipt-conflict", "no-safe-recovery-restore-a-consistent-backup" },
            { "handoff-not-projected", "replay-the-projection" },
            { "discovery-not-projected", "replay-the-projection" },
        };

        [Theory, MemberData(nameof(Unresolvable))]
        public async Task EveryConflictWithoutADecisionNamesItsRemedy(string type, string procedure)
        {
            var late = type is "native-and-imported-order-unknown";
            var untitled = type == "imported-title-unknown";
            await using var h = await Harness.Start(series: type == "series-identity-ambiguous" ? ["Show", "Other"] : null,
                releases: late ? [(B, false)] : untitled ? [(A, false)] : null, import: !late && !untitled);
            if (untitled) { h.Sql(h.Fixture.DatabasePath, "UPDATE episode_releases SET title=NULL"); h.Import(); }
            if (type is "handoff-not-projected" or "discovery-not-projected") h.Events.Observe = (_, _) => throw new IOException("stopped");
            if (type != "series-identity-ambiguous") await h.Run([A]);
            switch (type)
            {
                case "partial-import": h.Sql(h.State, "UPDATE native_import_runs SET status='running'"); break;
                case "import-conflict":
                    h.Sql(h.State, "INSERT INTO native_import_conflicts(id,owner,run_id,series_id,kind,detail,resolved,recorded) " +
                        "SELECT 'C1',owner,id,NULL,'series-identity','two-claims',0,started FROM native_import_runs"); break;
                case "season-pack-unsupported":
                    h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_seasons VALUES(1,'S01','ep',1,1); INSERT INTO season_releases VALUES(1,1,'720p hdtv',0,1,'x','2020')");
                    h.Import(); break;
                case "series-identity-ambiguous":
                    h.Store.ProjectRelease(h.Owner, h.Outbox.ReleaseLedgerId,
                        new NativeReleaseFact("observed", "x", "E1", 1, "Show", "Other", "S01E01", "720p hdtv h264", 0, Sha(A))); break;
                case "native-and-imported-order-unknown": h.Import(); break;
                case "intent-event-conflict":
                    h.Sql(h.State, "INSERT INTO native_release_event(id,owner,ledger_id,kind,execution_id,entry_id,ledger_sequence,configured_series,recorded) " +
                        "SELECT 'extra',owner,ledger_id,'not-submitted',execution_id,entry_id,ledger_sequence,configured_series,recorded " +
                        "FROM native_release_event WHERE kind='handed-off'"); break;
                case "intent-receipt-conflict":
                    h.Sql(h.Ledger, "UPDATE executions SET body=replace(body,'\"submitted\"','\"failed\"')"); break;
            }
            Grant(h);

            var conflict = (await Conflicts(h)).First(c => c.GetProperty("type").GetString() == type);

            Assert.Empty(Options(conflict));
            Assert.Equal(procedure, conflict.GetProperty("procedure").GetString());
            Assert.Equal("recovery-disposition-not-allowed", await Refused(h, Request(conflict, "reviewed")));
        }

        // ---------- Source replacement ----------

        [Theory]
        [InlineData("UPDATE episode_releases SET title='Show.S01E01.720p.HDTV.x264-ZZZ' WHERE id=1", "1,0,1,1,1")]
        [InlineData("DELETE FROM episode_releases; INSERT INTO episode_releases VALUES(90,1,'720p hdtv h264',0,1,'" + A + "','2020')", "0,1,1,0,0")]
        [InlineData("DELETE FROM episode_releases WHERE id=1", "0,0,1,0,1")]
        // Reused id, same release elsewhere, missing, added, missing downloaded.
        public async Task AReplacedSourceIsAcceptedAsANewGenerationAndTheOldOneKept(string change, string expected)
        {
            await using var h = await Harness.Start(releases: [(A, true), (B, false)]);
            h.Sql(h.Fixture.DatabasePath, change);
            h.Factory.Services.GetRequiredService<IConfiguration>()[SeriesImportOperators.Setting] = JsonSerializer.Serialize(new[] { h.Owner });
            _ = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
            Grant(h);
            var old = h.Store.SourceGeneration(h.Owner)!.Id;
            var occurrences = h.Rows(h.State, "SELECT * FROM native_release_occurrence ORDER BY source_release_id");
            var database = SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath));
            var runtime = Statuses(await Plan(h, A, Second));
            var conflict = await Conflict(h, "source-generation");
            Assert.Equal(["accept-new-generation"], Options(conflict));
            Assert.NotEqual(0, conflict.GetProperty("evidence").GetProperty("affectedSeries").GetInt32());
            var differences = conflict.GetProperty("evidence").GetProperty("differences");
            Assert.Equal("compared", differences.GetProperty("comparison").GetString());
            var series = Assert.Single(differences.GetProperty("series").EnumerateArray());
            Assert.Equal(expected, string.Join(',', new[] { "idReusedForAnother", "sameReleaseOtherId", "missing", "added", "missingDownloaded" }
                .Select(name => series.GetProperty(name).GetInt32())));
            Assert.Equal("S01E01", series.GetProperty("missingSamples")[0].GetProperty("episode").GetString());
            Assert.DoesNotContain("HDTV", conflict.GetProperty("evidence").ToString());

            var disposition = await Decide(h, "source-generation", "accept-new-generation");

            Assert.Equal("complete", disposition.GetProperty("state").GetString());
            Assert.True(h.Store.GenerationRetired(h.Owner, old));
            Assert.Null(h.Store.SourceGeneration(h.Owner));
            Assert.Equal(occurrences.Length, h.Rows(h.State, "SELECT * FROM native_archived_row WHERE source_table='native_release_occurrence'").Length);
            Assert.ThrowsAny<Exception>(() => h.Sql(h.State, "DELETE FROM native_archived_row"));
            Assert.Equal("pending", h.Rows(h.State, "SELECT history_state FROM native_series WHERE normalized_name='show'").Single());

            h.Import();

            var generation = h.Store.SourceGeneration(h.Owner)!;
            Assert.NotEqual(old, generation.Id);
            Assert.Equal(("initial", null), (generation.Basis, generation.Contradiction));
            Assert.DoesNotContain(await Conflicts(h), c => c.GetProperty("type").GetString() == "source-generation");
            Assert.Equal(database, SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath)));
            Assert.Equal(runtime, Statuses(await Plan(h, A, Second)));
        }

        [Fact]
        public async Task AWithdrawnDownloadedFlagIsShownBeforeTheDecision()
        {
            await using var h = await Harness.Start(releases: [(A, true), (B, false)]);
            h.Sql(h.Fixture.DatabasePath, "UPDATE episode_releases SET downloaded=0 WHERE id=1");
            _ = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
            Grant(h);

            var evidence = (await Conflict(h, "source-generation")).GetProperty("evidence");

            var series = Assert.Single(evidence.GetProperty("differences").GetProperty("series").EnumerateArray());
            Assert.Equal((1, 0, 0), (series.GetProperty("downloadedWithdrawn").GetInt32(),
                series.GetProperty("missing").GetInt32(), series.GetProperty("added").GetInt32()));
            Assert.True(series.GetProperty("withdrawnSamples")[0].GetProperty("downloaded").GetBoolean());
        }

        [Fact]
        public async Task ASourceDecisionInterruptedBeforeItsEffectStaysPending()
        {
            await using var h = await Harness.Start(releases: [(A, true)]);
            h.Sql(h.Fixture.DatabasePath, "UPDATE episode_releases SET title='Show.other' WHERE id=1");
            _ = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
            Grant(h);
            var old = h.Store.SourceGeneration(h.Owner)!.Id;
            var conflict = await Conflict(h, "source-generation");
            // The ledger record alone, as a process that stopped before the native store left it.
            ((IRecoveryLedger)h.History).RecordDisposition(new("RD-interrupted", h.Owner, h.Owner, "source-generation",
                conflict.GetProperty("key").GetString()!, "{}", conflict.GetProperty("evidence").GetRawText(), conflict.GetProperty("revision").GetString()!,
                "accept-new-generation", "r", "request-interrupted", new string('0', 64), null, DateTimeOffset.UtcNow, false));
            await h.Restart();
            Grant(h);
            var listed = (await h.Client.GetFromJsonAsync<JsonElement>("/api/management/recovery/dispositions")).GetProperty("items")[0];
            Assert.Equal("pending-projection", listed.GetProperty("state").GetString());
            Assert.False(h.Store.GenerationRetired(h.Owner, old));

            using var applied = await h.Client.PostAsJsonAsync("/api/management/recovery/dispositions/RD-interrupted/apply", new { });

            Assert.Equal("complete", (await applied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
            Assert.True(h.Store.GenerationRetired(h.Owner, old));
        }
    }
}
