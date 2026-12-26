using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>
    /// Whether the stored history of a series and the source of its last import are the same
    /// continuing history. <see cref="Unknown"/> is a series without any record of it.
    /// </summary>
    internal enum NativeSourceContinuity { Unknown, Established, Unestablished, Conflicted }

    /// <summary>One source database whose release ids are comparable.</summary>
    /// <param name="Basis">
    /// <c>initial</c>, or how history stored without title evidence was adopted:
    /// <c>adopted-same-source</c> when the file was the one its order came from,
    /// <c>adopted-changed-source</c> when a title may have been taken from another file, where
    /// only ids, episodes, qualities and proper counts could be compared. The latter never
    /// yields evidence.
    /// </param>
    /// <param name="Contradiction">Why the ids are no longer known to be comparable, or null.</param>
    internal sealed record NativeSourceGeneration(string Id, string Basis, string? Contradiction);

    /// <summary>One stored occurrence of any series of an owner, with its title digest when known.</summary>
    internal sealed record NativeStoredRelease(string SeriesId, long SourceReleaseId, string Identifier, string Quality,
        int ProperCount, string? TitleDigest);

    /// <summary>What an import established about one series, stored with its occurrences.</summary>
    /// <param name="Releases">The occurrences of the series in the source or retained.</param>
    /// <param name="Titled">Those of them whose title digest is known.</param>
    /// <param name="Digest">The series evidence digest, only when nothing about it is unknown.</param>
    internal sealed record NativeSeriesSourceInput(string GenerationId, NativeSourceContinuity Continuity, string? Reason,
        int Releases, int Titled, string? Digest, int DigestFormat);

    /// <summary>The stored continuity of one series, whether or not it is still current.</summary>
    internal sealed record NativeSeriesSource(string GenerationId, string ImportRun, NativeSourceContinuity Continuity,
        string? Reason, int Releases, int Titled, string? Digest, int? DigestFormat);

    /// <summary>
    /// The source identity of the history of one series. It says nothing about whether native
    /// history may decide anything; nothing may.
    /// </summary>
    /// <param name="Refusal">Why there is no evidence, or null when there is.</param>
    /// <param name="Digest">Null whenever <paramref name="Refusal"/> is not.</param>
    /// <param name="Continuity">
    /// That of the current record, or a recorded conflict. A record that is no longer current
    /// says <see cref="NativeSourceContinuity.Unknown"/>.
    /// </param>
    /// <param name="ContinuityReason">The code recorded with the continuity, or the contradiction of the generation.</param>
    /// <param name="SourceFingerprint">The file of the import that made the record.</param>
    /// <param name="TitlesComplete">Whether a current record knows the title of every release.</param>
    internal sealed record NativeSourceEvidence(string? Refusal, string? Digest, int? DigestFormat,
        NativeSourceContinuity Continuity, string? ContinuityReason, string? GenerationId, string? GenerationBasis,
        string? SourceFingerprint, int Releases, int TitledReleases, bool TitlesComplete)
    {
        internal bool Available => Refusal is null;
    }

    public sealed partial class NativeStateStore
    {
        private const int MaximumSourceReleases = 500_000;
        /// <summary>No stored release of the series was left in the source.</summary>
        internal const string NoSurvivingRelease = "no-surviving-occurrence";
        /// <summary>
        /// A stored release of the series was not in the source, so the evidence of the
        /// source is not the whole stored history.
        /// </summary>
        internal const string RetainedOccurrence = "retained-occurrence-not-in-source";

        /// <summary>
        /// The generation of the source of an owner, created by the first running import that
        /// asks. There is one per owner: this milestone never replaces it. Its basis changes
        /// only one way, see <see cref="WeakenAdoption"/>.
        /// </summary>
        internal NativeSourceGeneration BeginSourceGeneration(string owner, string runId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            var run = RequireRunningImportRun(db, transaction, owner, runId);
            if (ReadGeneration(db, transaction, owner) is { } existing)
            {
                if (existing.Basis == "adopted-same-source"
                    && WeakenAdoption(db, transaction, owner, existing.Id, run.SourceFingerprint))
                    existing = existing with { Basis = "adopted-changed-source" };
                transaction.Commit();
                return existing;
            }
            // History that is already ordered was stored without title evidence.
            string basis;
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT COUNT(*), COALESCE(SUM(r.source_fingerprint IS @fingerprint), 0) FROM native_history_ordering o
                    LEFT JOIN native_import_runs r ON r.owner=o.owner AND r.id=o.import_run
                    WHERE o.owner=@owner
                    """;
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@fingerprint", (object?)run.SourceFingerprint ?? DBNull.Value);
                using var row = command.ExecuteReader();
                row.Read();
                basis = row.GetInt64(0) == 0 ? "initial"
                    : run.SourceFingerprint is not null && row.GetInt64(0) == row.GetInt64(1) ? "adopted-same-source"
                    : "adopted-changed-source";
            }
            var id = OpaqueId("SG", owner + "\0" + runId);
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO native_source_generation(id,owner,basis,first_run,contradiction,contradiction_run,recorded)
                    VALUES(@id,@owner,@basis,@run,NULL,NULL,@recorded)
                    """;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@owner", owner);
                insert.Parameters.AddWithValue("@basis", basis);
                insert.Parameters.AddWithValue("@run", runId);
                insert.Parameters.AddWithValue("@recorded", Stamp(timeProvider.GetUtcNow()));
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
            return new(id, basis, null);
        }

        /// <summary>
        /// The generation is stored before any title, so an adoption of the same file can stop
        /// early. When another file is imported while an occurrence older than the generation
        /// still has no title, its title can no longer come from the adopted file.
        /// </summary>
        private static bool WeakenAdoption(SqliteConnection db, SqliteTransaction transaction, string owner,
            string generationId, string? fingerprint)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE native_source_generation SET basis='adopted-changed-source'
                WHERE owner=@owner AND id=@id
                  AND @fingerprint IS NOT (SELECT source_fingerprint FROM native_import_runs
                        WHERE owner=@owner AND id=native_source_generation.first_run)
                  AND EXISTS(SELECT 1 FROM native_release_occurrence o
                        LEFT JOIN native_import_runs r ON r.owner=o.owner AND r.id=o.import_run
                        LEFT JOIN native_release_title t ON t.owner=o.owner AND t.series_id=o.series_id
                            AND t.source_release_id=o.source_release_id
                        WHERE o.owner=@owner AND t.source_release_id IS NULL
                          AND COALESCE(r.rowid, 0) < (SELECT rowid FROM native_import_runs
                                WHERE owner=@owner AND id=native_source_generation.first_run))
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", generationId);
            command.Parameters.AddWithValue("@fingerprint", (object?)fingerprint ?? DBNull.Value);
            return command.ExecuteNonQuery() > 0;
        }

        /// <summary>The generation of an owner, or null when no import has established one.</summary>
        internal NativeSourceGeneration? SourceGeneration(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            return ReadGeneration(db, null, owner);
        }

        private static NativeSourceGeneration? ReadGeneration(SqliteConnection db, SqliteTransaction? transaction, string owner)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT id,basis,contradiction FROM native_source_generation WHERE owner=@owner " +
                "AND id NOT IN (SELECT generation_id FROM native_generation_retirement WHERE owner=@owner) ORDER BY rowid DESC LIMIT 1";
            command.Parameters.AddWithValue("@owner", owner);
            using var row = command.ExecuteReader();
            return row.Read() ? new(row.GetString(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2)) : null;
        }

        /// <summary>A running import found that the release ids of its source cannot be compared.</summary>
        internal void ContradictSourceGeneration(string owner, string runId, string code, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            var generation = ReadGeneration(db, transaction, owner)
                ?? throw new NativeSeriesConflictException("The owner has no source generation.");
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE native_source_generation SET contradiction=@code, contradiction_run=@run WHERE owner=@owner AND id=@id";
            command.Parameters.AddWithValue("@code", code);
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@id", generation.Id);
            command.ExecuteNonQuery();
            transaction.Commit();
        }

        /// <summary>
        /// Withdraws a contradiction an earlier run recorded, on behalf of a completed run. A
        /// later contradiction stays. The store cannot see the source: the caller must have
        /// observed every stored occurrence again, as stored, and found no contradiction.
        /// </summary>
        internal void ClearSourceContradiction(string owner, string runId)
        {
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE native_source_generation SET contradiction=NULL, contradiction_run=NULL
                WHERE owner=@owner
                  AND (SELECT rowid FROM native_import_runs WHERE owner=@owner AND id=contradiction_run)
                    < (SELECT rowid FROM native_import_runs WHERE owner=@owner AND id=@run AND status='completed')
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@run", runId);
            command.ExecuteNonQuery();
        }

        /// <summary>Every stored occurrence of an owner. More than the bound fails.</summary>
        internal IReadOnlyList<NativeStoredRelease> SourceReleases(string owner, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT o.series_id,o.source_release_id,o.identifier,o.quality,o.proper_count,t.title_digest
                FROM native_release_occurrence o
                LEFT JOIN native_release_title t ON t.owner=o.owner AND t.series_id=o.series_id AND t.source_release_id=o.source_release_id
                WHERE o.owner=@owner LIMIT @limit
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@limit", MaximumSourceReleases + 1);
            using var row = command.ExecuteReader();
            var result = new List<NativeStoredRelease>();
            while (row.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (result.Count >= MaximumSourceReleases)
                    throw new NativeHistoryOverflowException($"More than {MaximumSourceReleases} release occurrences are stored.");
                result.Add(new(row.GetString(0), row.GetInt64(1), row.GetString(2), row.GetString(3), row.GetInt32(4),
                    row.IsDBNull(5) ? null : row.GetString(5)));
            }
            return result;
        }

        /// <summary>The known title digests of one series, by source release id.</summary>
        internal IReadOnlyDictionary<long, string> ReleaseTitleDigests(string owner, string seriesId,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT source_release_id,title_digest FROM native_release_title WHERE owner=@owner AND series_id=@series";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            using var row = command.ExecuteReader();
            var result = new Dictionary<long, string>();
            while (row.Read()) result.Add(row.GetInt64(0), row.GetString(1));
            return result;
        }

        /// <summary>The stored continuity record of one series, as it is.</summary>
        internal NativeSeriesSource? SeriesSource(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            return ReadSeriesSource(db, null, owner, seriesId);
        }

        private static NativeSeriesSource? ReadSeriesSource(SqliteConnection db, SqliteTransaction? transaction, string owner, string seriesId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT generation_id,import_run,continuity,reason,releases,titled,digest,digest_format FROM native_series_source
                WHERE owner=@owner AND series_id=@series
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            using var row = command.ExecuteReader();
            if (!row.Read()) return null;
            return new(row.GetString(0), row.GetString(1), ContinuityValue(row.GetString(2)), row.IsDBNull(3) ? null : row.GetString(3),
                row.GetInt32(4), row.GetInt32(5), row.IsDBNull(6) ? null : row.GetString(6), row.IsDBNull(7) ? null : row.GetInt32(7));
        }

        /// <summary>
        /// Records that the source of a running import contradicts the stored history of a
        /// series it holds. A series the run does not hold is left alone, and so is one that
        /// is already not shown to continue, which a later agreement must not erase.
        /// </summary>
        internal void RecordSourceConflict(string owner, string runId, string seriesId, string reason,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: false);
            RequireRunningImportRun(db, transaction, owner, runId);
            if (IsAuthority(db, transaction, owner, runId, seriesId) && ReadGeneration(db, transaction, owner) is { } generation
                && ReadSeriesSource(db, transaction, owner, seriesId)?.Reason != NoSurvivingRelease)
                WriteSeriesSource(db, transaction, owner, runId, seriesId,
                    new(generation.Id, NativeSourceContinuity.Conflicted, reason, 0, 0, null, 0), timeProvider.GetUtcNow());
            transaction.Commit();
        }

        private static void WriteSeriesSource(SqliteConnection db, SqliteTransaction transaction, string owner, string runId,
            string seriesId, NativeSeriesSourceInput source, DateTimeOffset now)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO native_series_source(owner,series_id,generation_id,import_run,continuity,reason,releases,titled,digest,digest_format,recorded)
                VALUES(@owner,@series,@generation,@run,@continuity,@reason,@releases,@titled,@digest,@format,@recorded)
                ON CONFLICT(owner,series_id) DO UPDATE SET generation_id=excluded.generation_id, import_run=excluded.import_run,
                    continuity=excluded.continuity, reason=excluded.reason, releases=excluded.releases, titled=excluded.titled,
                    digest=excluded.digest, digest_format=excluded.digest_format, recorded=excluded.recorded
                """;
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.Parameters.AddWithValue("@generation", source.GenerationId);
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@continuity", ContinuityText(source.Continuity));
            command.Parameters.AddWithValue("@reason", (object?)source.Reason ?? DBNull.Value);
            command.Parameters.AddWithValue("@releases", source.Releases);
            command.Parameters.AddWithValue("@titled", source.Titled);
            command.Parameters.AddWithValue("@digest", (object?)source.Digest ?? DBNull.Value);
            command.Parameters.AddWithValue("@format", source.Digest is null ? DBNull.Value : source.DigestFormat);
            command.Parameters.AddWithValue("@recorded", Stamp(now));
            command.ExecuteNonQuery();
        }

        /// <summary>
        /// The identity or season evidence of a series was changed outside an import, so what
        /// was recorded about its source no longer describes it. Continuity is kept.
        /// </summary>
        private void StaleSourceEvidence(SqliteConnection db, SqliteTransaction transaction, string owner, string seriesId)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE native_series_source SET import_run='', digest=NULL, digest_format=NULL WHERE owner=@owner AND series_id=@series";
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@series", seriesId);
            command.ExecuteNonQuery();
            using var invalidate = db.CreateCommand(); invalidate.Transaction = transaction;
            invalidate.CommandText = "INSERT OR IGNORE INTO native_baseline_invalidation SELECT owner,series_id,'identity-or-source-review-required',@now FROM native_historical_baseline WHERE owner=@owner AND series_id=@series";
            invalidate.Parameters.AddWithValue("@owner", owner); invalidate.Parameters.AddWithValue("@series", seriesId);
            invalidate.Parameters.AddWithValue("@now", Stamp(timeProvider.GetUtcNow())); invalidate.ExecuteNonQuery();
        }

        /// <summary>
        /// The source evidence of one series, read in one transaction and never written. It is
        /// available only when the history is ordered, the record was made by the run that
        /// holds the verification authority, the generation is neither contradicted nor adopted
        /// from a changed source, continuity is established, every title is known and every
        /// stored occurrence was in the source. Reading the ordered history needs none of
        /// this: <see cref="OrderedHistory"/> is unchanged.
        /// </summary>
        internal NativeSourceEvidence SourceEvidence(string owner, string seriesId, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireOwner(owner);
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: true);
            var ordering = ReadOrdered(db, transaction, owner, seriesId, cancellation).Status;
            return ReadSourceEvidence(db, transaction, owner, seriesId, ordering);
        }

        private static NativeSourceEvidence ReadSourceEvidence(SqliteConnection db, SqliteTransaction transaction,
            string owner, string seriesId, NativeOrderingStatus ordering)
        {
            var source = ReadSeriesSource(db, transaction, owner, seriesId);
            var generation = ReadGeneration(db, transaction, owner);
            string? authority, fingerprint = null;
            using (var command = db.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT run_id FROM native_series_authority WHERE owner=@owner AND series_id=@series";
                command.Parameters.AddWithValue("@owner", owner);
                command.Parameters.AddWithValue("@series", seriesId);
                authority = command.ExecuteScalar() as string;
                if (source is not null)
                {
                    command.CommandText = "SELECT source_fingerprint FROM native_import_runs WHERE owner=@owner AND id=@run";
                    command.Parameters.AddWithValue("@run", source.ImportRun);
                    fingerprint = command.ExecuteScalar() as string;
                }
            }

            // Made by the run that holds the series, over the history that is read now.
            var current = ordering == NativeOrderingStatus.Ordered && source is not null && source.ImportRun == authority
                && source.GenerationId == generation?.Id && source.Continuity != NativeSourceContinuity.Conflicted;
            var reported = current || source?.Continuity == NativeSourceContinuity.Conflicted ? source : null;
            var refusal = ordering switch
            {
                NativeOrderingStatus.SeriesUnknown => "series-unknown",
                NativeOrderingStatus.HistoryNotComplete => "history-not-complete",
                not NativeOrderingStatus.Ordered => "ordering-unavailable",
                _ when source is null || generation is null => "source-evidence-unknown",
                _ when source.ImportRun != authority || source.GenerationId != generation.Id => "source-evidence-stale",
                _ when generation.Contradiction is not null => "source-generation-contradicted",
                _ when generation.Basis == "adopted-changed-source" => "source-adoption-unverified",
                _ when source.Continuity == NativeSourceContinuity.Conflicted => "source-continuity-conflicted",
                _ when source.Continuity != NativeSourceContinuity.Established => "source-continuity-unestablished",
                _ when source.Titled != source.Releases => "release-title-unknown",
                _ when source.Reason == RetainedOccurrence => RetainedOccurrence,
                _ when source.Digest is null => "series-digest-unavailable",
                _ => null
            };
            return new(refusal, refusal is null ? source!.Digest : null, refusal is null ? source!.DigestFormat : null,
                reported?.Continuity ?? NativeSourceContinuity.Unknown, reported?.Reason ?? generation?.Contradiction,
                source?.GenerationId, source is null ? null : generation?.Basis, fingerprint,
                current ? source!.Releases : 0, current ? source!.Titled : 0, current && source!.Titled == source.Releases);
        }

        private static string ContinuityText(NativeSourceContinuity continuity) => continuity switch
        {
            NativeSourceContinuity.Established => "established",
            NativeSourceContinuity.Unestablished => "unestablished",
            NativeSourceContinuity.Conflicted => "conflicted",
            _ => throw new ArgumentOutOfRangeException(nameof(continuity))
        };

        private static NativeSourceContinuity ContinuityValue(string value) => value switch
        {
            "established" => NativeSourceContinuity.Established,
            "unestablished" => NativeSourceContinuity.Unestablished,
            "conflicted" => NativeSourceContinuity.Conflicted,
            _ => throw new InvalidDataException("Unsupported source continuity.")
        };
    }
}
