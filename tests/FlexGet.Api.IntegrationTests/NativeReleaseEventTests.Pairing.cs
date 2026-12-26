using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Execution;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// What two unpaired stores have to show before they are paired, what an installation
    /// operator can answer for, and what an interrupted write between them leaves behind.
    /// </summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static void GrantInstallation(Harness h) => h.Factory.Services.GetRequiredService<IConfiguration>()[InstallationOperators.Setting] =
            JsonSerializer.Serialize(new[] { h.Owner });

        /// <summary>The audit the import service writes; the fixture imports without it.</summary>
        private static void AuditImports(Harness h)
        {
            foreach (var run in h.Rows(h.State, "SELECT id,owner FROM native_import_runs"))
            {
                var parts = run.Split('|');
                h.Sql(h.Ledger, "INSERT OR IGNORE INTO series_import_audit(request_id,owner,operator,operation,source_kind,requested,run_id," +
                    $"finished,outcome) VALUES('{Guid.NewGuid():N}','{parts[1]}','{parts[1]}','series-import','mounted','2026-01-01T00:00:00Z'," +
                    $"'{parts[0]}','2026-01-01T00:00:01Z','completed')");
            }
        }

        /// <summary>One confirmed submission, then the stores as a build before pairing left them.</summary>
        private static async Task<Harness> Used()
        {
            var h = await Harness.Start(releases: [(B, false)]);
            await h.Run([A]);
            AuditImports(h);
            return h;
        }

        private static void Without(Harness h, string database, string table, string sql)
        {
            foreach (var trigger in h.Rows(database, $"SELECT name FROM sqlite_master WHERE type='trigger' AND tbl_name='{table}'"))
                h.Sql(database, "DROP TRIGGER " + trigger);
            h.Sql(database, sql);
        }

        /// <summary>Started again over paired stores of which one was restored.</summary>
        private static async Task<PairingStatus> Restored(Harness h, Action change)
        {
            await Swap(h, change);
            Grant(h);
            return Pairing(h).Inspect();
        }

        private static async Task<PairingStatus> Reopened(Harness h, Action change)
        {
            // No host starts with unpaired stores (S4B.2). What pairing makes of them is asked of a
            // running one, whose stores change beneath it.
            h.Unestablished = true;
            await h.Restart();
            change();
            Grant(h);
            Pairing(h).Verify();
            return Pairing(h).Inspect();
        }

        private static async Task<(HttpStatusCode Status, string? Error)> Adopt(Harness h, PairingStatus status, string? request = null,
            string? revision = null, string? ledger = null, bool acknowledged = true, string statement = "These are one installation.")
        {
            using var response = await h.Client.PostAsJsonAsync("/api/management/pairing/adopt", new
            {
                requestId = request ?? Guid.NewGuid().ToString(), revision = revision ?? status.Report?.Revision ?? new string('0', 64),
                expectedLedger = ledger ?? status.ActualLedger, statement,
                reconciliation = "Compared the Transmission torrent list and the Python history with both databases.",
                storesAreOneInstallation = true, completenessNotProven = acknowledged, confirm = true
            });
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Contains("\"error\"") ? JsonDocument.Parse(text).RootElement.GetProperty("error").GetString() : null);
        }

        private static async Task SubmissionsRefused(Harness h, string state)
        {
            var adds = h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal));
            using var confirm = await ConfirmPlan(h, await PlanOnly(h, Second));
            Assert.Equal(HttpStatusCode.Conflict, confirm.StatusCode);
            var refusal = Assert.Throws<ExecutionProblem>(() => h.History.Reserve(["identity"], "exec-direct", "E1", "hash", "endpoint",
                new SubmissionIntent(h.Owner, "task", new())));
            Assert.Equal("database-pairing-" + state, refusal.Message);
            Assert.Equal(adds, h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal)));
        }

        private static string[] Codes(PairingStatus status) =>
            [.. status.Report!.Contradictions.Concat(status.Report.Gaps).Select(f => f.Code).Order(StringComparer.Ordinal)];

        [Fact]
        public async Task CompleteMatchingEvidenceIsPairedAndAudited()
        {
            await using var h = await Used();

            var status = await Reopened(h, () => Unpair(h));

            Assert.Equal("paired", status.State);
            Assert.Contains("Every reference", Pairing(h).History().Last().Statement);
        }

        [Theory]
        // An older ledger: the state store knows of a submission, an observation or a receipt it does not.
        [InlineData("missing-intent", "pairing-evidence-inconsistent", "handoff-without-intent")]
        [InlineData("missing-observation", "pairing-evidence-inconsistent", "discovery-without-observation")]
        [InlineData("missing-receipt", "pairing-evidence-inconsistent", "receipt-unknown-to-ledger")]
        [InlineData("checkpoint-ahead", "pairing-evidence-inconsistent", "state-ahead-of-ledger")]
        [InlineData("missing-reservation", "pairing-evidence-inconsistent", "intent-without-protection")]
        [InlineData("several-ledgers", "pairing-evidence-inconsistent", "events-of-another-ledger")]
        [InlineData("missing-disposition", "pairing-evidence-inconsistent", "retirement-without-disposition")]
        [InlineData("orphan-marker", "pairing-evidence-inconsistent", "freeze-marker-without-authority")]
        [InlineData("missing-import", "pairing-evidence-inconsistent", "import-run-missing-in-state")]
        public async Task AContradictionIsReportedAndCannotBeAdopted(string change, string state, string code)
        {
            await using var h = await Used();

            var status = await Reopened(h, () =>
            {
                Unpair(h);
                if (change == "missing-intent")
                    Without(h, h.Ledger, "submission_intents", "DELETE FROM submission_intents; DELETE FROM submission_reservations; DELETE FROM episode_proper_claims");
                if (change == "missing-observation") Without(h, h.Ledger, "release_observations", "DELETE FROM release_observations");
                if (change == "missing-receipt") Without(h, h.Ledger, "executions", "DELETE FROM executions");
                if (change == "checkpoint-ahead")
                    Without(h, h.State, "native_event_checkpoint", "UPDATE native_event_checkpoint SET observation_sequence=observation_sequence+5");
                if (change == "missing-reservation")
                    Without(h, h.Ledger, "submission_reservations", "DELETE FROM submission_reservations; DELETE FROM episode_proper_claims");
                if (change == "several-ledgers")
                    Without(h, h.State, "native_event_checkpoint",
                        "INSERT INTO native_event_checkpoint SELECT owner,'LGother',observation_sequence FROM native_event_checkpoint");
                if (change == "missing-disposition")
                    h.Sql(h.State, $"INSERT INTO native_generation_retirement VALUES('GNx','{h.Owner}','RDmissing','2026-01-01T00:00:00Z')");
                if (change == "orphan-marker")
                    h.Sql(h.State, $"INSERT INTO native_series_freeze(owner,series_id,epoch,reason,recorded) VALUES('{h.Owner}','{h.Rows(h.State, "SELECT id FROM native_series LIMIT 1")[0]}',3,'x','2026-01-01T00:00:00Z')");
                if (change == "missing-import")
                    h.Sql(h.Ledger, $"INSERT INTO series_import_audit(request_id,owner,operator,operation,source_kind,requested,run_id,finished,outcome) VALUES('later','{h.Owner}','{h.Owner}','series-import','mounted','2026-01-01T00:00:00Z','IRlater','2026-01-01T00:00:01Z','completed')");
            });

            Assert.Equal((state, false), (status.State, status.Adoptable));
            Assert.Contains(code, Codes(status));
            GrantInstallation(h);
            var (adopted, error) = await Adopt(h, status);
            Assert.Equal((HttpStatusCode.Conflict, "pairing-contradiction-unresolved"), (adopted, error));
            await SubmissionsRefused(h, state);
            // Nothing was removed to make the stores agree.
            Assert.Empty(PairingRows(h));
        }

        [Fact]
        public async Task SharedImportAndReceiptsDoNotMakeAMissingLaterSubmissionHarmless()
        {
            await using var h = await Used();
            var earlier = Snapshot(h, h.Ledger);
            await h.Run([Second]);
            AuditImports(h);

            // The older ledger shares the import, the receipt and the first submission.
            var status = await Reopened(h, () => { File.Copy(earlier, h.Ledger, true); Unpair(h); });

            Assert.Equal(("pairing-evidence-inconsistent", false), (status.State, status.Adoptable));
            Assert.Contains("handoff-without-intent", Codes(status));
            Assert.Contains("receipt-unknown-to-ledger", Codes(status));
        }

        [Theory]
        [InlineData("unprojected-handoff", "handoff-not-projected")]
        [InlineData("unaudited-import", "import-run-without-audit")]
        [InlineData("nothing-shared", "no-submission-evidence-shared")]
        public async Task InsufficientEvidenceWaitsForAnInstallationOperator(string change, string code)
        {
            await using var h = await Used();
            var status = await Reopened(h, () =>
            {
                Unpair(h);
                if (change is "unprojected-handoff" or "nothing-shared")
                    Without(h, h.State, "native_release_event", "DELETE FROM native_release_event; DELETE FROM native_event_checkpoint");
                if (change == "nothing-shared") h.Sql(h.State, "DELETE FROM native_seen; DELETE FROM native_failures");
                if (change == "unaudited-import") h.Sql(h.Ledger, "DELETE FROM series_import_audit");
            });

            Assert.Equal(("pairing-association-unestablished", true), (status.State, status.Adoptable));
            Assert.Contains(code, Codes(status));
            await SubmissionsRefused(h, "pairing-association-unestablished");
            // Diagnostics stay readable while nothing may be submitted.
            Assert.True((await h.Client.GetAsync("/api/management/recovery/conflicts")).IsSuccessStatusCode);

            // Managing authority is not managing the installation.
            Assert.Equal(HttpStatusCode.Forbidden, (await Adopt(h, status)).Status);
            GrantInstallation(h);
            var shown = await h.Client.GetFromJsonAsync<JsonElement>("/api/management/pairing");
            Assert.Equal(status.Report!.Revision, shown.GetProperty("status").GetProperty("report").GetProperty("revision").GetString());
            Assert.Contains("does not show that nothing was lost", shown.ToString());

            Assert.Equal("pairing-acknowledgement-required", (await Adopt(h, status, acknowledged: false)).Error);
            Assert.Equal("pairing-evidence-stale", (await Adopt(h, status, revision: new string('0', 64))).Error);
            Assert.Equal("pairing-store-identity-differs", (await Adopt(h, status, ledger: "LGother")).Error);

            var request = Guid.NewGuid().ToString();
            Assert.Equal(HttpStatusCode.OK, (await Adopt(h, status, request)).Status);
            Assert.Equal("paired", Pairing(h).Inspect().State);
            // The same request again answers the same; the id cannot stand for another one.
            Assert.Equal(HttpStatusCode.OK, (await Adopt(h, status, request)).Status);
            Assert.Equal("pairing-request-reused", (await Adopt(h, status, request, statement: "Something else entirely.")).Error);
            var audit = Pairing(h).History().Last();
            Assert.Equal((h.Owner, status.Report.Revision), (audit.Operator, audit.Revision));
            Assert.Throws<SqliteException>(() => h.Sql(h.Ledger, "DELETE FROM pairing_adoptions"));
        }

        [Fact]
        public async Task AnAdoptedPairingInterruptedHalfwayIsCompleted()
        {
            await using var h = await Used();
            var status = await Reopened(h, () => { Unpair(h); h.Sql(h.Ledger, "DELETE FROM series_import_audit"); });
            GrantInstallation(h);
            Pairing(h).Observe = at => { if (at == "pairing-begun") throw new IOException("stopped"); };

            await Adopt(h, status);
            Pairing(h).Observe = null;
            Assert.Equal("pairing-incomplete", Pairing(h).Inspect().State);

            Assert.Equal("paired", Pairing(h).Verify().State);
            Assert.Equal(2, Pairing(h).History().Count);
        }

        [Theory]
        [InlineData("checkpoint-pending-written")]
        [InlineData("checkpoint-state-written")]
        public async Task ACheckpointInterruptedBetweenTheStoresSendsNothingAndHeals(string stage)
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            await h.Run([A]);
            var adds = h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal));
            Pairing(h).Observe = at => { if (at == stage) throw new IOException("stopped"); };

            h.Feed.Titles = [Second];
            using var confirm = await ConfirmPlan(h, await PlanOnly(h, Second));
            Pairing(h).Observe = null;
            await h.Restart();

            Assert.Equal(adds, h.Daemon.Calls.Count(c => c.StartsWith("add:", StringComparison.Ordinal)));
            Assert.Equal("paired", Pairing(h).Inspect().State);
        }

        [Theory]
        // Whichever store goes back to before the advance of a later submission is told apart.
        [InlineData("state", "state-older-than-ledger")]
        [InlineData("ledger", "ledger-older-than-state")]
        public async Task ACopyTakenInTheMiddleOfAnAdvanceIsRefusedOnceAnotherSubmissionFollowed(string restored, string expected)
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            string? copy = null;
            Pairing(h).Observe = at =>
            {
                if (at == "checkpoint-pending-written" && copy is null) copy = Snapshot(h, restored == "state" ? h.State : h.Ledger);
            };
            await h.Run([A]);
            Pairing(h).Observe = null;
            await h.Run([Second]);

            var status = await Restored(h, () => File.Copy(copy!, restored == "state" ? h.State : h.Ledger, true));

            Assert.Equal(expected, status.State);
        }

        [Fact]
        public async Task ALedgerCopiedInTheMiddleOfAnAdvanceAlreadyHoldsThatSubmission()
        {
            await using var h = await Harness.Start(releases: [(B, false)]);
            string? copy = null;
            Pairing(h).Observe = at => { if (at == "checkpoint-pending-written") copy ??= Snapshot(h, h.Ledger); };
            await h.Run([A]);

            var status = await Restored(h, () => File.Copy(copy!, h.Ledger, true));

            // Accepted, because what the state store counted is what the copy had announced. The
            // copy already says the add may have happened, so its reservation is kept.
            Assert.Equal("paired", status.State);
            Assert.Equal(["uncertain"], h.Rows(h.Ledger, "SELECT state FROM submission_intents"));
            Assert.Single(IntentRows(h));
            Assert.NotEmpty(h.Rows(h.Ledger, "SELECT identity FROM submission_reservations"));
        }
    }
}
