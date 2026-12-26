using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// S2A: the store safety that outlives per-series authority. Store pairing, the freeze markers an
    /// earlier build left, and the refusal of every acquisition while such per-series state is
    /// outstanding (it is never discarded).
    /// </summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static StorePairing Pairing(Harness h) => h.Factory.Services.GetRequiredService<StorePairing>();
        private static string[] IntentRows(Harness h) => h.Rows(h.Ledger, "SELECT execution_id,entry_id FROM submission_intents ORDER BY sequence");

        private static async Task<JsonElement> PlanOnly(Harness h, params string[] titles)
        {
            h.Feed.Titles = titles;
            h.Daemon.Mode = "ok";
            using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        private static Task<HttpResponseMessage> ConfirmPlan(Harness h, JsonElement plan) =>
            h.Client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });

        /// <summary>A freeze marker as an earlier build's series authority wrote it.</summary>
        private static void FreezeAsEarlierBuild(Harness h, string seriesId) =>
            h.Sql(h.State, $"INSERT INTO native_series_freeze(owner,series_id,epoch,reason,recorded) VALUES('{h.Owner}','{seriesId}',1,'earlier-build','2026-01-01T00:00:00Z')");

        private static string[] PairingRows(Harness h) =>
            h.Rows(h.Ledger, "SELECT installation,ledger_id,state_id,phase FROM installation_pairing");

        [Fact]
        public async Task ANewInstallationIsPairedAndStaysPaired()
        {
            await using var h = await Harness.Start();

            var row = Assert.Single(PairingRows(h));
            Assert.EndsWith("|paired", row);
            await h.Restart();

            Assert.Equal(row, Assert.Single(PairingRows(h)));
            Assert.Equal("paired", Pairing(h).Inspect().State);
            Assert.Throws<SqliteException>(() => h.Sql(h.Ledger, "UPDATE installation_pairing SET state_id='other'"));
            Assert.Throws<SqliteException>(() => h.Sql(h.State, "DELETE FROM native_store_identity"));
        }

        /// <summary>The stores as a build before pairing left them.</summary>
        private static void Unpair(Harness h)
        {
            h.Sql(h.Ledger, "DROP TRIGGER installation_pairing_kept; DELETE FROM installation_pairing");
            h.Sql(h.State, "DROP TRIGGER native_store_identity_kept; DELETE FROM native_store_identity");
        }

        private static string Snapshot(Harness h, string path)
        {
            var copy = path + ".snapshot-" + Guid.NewGuid().ToString("N");
            using var source = new SqliteConnection($"Data Source={path};Pooling=False");
            using var target = new SqliteConnection($"Data Source={copy};Pooling=False");
            source.Open(); target.Open();
            source.BackupDatabase(target);
            return copy;
        }

        /// <summary>Stops the application, swaps files and starts it again.</summary>
        private static async Task Swap(Harness h, Action change)
        {
            h.Client.Dispose();
            h.Factory.Dispose();
            change();
            await h.Restart();
        }

        [Theory]
        // A missing or foreign store no longer starts at all: InstallationStorageTests.
        [InlineData("older-state", "state-older-than-ledger")]
        [InlineData("older-ledger", "ledger-older-than-state")]
        public async Task AMismatchedPairStopsEverySubmissionAndCanStillBeRead(string change, string expected)
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            var olderState = Snapshot(h, h.State);
            var olderLedger = Snapshot(h, h.Ledger);
            await h.Run([A]);

            await Swap(h, () =>
            {
                if (change == "older-state") File.Copy(olderState, h.State, true);
                if (change == "older-ledger") File.Copy(olderLedger, h.Ledger, true);
            });
            Grant(h);
            h.Factory.Services.GetRequiredService<IConfiguration>()[InstallationOperators.Setting] = JsonSerializer.Serialize(new[] { h.Owner });
            var adds = h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal));

            Assert.Equal(expected, Pairing(h).Inspect().State);
            var plan = await PlanOnly(h, Second);
            Assert.Equal("database-pairing-" + expected, plan.GetProperty("executionBlocker").GetString());
            using var confirm = await ConfirmPlan(h, plan);
            Assert.Equal(HttpStatusCode.Conflict, confirm.StatusCode);
            // The ledger itself refuses, whoever asks.
            var refusal = Assert.Throws<ExecutionProblem>(() => h.History.Reserve(["identity"], "exec-direct", "E1", "hash", "endpoint",
                new SubmissionIntent(h.Owner, "task", new())));
            Assert.Equal("database-pairing-" + expected, refusal.Message);
            using var manual = await h.Client.PostAsJsonAsync("/api/execution/manual/inspect",
                new { url = "magnet:?xt=urn:btih:" + new string('7', 40) + "&dn=Some.Movie.2020.1080p" });
            var inspected = await manual.Content.ReadFromJsonAsync<JsonElement>();
            using var manualConfirm = await h.Client.PostAsJsonAsync("/api/execution/manual/confirm",
                new { planId = inspected.GetProperty("id").GetString(), confirm = true });
            Assert.Equal(HttpStatusCode.Conflict, manualConfirm.StatusCode);
            Assert.Equal(adds, h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal)));

            // Diagnostics stay available, and say what was expected and what is there.
            var overview = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/pairing");
            Assert.Equal(expected, overview.GetProperty("status").GetProperty("state").GetString());
            Assert.True((await h.Client.GetAsync("/api/management/recovery/conflicts")).IsSuccessStatusCode);
        }

        [Fact]
        public async Task ARestoredPairOfOneBackupCannotBeToldApart()
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            var state = Snapshot(h, h.State);
            var ledger = Snapshot(h, h.Ledger);
            await h.Run([A]);

            await Swap(h, () => { File.Copy(state, h.State, true); File.Copy(ledger, h.Ledger, true); });

            // Nothing in either knows of the submission made after the backup. Stated, not solved.
            Assert.Equal("paired", Pairing(h).Inspect().State);
            Assert.Empty(IntentRows(h));
        }

        [Fact]
        public async Task AnInterruptedPairingIsCompletedOnlyForItsOwnStore()
        {
            // Nothing has used either store yet, as when pairing is first begun.
            await using var h = await Harness.Start(import: false);
            h.Unestablished = true;
            await h.Restart();
            h.Sql(h.Ledger, "UPDATE installation_pairing SET phase='initializing'");
            h.Sql(h.State, "DROP TRIGGER native_store_identity_kept; DELETE FROM native_store_identity");

            Assert.Equal("paired", Pairing(h).Verify().State);

            h.Sql(h.Ledger, "UPDATE installation_pairing SET phase='initializing'");
            h.Sql(h.State, "DROP TRIGGER IF EXISTS native_store_identity_final; UPDATE native_store_identity SET state_id='STother'");
            Assert.Equal("state-mismatch", Pairing(h).Verify().State);
        }

        [Fact]
        public async Task AFrozenSeriesIsSkippedByImportsWhileOthersContinue()
        {
            await using var h = await Harness.Start(["Show", "Other"], yaml: "[{Show: {identified_by: ep}}, {Other: {identified_by: ep}}]", releases: [(B, false)]);
            // A freeze marker an earlier build's series authority left (S2A: none is made any more).
            var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            FreezeAsEarlierBuild(h, id);
            var frozen = h.Rows(h.State, $"SELECT * FROM native_release_occurrence WHERE series_id='{id}'");
            h.Sql(h.Fixture.DatabasePath, "INSERT INTO series_episodes VALUES(9,'S02E01',2,1,'ep',1);" +
                "INSERT INTO episode_releases VALUES(90,9,'720p hdtv h264',0,1,'Show.S02E01.720p.HDTV.x264-AAA','2020')");

            var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);

            Assert.Equal(LegacyImportOutcome.Partial, report.Outcome);
            Assert.Equal(LegacyImportSeriesStatus.Frozen, report.Series.Single(s => s.SeriesId == id).Status);
            Assert.Equal(LegacyImportSeriesStatus.Completed, report.Series.Single(s => s.SeriesId == h.Store.ResolveSeries(h.Owner, "Other")!.Id).Status);
            Assert.Equal(frozen, h.Rows(h.State, $"SELECT * FROM native_release_occurrence WHERE series_id='{id}'"));

            foreach (var write in new Action[]
            {
                () => h.Store.MarkHistoryIncomplete(h.Owner, id), () => h.Store.MarkHistoryConflicted(h.Owner, id),
                () => h.Store.AddSeriesAlias(h.Owner, id, "Another name"), () => h.Store.RemoveSeriesAlias(h.Owner, id, "Show"),
                () => h.Store.SetSeriesBegin(h.Owner, id, "S01E01"), () => h.Store.SetSeriesIdentification(h.Owner, id, "ep"),
                () => h.Store.SetSeriesTask(h.Owner, id, "task", true)
            })
                Assert.Throws<NativeSeriesFrozenException>(write);
            // And whatever code writes, the store refuses.
            Assert.Throws<SqliteException>(() => h.Sql(h.State, $"UPDATE native_series SET history_state='pending' WHERE id='{id}'"));
            Assert.Throws<SqliteException>(() => h.Sql(h.State, $"DELETE FROM native_release_occurrence WHERE series_id='{id}'"));
            Assert.Throws<NativeSeriesFrozenException>(() => h.Store.RetireSourceGeneration(h.Owner,
                h.Store.SourceGeneration(h.Owner)!.Id, "RDfixture", "digest"));
        }

        [Fact]
        public async Task ARecoveryDecisionCannotRetireAFrozenHistory()
        {
            await using var h = await Contradicted();
            FreezeAsEarlierBuild(h, h.Store.ResolveSeries(h.Owner, "Show")!.Id);
            var rows = h.Rows(h.State, "SELECT * FROM native_release_occurrence");

            var refused = await Refused(h, Request(await Conflict(h, "source-generation"), "accept-new-generation"));

            Assert.Equal("recovery-series-frozen", refused);
            Assert.Empty(h.Rows(h.Ledger, "SELECT id FROM recovery_dispositions"));
            Assert.Equal(rows, h.Rows(h.State, "SELECT * FROM native_release_occurrence"));
        }

        /// <summary>
        /// S2A: per-series authority an earlier build left (a protected record, an unfinished
        /// transition, a claimed name or a freeze marker) stops every acquisition with one
        /// diagnostic, and the installation says so. Nothing of it is discarded.
        /// </summary>
        [Theory]
        [InlineData("record")]
        [InlineData("pending")]
        [InlineData("claim")]
        [InlineData("freeze")]
        public async Task OutstandingSeriesAuthorityOfAnEarlierBuildStopsEveryAcquisition(string left)
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            var id = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
            switch (left)
            {
                case "record":
                    h.Sql(h.Ledger, "CREATE TABLE authority_records(owner TEXT, series_id TEXT, state TEXT);" +
                        $"INSERT INTO authority_records VALUES('{h.Owner}','{id}','preparation')");
                    break;
                case "pending":
                    h.Sql(h.Ledger, $"CREATE TABLE authority_pending(owner TEXT, series_id TEXT); INSERT INTO authority_pending VALUES('{h.Owner}','{id}')");
                    break;
                case "claim":
                    h.Sql(h.Ledger, $"CREATE TABLE authority_claims(name TEXT, owner TEXT, series_id TEXT); INSERT INTO authority_claims VALUES('show','{h.Owner}','{id}')");
                    break;
                default: FreezeAsEarlierBuild(h, id); break;
            }
            await h.Restart();
            h.Factory.Services.GetRequiredService<IConfiguration>()[InstallationOperators.Setting] = JsonSerializer.Serialize(new[] { h.Owner });
            var adds = h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal));

            // Planned as withheld; a confirmation sends nothing.
            var plan = await PlanOnly(h, Second);
            using (var confirm = await ConfirmPlan(h, plan)) { }

            var unrelated = await PostOk(h, "/api/execution/manual/inspect", new { url = Magnet("Some.Movie.2020") + "&dn=Some.Movie.2020.1080p" });
            using (var manual = await h.Client.PostAsJsonAsync("/api/execution/manual/confirm", new { planId = unrelated.GetProperty("id").GetString(), confirm = true })) { }
            Assert.Equal(adds, h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal)));
            var refusal = Assert.Throws<ExecutionProblem>(() => h.History.Reserve(["identity"], "exec-direct", "E1", "hash", "endpoint",
                new SubmissionIntent(h.Owner, "task", new())));
            Assert.Equal("series-authority-outstanding", refusal.Message);
            // Said where an operator looks; nothing of it was removed.
            var installation = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/installation");
            Assert.Equal(("suspended", "series-authority-outstanding"),
                (installation.GetProperty("authority").GetString(), installation.GetProperty("reason").GetString()));
            Assert.NotEmpty(left == "freeze" ? h.Rows(h.State, "SELECT * FROM native_series_freeze")
                : h.Rows(h.Ledger, "SELECT * FROM authority_" + (left == "record" ? "records" : left == "pending" ? "pending" : "claims")));
        }
    }
}
