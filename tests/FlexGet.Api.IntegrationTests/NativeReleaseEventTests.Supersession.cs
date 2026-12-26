using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Superseding "did not happen" once more is known (architecture §38.5).</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private const string SecondProper = "Show.S01E01.PROPER.REPACK.720p.HDTV.x264-AAA";
        private const string OtherProper = "Show.S01E01.PROPER.720p.HDTV.x264-BBB";

        private static string[] Held(Harness h) => h.Rows(h.Ledger,
            "SELECT 'reservation',identity,execution_id FROM submission_reservations UNION ALL " +
            "SELECT 'claim',identity,execution_id FROM episode_proper_claims ORDER BY 1,2,3");

        /// <summary>The identities a submission holds, whether by reservation or claim.</summary>
        private static string[] IdentitiesOf(Harness h, string execution) => h.Rows(h.Ledger,
            $"SELECT identity FROM submission_reservations WHERE execution_id='{execution}' UNION " +
            $"SELECT identity FROM episode_proper_claims WHERE execution_id='{execution}' ORDER BY 1");

        private static string Execution(JsonElement record) => record.GetProperty("id").GetString()!;

        private static async Task<JsonElement> Concluded(Harness h) => (await Conflicts(h)).Single(c =>
            c.GetProperty("type").GetString() == "uncertain-submission" && c.GetProperty("resolved").GetBoolean());

        private static async Task<(string Execution, string Disposition, string[] Identities)> ReleasedUncertain(Harness h, string title)
        {
            var execution = Execution(await h.Run([title], "response-lost"));
            h.Daemon.Torrents.Remove(TorrentMetainfo.Magnet(Magnet(title)).Hash);
            Grant(h);
            var identities = IdentitiesOf(h, execution);
            var conflict = (await Conflicts(h)).Single(c => c.GetProperty("type").GetString() == "uncertain-submission"
                && c.GetProperty("key").GetString()!.Contains(execution));
            var (status, body) = await Send(h, Request(conflict, "not-happened"));
            Assert.True(status == HttpStatusCode.OK, body.ToString());
            Assert.Empty(IdentitiesOf(h, execution));
            return (execution, body.GetProperty("id").GetString()!, identities);
        }

        [Theory]
        // Confirmed original first, or none; the released title; what is submitted in between.
        [InlineData(false, A, null, "ok", false)]
        [InlineData(true, Proper, null, "ok", false)]
        [InlineData(false, A, A, "add-refused", false)]
        [InlineData(false, A, A, "ok", true)]
        [InlineData(false, A, A, "response-lost", true)]
        [InlineData(false, A, HigherQuality, "ok", true)]
        [InlineData(true, Proper, SecondProper, "ok", true)]
        [InlineData(true, SecondProper, Proper, "ok", true)]
        [InlineData(true, Proper, OtherProper, "ok", true)]
        public async Task TheNewFactIsRecordedAndAContradictionKeepsTheSeriesBlocked(bool original, string released,
            string? between, string mode, bool contradiction)
        {
            await using var h = await Harness.Start();
            var first = original ? Execution(await h.Run([A])) : null;
            var kept = first is null ? [] : IdentitiesOf(h, first);
            var (execution, disposition, identities) = await ReleasedUncertain(h, released);
            if (between is not null) await h.Run([between], mode);
            var others = Held(h);
            var adds = Adds(h);
            var intents = h.Rows(h.Ledger, "SELECT * FROM submission_intents ORDER BY sequence");

            var conflict = await Concluded(h);
            var options = conflict.GetProperty("options")[0].GetProperty("consequences").EnumerateArray().Select(c => c.GetString()).ToArray();
            Assert.Equal(contradiction, options.Contains("records-a-contradiction-with-later-submissions"));
            var (status, body) = await Send(h, Request(conflict, "happened", supersedes: disposition));

            Assert.True(status == HttpStatusCode.OK, body.ToString());
            // Everything the submission had is protected again, and nobody lost anything.
            Assert.Equal(identities, IdentitiesOf(h, execution));
            Assert.Subset(Held(h).ToHashSet(), others.ToHashSet());
            if (first is not null) Assert.Equal(kept, IdentitiesOf(h, first));
            Assert.Equal(intents, h.Rows(h.Ledger, "SELECT * FROM submission_intents ORDER BY sequence"));
            Assert.Equal(2, h.Rows(h.Ledger, "SELECT id FROM recovery_dispositions").Length);
            Assert.Equal(adds, Adds(h));
            // The earlier events stay and are not a contradiction by themselves.
            Assert.DoesNotContain("intent-event-conflict", h.Refusals());
            Assert.Equal(contradiction, h.Refusals().Contains("recovery-contradiction"));
            var conflicts = await Conflicts(h);
            Assert.Equal(contradiction, conflicts.Any(c => c.GetProperty("type").GetString() == "recovery-contradiction"));
            if (contradiction)
            {
                var found = conflicts.Single(c => c.GetProperty("type").GetString() == "recovery-contradiction");
                Assert.Empty(Options(found));
                Assert.Equal("no-safe-recovery-the-order-of-these-submissions-is-unknown", found.GetProperty("procedure").GetString());
            }
            // A released title is not submitted again, whatever happened in between.
            Assert.DoesNotContain("submitted", Statuses(await h.Run([released])).Select(s => s.Item1));
        }

        [Fact]
        public async Task AnOpenSubmissionInBetweenIsAContradictionUntilItIsKnownNotToHaveBeenSent()
        {
            await using var h = await Harness.Start();
            var (_, disposition, identities) = await ReleasedUncertain(h, A);
            var endpoint = h.Rows(h.Ledger, "SELECT endpoint FROM submission_intents").Single();
            Assert.True(h.History.Reserve(identities, "later", "E1", new string('c', 40), endpoint,
                new(h.Owner, "task", new("Show", "Show", "S01E01", "720p hdtv h264", 0, Sha(B)))));

            await Send(h, Request(await Concluded(h), "happened", supersedes: disposition));

            Assert.Contains("recovery-contradiction", h.Refusals());
            // Nothing of the open submission was replaced.
            Assert.Equal(identities, IdentitiesOf(h, "later"));
            h.History.SaveOutcome(h.Owner, new ExecutionRecord("later", "Fixture", "src", "execute", "completed",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []), "E1", IntentOutcome.NotSubmitted, identities);
            // It was never sent: there is nothing to order, and the protection stays.
            Assert.DoesNotContain("recovery-contradiction", h.Refusals());
            Assert.DoesNotContain(await Conflicts(h), c => c.GetProperty("type").GetString() == "recovery-contradiction");
            Assert.True(identities.All(h.History.HasIdentity));
        }

        [Fact]
        public async Task ATorrentAnotherSubmissionTookIsNotTakenFromIt()
        {
            await using var h = await Harness.Start();
            var (execution, disposition, identities) = await ReleasedUncertain(h, A);
            var row = h.Rows(h.Ledger, "SELECT endpoint,hash FROM submission_intents").Single().Split('|');
            var hash = h.History.Identity(row[0] + ":hash:" + row[1]);
            Assert.Contains(hash, identities);
            Assert.True(h.History.Reserve([hash], "manual", "E1", row[1], row[0], new(h.Owner, "manual", new())));

            await Send(h, Request(await Concluded(h), "happened", supersedes: disposition));

            Assert.Equal([hash + "|manual"], h.Rows(h.Ledger, $"SELECT identity,execution_id FROM submission_reservations WHERE identity='{hash}'"));
            Assert.Equal(identities, IdentitiesOf(h, execution));
            Assert.Contains("recovery-contradiction", h.Refusals());
        }

        [Fact]
        public async Task ASupersessionBindsToItsReviewAndIsMadeOnce()
        {
            await using var h = await Harness.Start();
            var (_, disposition, _) = await ReleasedUncertain(h, A);
            var reviewed = await Concluded(h);
            await h.Run([A]);
            // What was submitted since changes the evidence.
            Assert.Equal("recovery-evidence-stale", await Refused(h, Request(reviewed, "happened", supersedes: disposition)));
            var current = await Concluded(h);
            Assert.Equal("recovery-superseded-not-current", await Refused(h, Request(current, "happened", supersedes: "RD-other")));
            var request = Guid.NewGuid().ToString("N");

            var both = await Task.WhenAll(
                Send(h, Request(current, "happened", request, supersedes: disposition)),
                Send(h, Request(current, "happened", supersedes: disposition)));
            Assert.Single(both, r => r.Status == HttpStatusCode.OK);
            Assert.Equal(2, h.Rows(h.Ledger, "SELECT id FROM recovery_dispositions").Length);
            var held = Held(h);
            var made = h.Rows(h.Ledger, "SELECT request_id FROM recovery_dispositions ORDER BY sequence DESC LIMIT 1").Single();

            // The same request again answers what it answered, and adds nothing.
            var (status, _) = await Send(h, Request(current, "happened", made, supersedes: disposition));
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(held, Held(h));
            Assert.Equal(2, h.Rows(h.Ledger, "SELECT id FROM recovery_dispositions").Length);
        }

        [Fact]
        public async Task AContradictionSurvivesARestartAndAnInterruptedProjection()
        {
            await using var h = await Harness.Start();
            var (_, disposition, _) = await ReleasedUncertain(h, A);
            await h.Run([A]);
            var conflict = await Concluded(h);
            h.Events.Observe = (_, _) => throw new IOException("stopped");

            var (_, body) = await Send(h, Request(conflict, "happened", supersedes: disposition));
            Assert.Equal("pending-projection", body.GetProperty("state").GetString());
            await h.Restart();
            Grant(h);

            Assert.Contains("recovery-contradiction", h.Refusals());
            using var applied = await h.Client.PostAsJsonAsync($"/api/management/recovery/dispositions/{body.GetProperty("id").GetString()}/apply", new { });
            Assert.Equal("complete", (await applied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
            var events = h.Stored();
            h.Events.Replay(h.Owner);
            Assert.Equal(events, h.Stored());
        }
    }
}
