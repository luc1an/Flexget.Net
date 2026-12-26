using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    public sealed partial class NativeStateStore
    {
        /// <summary>
        /// The revision of the decision relevant native state of one owner.
        /// <para>
        /// The revision is <b>owner scoped</b>. Every owner has its own monotonic counter, so a
        /// change made by one owner never invalidates the evidence snapshot of another owner.
        /// The counter starts at zero for an owner that has never changed anything.
        /// </para>
        /// <para>
        /// The revision covers exactly the tables the decision engine reads: the remembered
        /// submissions and failures, the series identity, the episode and season history and
        /// the history completeness of a series. Import bookkeeping and the metadata and
        /// artwork tables are deliberately excluded: they are not decision relevant and must
        /// not invalidate an evidence snapshot.
        /// </para>
        /// </summary>
        internal long ReadEvidenceRevision(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            using var db = Open();
            return ReadRevision(db, null, owner);
        }

        /// <summary>
        /// A consistent snapshot of the decision relevant state of one owner together with the
        /// revision it was read at. The snapshot and the revision are read in one transaction,
        /// so they always describe the same moment.
        /// </summary>
        internal NativeEvidenceSnapshot ReadEvidence(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            var revision = ReadRevision(db, transaction, owner);
            var state = ReadCore(db, transaction, owner);
            transaction.Commit();
            return new(revision, state);
        }

        /// <summary>
        /// Whether the decision relevant state of one owner still is at the given revision.
        /// A later operation can use this to detect that the evidence changed since a plan was
        /// made, before it submits anything.
        /// </summary>
        internal bool EvidenceUnchanged(string owner, long revision, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            return ReadEvidenceRevision(owner, cancellation) == revision;
        }

        private static long ReadRevision(SqliteConnection db, SqliteTransaction? transaction, string owner)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT revision FROM native_evidence_revision WHERE owner=@owner";
            command.Parameters.AddWithValue("@owner", owner);
            var value = command.ExecuteScalar();
            return value is null ? 0L : Convert.ToInt64(value);
        }

        /// <summary>
        /// Advances the evidence revision of one owner. The call must be made inside the
        /// transaction of the mutation it belongs to, so the revision and the state can never
        /// disagree.
        /// </summary>
        private static void AdvanceRevision(SqliteConnection db, SqliteTransaction transaction, string owner, DateTimeOffset now)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO native_evidence_revision(owner,revision,updated) VALUES(@owner,1,@updated)
                ON CONFLICT(owner) DO UPDATE SET revision=revision+1, updated=@updated
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@updated", Stamp(now));
            command.ExecuteNonQuery();
        }
    }
}
