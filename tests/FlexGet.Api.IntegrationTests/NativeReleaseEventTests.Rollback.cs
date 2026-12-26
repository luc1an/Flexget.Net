using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>What a rollback meets (controlled-execution.md, rolling back).</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static string IntentVersion(Harness h) => h.Rows(h.Ledger, "SELECT version FROM submission_intent_schema").Single();

        [Theory]
        [InlineData("happened")]
        [InlineData("not-happened")]
        public async Task ARecordedConclusionFencesTheLedgerAgainstBuildsThatCannotReadIt(string disposition)
        {
            await using var h = await Uncertain();
            // The version builds without recovery require.
            Assert.Equal("1", IntentVersion(h));

            await Decide(h, "uncertain-submission", disposition);

            Assert.Equal("2", IntentVersion(h));
            await h.Restart();
            Assert.Equal("2", IntentVersion(h));
        }

        [Fact]
        public async Task ConclusionsRecordedBeforeTheFenceAreFencedWhenTheLedgerOpens()
        {
            await using var h = await Uncertain();
            await Decide(h, "uncertain-submission", "not-happened");
            h.Sql(h.Ledger, "UPDATE submission_intent_schema SET version=1");

            await h.Restart();

            Assert.Equal("2", IntentVersion(h));
        }

        [Fact]
        public async Task ALedgerRestoredToBeforeASubmissionNoLongerProtectsIt()
        {
            await using var h = await Uncertain();
            var backup = h.Ledger + ".backup";
            h.Sql(h.Ledger, $"VACUUM INTO '{backup.Replace("'", "''")}'");
            await Decide(h, "uncertain-submission", "not-happened");
            Assert.Equal("submitted", Assert.Single(Statuses(await h.Run([A]))).Item1);
            h.Client.Dispose();
            h.Factory.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm" }) File.Delete(h.Ledger + suffix);
            File.Copy(backup, h.Ledger, overwrite: true);

            await h.Restart();
            Grant(h);

            // The later hand off is gone from the ledger. Native history says the stores
            // disagree, and nothing makes an ordinary run safe: execution has to stay off.
            Assert.Contains("intent-event-conflict", h.Refusals());
            Assert.Equal("1", IntentVersion(h));
            Assert.DoesNotContain(h.History.SubmissionIntents(h.Owner), intent => intent.State == "handed-off");
        }
    }
}
