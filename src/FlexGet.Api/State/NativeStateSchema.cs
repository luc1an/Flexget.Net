using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State
{
    /// <summary>
    /// The schema of the native state store. The version is explicit: it is recorded in
    /// <c>native_schema_meta</c> and never inferred from the presence of a table.
    /// </summary>
    internal static class NativeStateSchema
    {
        /// <summary>The schema version this build writes.</summary>
        internal const int CurrentVersion = 12;

        /// <summary>
        /// The layout that existed before the schema was versioned. A database without a
        /// <c>native_schema_meta</c> table is in this version, whatever tables it happens to
        /// contain.
        /// </summary>
        internal const int Unversioned = 0;

        internal const string MetaTable = "native_schema_meta";

        /// <summary>
        /// Every table this store owns. A database that contains any other table is not an
        /// application state store and is refused before a single statement is executed.
        /// </summary>
        internal static readonly string[] OwnedTables =
        [
            "native_seen", "native_failures", "native_media_metadata",
            "native_submission_artwork", "native_submission_series_artwork",
            MetaTable, "native_series", "native_series_alias", "native_series_task",
            "native_episode_history", "native_season_history",
            "native_import_runs", "native_import_conflicts", "native_import_series",
            "native_series_authority",
            "native_evidence_revision",
            "native_release_occurrence", "native_history_ordering",
            "native_source_generation", "native_release_title", "native_series_source",
            "native_release_event", "native_event_checkpoint",
            "native_generation_retirement", "native_archived_row",
            "native_store_identity", "native_series_freeze", "native_historical_baseline", "native_baseline_invalidation", "native_external_episode_evidence", "native_external_episode_status",
            "native_historical_reconciliation", "native_baseline_supersession", "native_supersession_invalidation", "native_reference_revision",
            "native_shared_history", "native_shared_seen", "native_shared_failure"
        ];

        /// <summary>The version table. Its single row holds the schema version.</summary>
        internal static readonly string[] MetaStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_schema_meta(
                id INTEGER PRIMARY KEY CHECK(id=1),
                version INTEGER NOT NULL,
                applied TEXT NOT NULL)
            """
        ];

        /// <summary>
        /// The series identity, history, import and revision tables. The statements are
        /// idempotent, so a step can be re-applied after an interrupted run.
        /// </summary>
        internal static readonly string[] SeriesAndHistoryStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_series(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                canonical_name TEXT NOT NULL,
                normalized_name TEXT NOT NULL,
                identification TEXT NOT NULL CHECK(identification IN ('auto','ep','date','sequence','id')),
                begin_identifier TEXT,
                lifecycle TEXT NOT NULL CHECK(lifecycle IN ('discovered','identified','tracked','active','retired')),
                history_state TEXT NOT NULL CHECK(history_state IN ('none','pending','complete','incomplete','conflicted','initialized-empty')),
                origin TEXT NOT NULL,
                created TEXT NOT NULL,
                updated TEXT NOT NULL,
                UNIQUE(owner, normalized_name))
            """,
            "CREATE INDEX IF NOT EXISTS native_series_owner ON native_series(owner)",
            """
            CREATE TABLE IF NOT EXISTS native_series_alias(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                alias TEXT NOT NULL,
                normalized TEXT NOT NULL,
                UNIQUE(owner, normalized))
            """,
            "CREATE INDEX IF NOT EXISTS native_series_alias_series ON native_series_alias(owner, series_id)",
            """
            CREATE TABLE IF NOT EXISTS native_series_task(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                task TEXT NOT NULL,
                PRIMARY KEY(owner, series_id, task))
            """,
            "CREATE INDEX IF NOT EXISTS native_series_task_series ON native_series_task(owner, series_id)",
            """
            CREATE TABLE IF NOT EXISTS native_episode_history(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                identifier TEXT NOT NULL,
                quality TEXT NOT NULL,
                proper_count INTEGER NOT NULL CHECK(proper_count BETWEEN 0 AND 100),
                episode_state TEXT NOT NULL CHECK(episode_state IN ('discovered','submitted','downloaded')),
                downloaded INTEGER NOT NULL CHECK(downloaded IN (0,1)),
                origin TEXT NOT NULL,
                provenance TEXT,
                import_run TEXT,
                recorded TEXT NOT NULL,
                UNIQUE(owner, series_id, identifier, quality, proper_count),
                CHECK((episode_state='downloaded') = (downloaded=1)))
            """,
            "CREATE INDEX IF NOT EXISTS native_episode_history_series ON native_episode_history(owner, series_id)",
            """
            CREATE TABLE IF NOT EXISTS native_season_history(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                season INTEGER NOT NULL CHECK(season>=0),
                pack_downloaded INTEGER NOT NULL CHECK(pack_downloaded IN (0,1)),
                origin TEXT NOT NULL,
                import_run TEXT,
                recorded TEXT NOT NULL,
                UNIQUE(owner, series_id, season))
            """,
            "CREATE INDEX IF NOT EXISTS native_season_history_series ON native_season_history(owner, series_id)",
            """
            CREATE TABLE IF NOT EXISTS native_import_runs(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                started TEXT NOT NULL,
                finished TEXT,
                source_fingerprint TEXT,
                status TEXT NOT NULL CHECK(status IN ('running','completed','failed','conflicted')),
                series_read INTEGER NOT NULL DEFAULT 0,
                series_written INTEGER NOT NULL DEFAULT 0,
                episodes_read INTEGER NOT NULL DEFAULT 0,
                episodes_written INTEGER NOT NULL DEFAULT 0,
                conflicts INTEGER NOT NULL DEFAULT 0,
                cursor TEXT,
                report TEXT)
            """,
            "CREATE INDEX IF NOT EXISTS native_import_runs_owner ON native_import_runs(owner, started)",
            """
            CREATE TABLE IF NOT EXISTS native_import_conflicts(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                run_id TEXT NOT NULL,
                series_id TEXT,
                kind TEXT NOT NULL,
                detail TEXT NOT NULL,
                resolved INTEGER NOT NULL DEFAULT 0 CHECK(resolved IN (0,1)),
                recorded TEXT NOT NULL)
            """,
            "CREATE INDEX IF NOT EXISTS native_import_conflicts_run ON native_import_conflicts(owner, run_id)",
            """
            CREATE TABLE IF NOT EXISTS native_evidence_revision(
                owner TEXT PRIMARY KEY,
                revision INTEGER NOT NULL,
                updated TEXT NOT NULL)
            """
        ];

        /// <summary>
        /// The tables that existed before the schema was versioned. Their data is never touched;
        /// the statements are idempotent, so an existing table is left exactly as it is.
        /// </summary>
        internal static readonly string[] OriginalStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_seen(
                owner TEXT NOT NULL, field TEXT NOT NULL, value TEXT NOT NULL,
                task TEXT NOT NULL, added TEXT NOT NULL, updated TEXT NOT NULL,
                receipt_id TEXT NOT NULL, entry_id TEXT NOT NULL, info_hash TEXT,
                PRIMARY KEY(owner, field, value))
            """,
            "CREATE INDEX IF NOT EXISTS native_seen_owner ON native_seen(owner)",
            """
            CREATE TABLE IF NOT EXISTS native_failures(
                owner TEXT NOT NULL, id TEXT NOT NULL, title TEXT NOT NULL, url_hash TEXT NOT NULL,
                count INTEGER NOT NULL, retry_at TEXT, first_failed_at TEXT NOT NULL, last_failed_at TEXT NOT NULL,
                receipt_id TEXT NOT NULL, entry_id TEXT NOT NULL,
                PRIMARY KEY(owner, title, url_hash))
            """,
            """
            CREATE TABLE IF NOT EXISTS native_media_metadata(
                owner TEXT NOT NULL, key TEXT NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('tv','movie')),
                scope TEXT NOT NULL, identity TEXT NOT NULL, name TEXT NOT NULL, year INTEGER,
                tmdb_id INTEGER, selection TEXT NOT NULL DEFAULT 'none' CHECK(selection IN ('none','automatic','manual','cleared')),
                body TEXT, version INTEGER NOT NULL DEFAULT 0, updated TEXT, checked TEXT, status TEXT NOT NULL DEFAULT 'no_match',
                PRIMARY KEY(owner,key), CHECK(tmdb_id IS NULL OR tmdb_id>0))
            """,
            "CREATE INDEX IF NOT EXISTS native_metadata_owner ON native_media_metadata(owner,kind)",
            """
            CREATE TABLE IF NOT EXISTS native_submission_artwork(
                owner TEXT NOT NULL, execution_id TEXT NOT NULL, entry_id TEXT NOT NULL, metadata_key TEXT NOT NULL,
                PRIMARY KEY(owner,execution_id,entry_id),
                FOREIGN KEY(owner,metadata_key) REFERENCES native_media_metadata(owner,key))
            """,
            """
            CREATE TABLE IF NOT EXISTS native_submission_series_artwork(
                owner TEXT NOT NULL, identity TEXT NOT NULL, metadata_key TEXT NOT NULL,
                PRIMARY KEY(owner,identity),
                FOREIGN KEY(owner,metadata_key) REFERENCES native_media_metadata(owner,key))
            """
        ];

        /// <summary>
        /// The association between an import run and the series it covered. Without it a
        /// successful run cannot be tied to the series it actually verified.
        /// </summary>
        internal static readonly string[] ImportSeriesStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_import_series(
                owner TEXT NOT NULL,
                run_id TEXT NOT NULL,
                series_id TEXT NOT NULL,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, run_id, series_id))
            """,
            "CREATE INDEX IF NOT EXISTS native_import_series_series ON native_import_series(owner, series_id)"
        ];

        /// <summary>
        /// The verification authority of a series: the one import run that may currently
        /// establish its completeness. A series without a row has no authority. The order of
        /// acquisition is the order of the write transactions, never a timestamp.
        /// </summary>
        internal static readonly string[] AuthorityTableStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_series_authority(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                run_id TEXT NOT NULL,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, series_id))
            """
        ];

        /// <summary>
        /// The version 3 step. Completeness established before the authority existed cannot be
        /// told apart from completeness restored by a stale run, so it is withdrawn: complete
        /// and pending histories become incomplete and no series stays tracked or active. The
        /// evidence revision of every affected owner advances first, while the affected rows
        /// can still be recognized. These data statements run in the migration step only.
        /// </summary>
        internal static readonly string[] AuthorityMigrationStatements =
        [
            .. AuthorityTableStatements,
            """
            INSERT INTO native_evidence_revision(owner,revision,updated)
            SELECT DISTINCT owner,1,strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM native_series
            WHERE history_state IN ('complete','pending') OR lifecycle IN ('tracked','active')
            ON CONFLICT(owner) DO UPDATE SET revision=revision+1, updated=excluded.updated
            """,
            """
            UPDATE native_series SET
                history_state=CASE WHEN history_state IN ('complete','pending') THEN 'incomplete' ELSE history_state END,
                lifecycle=CASE WHEN lifecycle IN ('tracked','active') THEN 'identified' ELSE lifecycle END
            WHERE history_state IN ('complete','pending') OR lifecycle IN ('tracked','active')
            """
        ];

        /// <summary>
        /// The version 4 step: the release rows of a legacy source, and which run established
        /// them. It creates tables only. Existing history carries no trustworthy order, so
        /// nothing is derived from it: a series without a row in
        /// <c>native_history_ordering</c> has an unknown order.
        /// <para>
        /// An occurrence is one source release row. Several of them may belong to one record of
        /// <c>native_episode_history</c>, which is identified by (identifier, quality, proper
        /// count). Their order is the ascending legacy release id.
        /// </para>
        /// </summary>
        internal static readonly string[] ReleaseOrderingStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_release_occurrence(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                source_release_id INTEGER NOT NULL,
                identifier TEXT NOT NULL,
                quality TEXT NOT NULL,
                proper_count INTEGER NOT NULL CHECK(proper_count BETWEEN 0 AND 100),
                downloaded INTEGER NOT NULL CHECK(downloaded IN (0,1)),
                import_run TEXT NOT NULL,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, series_id, source_release_id))
            """,
            """
            CREATE TABLE IF NOT EXISTS native_history_ordering(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                import_run TEXT NOT NULL,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, series_id))
            """
        ];

        /// <summary>
        /// The version 5 step: what ties imported history to the source it came from. It
        /// creates tables only. A version 4 store holds no title evidence, so none is derived:
        /// a series without a row in <c>native_series_source</c> has unknown source evidence,
        /// and an occurrence without a row in <c>native_release_title</c> an unknown title.
        /// <para>
        /// A generation is one source database whose release ids are comparable. A title row is
        /// a reference to one release inside it, (generation, source release id), which is
        /// unique. No title is stored, only its digest.
        /// </para>
        /// </summary>
        internal static readonly string[] SourceEvidenceStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_source_generation(
                id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                basis TEXT NOT NULL CHECK(basis IN ('initial','adopted-same-source','adopted-changed-source')),
                first_run TEXT NOT NULL,
                contradiction TEXT CHECK(contradiction IN ('source-release-id-reused','source-replaced')),
                contradiction_run TEXT,
                recorded TEXT NOT NULL,
                CHECK((contradiction IS NULL) = (contradiction_run IS NULL)))
            """,
            "CREATE INDEX IF NOT EXISTS native_source_generation_owner ON native_source_generation(owner)",
            """
            CREATE TABLE IF NOT EXISTS native_release_title(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                source_release_id INTEGER NOT NULL,
                generation_id TEXT NOT NULL,
                title_digest TEXT NOT NULL CHECK(length(title_digest)=64 AND title_digest NOT GLOB '*[^0-9a-f]*'),
                import_run TEXT NOT NULL,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, series_id, source_release_id),
                UNIQUE(owner, generation_id, source_release_id))
            """,
            """
            CREATE TABLE IF NOT EXISTS native_series_source(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                generation_id TEXT NOT NULL,
                import_run TEXT NOT NULL,
                continuity TEXT NOT NULL CHECK(continuity IN ('established','unestablished','conflicted')),
                reason TEXT,
                releases INTEGER NOT NULL CHECK(releases>=0),
                titled INTEGER NOT NULL CHECK(titled BETWEEN 0 AND releases),
                digest TEXT CHECK(digest IS NULL OR (length(digest)=64 AND digest NOT GLOB '*[^0-9a-f]*')),
                digest_format INTEGER,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, series_id),
                CHECK(digest IS NULL OR (continuity='established' AND titled=releases)),
                CHECK((digest IS NULL) = (digest_format IS NULL)))
            """
        ];

        /// <summary>
        /// The schema of version 1: the tables that existed when the schema was first
        /// versioned. A database that already runs version 1 keeps exactly this layout.
        /// </summary>
        internal static readonly string[] Version1Statements = [.. OriginalStatements, .. MetaStatements, .. SeriesAndHistoryStatements];

        /// <summary>
        /// Native release events: an append only projection of the execution ledger. A row is
        /// never updated or deleted, and no release order or held state is stored: both are
        /// derived when read. The checkpoint is the last ledger observation projected, written
        /// in the transaction of its event. A store upgraded from version 5 starts without
        /// any event, and none is derived for what happened before.
        /// </summary>
        internal static readonly string[] ReleaseEventStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_release_event(
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE,
                owner TEXT NOT NULL,
                ledger_id TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('discovered','rediscovered','handed-off','reconciled','not-submitted','uncertain')),
                execution_id TEXT NOT NULL,
                entry_id TEXT NOT NULL,
                ledger_sequence INTEGER NOT NULL,
                configured_series TEXT,
                canonical_series TEXT,
                series_id TEXT,
                episode TEXT,
                quality TEXT,
                proper_count INTEGER CHECK(proper_count IS NULL OR proper_count BETWEEN 0 AND 100),
                title_digest TEXT CHECK(title_digest IS NULL OR (length(title_digest)=64 AND title_digest NOT GLOB '*[^0-9a-f]*')),
                provenance TEXT,
                generation_id TEXT,
                source_release_id INTEGER,
                baseline_run TEXT,
                refusal TEXT,
                recorded TEXT NOT NULL)
            """,
            "CREATE INDEX IF NOT EXISTS native_release_event_owner ON native_release_event(owner, ledger_id, ledger_sequence)",
            """
            CREATE TRIGGER IF NOT EXISTS native_release_event_no_update BEFORE UPDATE ON native_release_event
            BEGIN SELECT RAISE(ABORT,'native-release-event-is-final'); END
            """,
            """
            CREATE TRIGGER IF NOT EXISTS native_release_event_no_delete BEFORE DELETE ON native_release_event
            BEGIN SELECT RAISE(ABORT,'native-release-event-is-final'); END
            """,
            """
            CREATE TABLE IF NOT EXISTS native_event_checkpoint(
                owner TEXT NOT NULL,
                ledger_id TEXT NOT NULL,
                observation_sequence INTEGER NOT NULL,
                PRIMARY KEY(owner, ledger_id))
            """
        ];

        /// <summary>
        /// The version 7 step: retiring a source generation on an operator decision. The rows
        /// of the retired generation are moved here whole and stay for ever, so its release
        /// ids are never compared with those of a later source.
        /// </summary>
        internal static readonly string[] GenerationRetirementStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_generation_retirement(
                generation_id TEXT PRIMARY KEY,
                owner TEXT NOT NULL,
                disposition_id TEXT NOT NULL,
                recorded TEXT NOT NULL)
            """,
            """
            CREATE TABLE IF NOT EXISTS native_archived_row(
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                owner TEXT NOT NULL,
                generation_id TEXT NOT NULL,
                source_table TEXT NOT NULL,
                body TEXT NOT NULL)
            """,
            "CREATE INDEX IF NOT EXISTS native_archived_row_generation ON native_archived_row(owner, generation_id)",
            """
            CREATE TRIGGER IF NOT EXISTS native_archived_row_no_update BEFORE UPDATE ON native_archived_row
            BEGIN SELECT RAISE(ABORT,'native-archive-is-final'); END
            """,
            """
            CREATE TRIGGER IF NOT EXISTS native_archived_row_no_delete BEFORE DELETE ON native_archived_row
            BEGIN SELECT RAISE(ABORT,'native-archive-is-final'); END
            """
        ];

        /// <summary>
        /// The version 8 step: the identity this store is paired by, and the markers that
        /// freeze the imported baseline of a series under an authority transition. The
        /// triggers hold for every writer, whatever code it is: a frozen series cannot have
        /// its identity, history or verification changed. Release events stay appendable.
        /// </summary>
        internal static readonly string[] PairingAndFreezeStatements =
        [
            """
            CREATE TABLE IF NOT EXISTS native_store_identity(
                id INTEGER PRIMARY KEY CHECK(id=1),
                installation TEXT NOT NULL,
                state_id TEXT NOT NULL,
                ledger_id TEXT NOT NULL,
                checkpoint INTEGER NOT NULL CHECK(checkpoint>=0),
                established TEXT NOT NULL)
            """,
            """
            CREATE TRIGGER IF NOT EXISTS native_store_identity_final BEFORE UPDATE ON native_store_identity
            WHEN NEW.installation<>OLD.installation OR NEW.state_id<>OLD.state_id OR NEW.ledger_id<>OLD.ledger_id
            BEGIN SELECT RAISE(ABORT,'native-store-identity-is-final'); END
            """,
            """
            CREATE TRIGGER IF NOT EXISTS native_store_identity_kept BEFORE DELETE ON native_store_identity
            BEGIN SELECT RAISE(ABORT,'native-store-identity-is-final'); END
            """,
            """
            CREATE TABLE IF NOT EXISTS native_series_freeze(
                owner TEXT NOT NULL,
                series_id TEXT NOT NULL,
                epoch INTEGER NOT NULL,
                reason TEXT NOT NULL,
                recorded TEXT NOT NULL,
                PRIMARY KEY(owner, series_id))
            """,
            .. FreezeTriggers("native_series", "id"),
            .. FreezeTriggers("native_series_alias", "series_id"),
            .. FreezeTriggers("native_series_task", "series_id"),
            .. FreezeTriggers("native_series_authority", "series_id"),
            .. FreezeTriggers("native_import_series", "series_id"),
            .. FreezeTriggers("native_episode_history", "series_id"),
            .. FreezeTriggers("native_season_history", "series_id"),
            .. FreezeTriggers("native_release_occurrence", "series_id"),
            .. FreezeTriggers("native_release_title", "series_id"),
            .. FreezeTriggers("native_history_ordering", "series_id"),
            .. FreezeTriggers("native_series_source", "series_id")
        ];

        private static string[] FreezeTriggers(string table, string series) => new[] { ("insert", "NEW"), ("update", "OLD"), ("delete", "OLD") }
            .Select(change => $"""
                CREATE TRIGGER IF NOT EXISTS {table}_frozen_{change.Item1} BEFORE {change.Item1.ToUpperInvariant()} ON {table}
                WHEN EXISTS(SELECT 1 FROM native_series_freeze WHERE owner={change.Item2}.owner AND series_id={change.Item2}.{series})
                BEGIN SELECT RAISE(ABORT,'native-series-frozen'); END
                """).ToArray();

        internal static readonly string[] BaselineStatements =
        [
            "CREATE TABLE IF NOT EXISTS native_historical_baseline(id TEXT PRIMARY KEY, owner TEXT NOT NULL, series_id TEXT NOT NULL, request_id TEXT NOT NULL, digest TEXT NOT NULL, body TEXT NOT NULL, confirmed TEXT NOT NULL, UNIQUE(owner,series_id), UNIQUE(owner,request_id))",
            "CREATE TABLE IF NOT EXISTS native_baseline_invalidation(owner TEXT NOT NULL, series_id TEXT NOT NULL, reason TEXT NOT NULL, recorded TEXT NOT NULL, PRIMARY KEY(owner,series_id,reason))",
            "CREATE TRIGGER IF NOT EXISTS native_baseline_required_update BEFORE UPDATE OF history_state ON native_series WHEN NEW.history_state='initialized-empty' AND NOT EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.id) BEGIN SELECT RAISE(ABORT,'historical-baseline-audit-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_baseline_required_insert BEFORE INSERT ON native_series WHEN NEW.history_state='initialized-empty' BEGIN SELECT RAISE(ABORT,'historical-baseline-audit-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_episode_history_baseline_insert BEFORE INSERT ON native_episode_history WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_episode_history_baseline_update BEFORE UPDATE ON native_episode_history WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_episode_history_baseline_delete BEFORE DELETE ON native_episode_history WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_season_history_baseline_insert BEFORE INSERT ON native_season_history WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_season_history_baseline_update BEFORE UPDATE ON native_season_history WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_season_history_baseline_delete BEFORE DELETE ON native_season_history WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_release_occurrence_baseline_insert BEFORE INSERT ON native_release_occurrence WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_release_occurrence_baseline_update BEFORE UPDATE ON native_release_occurrence WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_release_occurrence_baseline_delete BEFORE DELETE ON native_release_occurrence WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_release_title_baseline_insert BEFORE INSERT ON native_release_title WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_release_title_baseline_update BEFORE UPDATE ON native_release_title WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_release_title_baseline_delete BEFORE DELETE ON native_release_title WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_history_ordering_baseline_insert BEFORE INSERT ON native_history_ordering WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_history_ordering_baseline_update BEFORE UPDATE ON native_history_ordering WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_history_ordering_baseline_delete BEFORE DELETE ON native_history_ordering WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_source_baseline_insert BEFORE INSERT ON native_series_source WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_source_baseline_update BEFORE UPDATE ON native_series_source WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_source_baseline_delete BEFORE DELETE ON native_series_source WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_authority_baseline_insert BEFORE INSERT ON native_series_authority WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_authority_baseline_update BEFORE UPDATE ON native_series_authority WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_authority_baseline_delete BEFORE DELETE ON native_series_authority WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_import_series_baseline_insert BEFORE INSERT ON native_import_series WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_import_series_baseline_update BEFORE UPDATE ON native_import_series WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_import_series_baseline_delete BEFORE DELETE ON native_import_series WHEN EXISTS(SELECT 1 FROM native_historical_baseline WHERE owner=OLD.owner AND series_id=OLD.series_id) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_series_baseline_semantics BEFORE UPDATE OF identification,begin_identifier,history_state ON native_series WHEN OLD.history_state='initialized-empty' AND (NEW.identification<>OLD.identification OR NEW.begin_identifier IS NOT OLD.begin_identifier OR NEW.history_state<>OLD.history_state) BEGIN SELECT RAISE(ABORT,'baseline-reconciliation-required'); END",
            "CREATE TRIGGER IF NOT EXISTS native_baseline_no_update BEFORE UPDATE ON native_historical_baseline BEGIN SELECT RAISE(ABORT,'historical-baseline-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_baseline_no_delete BEFORE DELETE ON native_historical_baseline BEGIN SELECT RAISE(ABORT,'historical-baseline-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_baseline_invalidation_no_update BEFORE UPDATE ON native_baseline_invalidation BEGIN SELECT RAISE(ABORT,'historical-invalidation-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_baseline_invalidation_no_delete BEFORE DELETE ON native_baseline_invalidation BEGIN SELECT RAISE(ABORT,'historical-invalidation-is-final'); END"
        ];

        internal static readonly string[] ExternalEvidenceStatements =
        [
            "CREATE TABLE IF NOT EXISTS native_external_episode_evidence(id TEXT PRIMARY KEY, owner TEXT NOT NULL, series_id TEXT NOT NULL, episode TEXT NOT NULL, request_id TEXT NOT NULL, digest TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(owner,request_id,episode))",
            "CREATE TABLE IF NOT EXISTS native_external_episode_status(id TEXT PRIMARY KEY, owner TEXT NOT NULL, evidence_id TEXT NOT NULL, request_id TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(owner,request_id))",
            "CREATE TRIGGER IF NOT EXISTS native_external_no_update BEFORE UPDATE ON native_external_episode_evidence BEGIN SELECT RAISE(ABORT,'external-evidence-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_external_no_delete BEFORE DELETE ON native_external_episode_evidence BEGIN SELECT RAISE(ABORT,'external-evidence-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_external_status_no_update BEFORE UPDATE ON native_external_episode_status BEGIN SELECT RAISE(ABORT,'external-status-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_external_status_no_delete BEFORE DELETE ON native_external_episode_status BEGIN SELECT RAISE(ABORT,'external-status-is-final'); END"
        ];

        /// <summary>
        /// S9.1 Stage 5 and 6: audited reconciliation of unsupported imported history, audited
        /// supersession of an inapplicable baseline, challenges of a replacement baseline, and the
        /// append-only historical reference revision log. Every table is final once written, and
        /// a frozen series accepts none of them. Nothing existing is changed.
        /// </summary>
        internal static readonly string[] ReconciliationStatements =
        [
            "CREATE TABLE IF NOT EXISTS native_historical_reconciliation(id TEXT PRIMARY KEY, owner TEXT NOT NULL, series_id TEXT NOT NULL, request_id TEXT NOT NULL, digest TEXT NOT NULL, outcome TEXT NOT NULL, body TEXT NOT NULL, confirmed TEXT NOT NULL, UNIQUE(owner,request_id))",
            "CREATE INDEX IF NOT EXISTS native_historical_reconciliation_series ON native_historical_reconciliation(owner,series_id)",
            "CREATE TABLE IF NOT EXISTS native_baseline_supersession(id TEXT PRIMARY KEY, owner TEXT NOT NULL, series_id TEXT NOT NULL, supersedes TEXT NOT NULL, request_id TEXT NOT NULL, digest TEXT NOT NULL, body TEXT NOT NULL, confirmed TEXT NOT NULL, UNIQUE(owner,supersedes), UNIQUE(owner,request_id))",
            "CREATE TABLE IF NOT EXISTS native_supersession_invalidation(owner TEXT NOT NULL, series_id TEXT NOT NULL, baseline_id TEXT NOT NULL, reason TEXT NOT NULL, recorded TEXT NOT NULL, PRIMARY KEY(owner,baseline_id,reason))",
            "CREATE TABLE IF NOT EXISTS native_reference_revision(sequence INTEGER PRIMARY KEY AUTOINCREMENT, owner TEXT NOT NULL, series_id TEXT NOT NULL, kind TEXT NOT NULL, reference TEXT, recorded TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS native_reference_revision_series ON native_reference_revision(owner,series_id,sequence)",
            "CREATE TRIGGER IF NOT EXISTS native_reconciliation_no_update BEFORE UPDATE ON native_historical_reconciliation BEGIN SELECT RAISE(ABORT,'historical-reconciliation-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_reconciliation_no_delete BEFORE DELETE ON native_historical_reconciliation BEGIN SELECT RAISE(ABORT,'historical-reconciliation-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_reconciliation_frozen BEFORE INSERT ON native_historical_reconciliation WHEN EXISTS(SELECT 1 FROM native_series_freeze WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'native-series-frozen'); END",
            "CREATE TRIGGER IF NOT EXISTS native_supersession_no_update BEFORE UPDATE ON native_baseline_supersession BEGIN SELECT RAISE(ABORT,'baseline-supersession-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_supersession_no_delete BEFORE DELETE ON native_baseline_supersession BEGIN SELECT RAISE(ABORT,'baseline-supersession-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_supersession_frozen BEFORE INSERT ON native_baseline_supersession WHEN EXISTS(SELECT 1 FROM native_series_freeze WHERE owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'native-series-frozen'); END",
            "CREATE TRIGGER IF NOT EXISTS native_supersession_chain BEFORE INSERT ON native_baseline_supersession WHEN NOT EXISTS(SELECT 1 FROM native_historical_baseline WHERE id=NEW.supersedes AND owner=NEW.owner AND series_id=NEW.series_id) AND NOT EXISTS(SELECT 1 FROM native_baseline_supersession WHERE id=NEW.supersedes AND owner=NEW.owner AND series_id=NEW.series_id) BEGIN SELECT RAISE(ABORT,'baseline-supersession-chain-invalid'); END",
            "CREATE TRIGGER IF NOT EXISTS native_supersession_invalidation_no_update BEFORE UPDATE ON native_supersession_invalidation BEGIN SELECT RAISE(ABORT,'historical-invalidation-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_supersession_invalidation_no_delete BEFORE DELETE ON native_supersession_invalidation BEGIN SELECT RAISE(ABORT,'historical-invalidation-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_reference_revision_no_update BEFORE UPDATE ON native_reference_revision BEGIN SELECT RAISE(ABORT,'historical-reference-revision-is-final'); END",
            "CREATE TRIGGER IF NOT EXISTS native_reference_revision_no_delete BEFORE DELETE ON native_reference_revision BEGIN SELECT RAISE(ABORT,'historical-reference-revision-is-final'); END"
        ];

        /// <summary>
        /// S1C: the seen, movie and retry history imported from the Python library. native_seen and
        /// native_failures cannot hold it: one row per field and value loses which record a field
        /// belongs to, its local scope and its own task, and a usable URL must never be stored.
        /// Values and addresses are kept as hashes only; a row that could not be read is kept with
        /// its refusal instead of being dropped. native_shared_history says per owner which run
        /// imported it and whether that import completed; nothing else is ever read as complete.
        /// </summary>
        internal static readonly string[] SharedHistoryStatements =
        [
            "CREATE TABLE IF NOT EXISTS native_shared_history(owner TEXT PRIMARY KEY, run_id TEXT NOT NULL, state TEXT NOT NULL CHECK(state IN ('importing','complete')), seen_state TEXT, failure_state TEXT, seen_rows INTEGER, failure_rows INTEGER, refused_rows INTEGER, source_fingerprint TEXT, recorded TEXT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS native_shared_seen(owner TEXT NOT NULL, field_id INTEGER NOT NULL, record INTEGER, feed TEXT, local INTEGER, added TEXT, field TEXT, value_hash TEXT NOT NULL, refusal TEXT, PRIMARY KEY(owner,field_id))",
            "CREATE INDEX IF NOT EXISTS native_shared_seen_value ON native_shared_seen(owner,value_hash)",
            "CREATE TABLE IF NOT EXISTS native_shared_failure(owner TEXT NOT NULL, failure_id INTEGER NOT NULL, title TEXT NOT NULL, url_hash TEXT NOT NULL, count INTEGER, retry_at TEXT, refusal TEXT, PRIMARY KEY(owner,failure_id))",
            "CREATE INDEX IF NOT EXISTS native_shared_failure_match ON native_shared_failure(owner,title,url_hash)"
        ];

        /// <summary>
        /// Every statement that establishes the current layout. The statements of one version
        /// are applied in one transaction, so an interrupted migration never leaves a version
        /// that describes tables which do not exist.
        /// </summary>
        internal static readonly string[] AllStatements = [.. Version1Statements, .. ImportSeriesStatements, .. AuthorityTableStatements, .. ReleaseOrderingStatements,
            .. SourceEvidenceStatements, .. ReleaseEventStatements, .. GenerationRetirementStatements, .. PairingAndFreezeStatements, .. BaselineStatements, .. ExternalEvidenceStatements, .. ReconciliationStatements, .. SharedHistoryStatements];

        /// <summary>One ordered, idempotent migration step.</summary>
        internal sealed record Step(int Version, string Name, string[] Statements);

        /// <summary>
        /// The ordered migration steps. A step is applied in a single transaction that also
        /// advances the recorded version, so an interrupted step leaves the previous version
        /// completely intact. The recorded version always describes a complete schema: a
        /// database at version 1 has every table of version 1 and none of version 2.
        /// </summary>
        internal static readonly Step[] Steps =
        [
            new(1, "series-identity-history-and-imports", Version1Statements),
            new(2, "import-series-association", ImportSeriesStatements),
            new(3, "series-verification-authority", AuthorityMigrationStatements),
            new(4, "release-occurrence-ordering", ReleaseOrderingStatements),
            new(5, "source-evidence", SourceEvidenceStatements),
            new(6, "release-events", ReleaseEventStatements),
            new(7, "generation-retirement", GenerationRetirementStatements),
            new(8, "store-identity-and-freeze", PairingAndFreezeStatements),
            new(9, "audited-historical-baselines", BaselineStatements),
            new(10, "external-episode-evidence", ExternalEvidenceStatements),
            new(11, "historical-reconciliation-and-reference-revision", ReconciliationStatements),
            new(12, "imported-shared-history", SharedHistoryStatements)
        ];
    }

    /// <summary>
    /// Applies the native state schema. Every step is transactional and idempotent, so an
    /// interrupted migration never leaves a partially upgraded schema behind: the transaction
    /// rolls back and the recorded version stays where it was.
    /// </summary>
    internal static class NativeStateMigrator
    {
        /// <summary>
        /// Brings the database to the current schema version.
        /// </summary>
        /// <param name="db">An open read-write connection to the native state database.</param>
        /// <param name="applied">The timestamp recorded with the version.</param>
        /// <param name="observe">
        /// Optional observer, called with the index of each statement after it ran. The index
        /// counts the statements executed since the start of the migration, across every step,
        /// so it identifies one statement of the whole migration. It exists so that an
        /// interrupted migration can be reproduced and verified.
        /// </param>
        internal static void Apply(SqliteConnection db, DateTimeOffset applied, Action<int>? observe = null)
        {
            long version = ReadVersion(db);
            if (version > NativeStateSchema.CurrentVersion)
                throw new InvalidOperationException(
                    $"Native state storage uses schema version {version}, which this build does not support. Refusing to modify it.");
            if (version < 0) throw new InvalidOperationException("Native state storage reports an invalid schema version.");
            if (version < NativeStateSchema.CurrentVersion)
            {
                int executed = 0;
                foreach (var step in NativeStateSchema.Steps)
                {
                    if (step.Version <= version) continue;
                    ApplyStep(db, step, applied, observe, ref executed);
                }
                return;
            }
            // The database is already current. The statements are idempotent, so a table that
            // is missing is restored without touching the data of the tables that are present.
            int ensured = 0;
            EnsureTables(db, observe, ref ensured);
        }

        /// <summary>The recorded schema version, or the unversioned marker.</summary>
        internal static long ReadVersion(SqliteConnection db)
        {
            using (var probe = db.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name";
                probe.Parameters.AddWithValue("@name", NativeStateSchema.MetaTable);
                if (Convert.ToInt64(probe.ExecuteScalar()!) == 0) return NativeStateSchema.Unversioned;
            }
            using var read = db.CreateCommand();
            read.CommandText = $"SELECT version FROM {NativeStateSchema.MetaTable} WHERE id=1";
            var value = read.ExecuteScalar();
            // A version table without a row is an unversioned database. The migration is
            // idempotent, so re-applying it is safe.
            if (value is null) return NativeStateSchema.Unversioned;
            var version = Convert.ToInt64(value);
            return version;
        }

        private static void ApplyStep(SqliteConnection db, NativeStateSchema.Step step, DateTimeOffset applied, Action<int>? observe, ref int executed)
        {
            using var transaction = db.BeginTransaction(deferred: false);
            foreach (var statement in step.Statements)
            {
                Execute(db, transaction, statement);
                observe?.Invoke(executed++);
            }
            using (var bump = db.CreateCommand())
            {
                bump.Transaction = transaction;
                bump.CommandText = """
                    INSERT INTO native_schema_meta(id,version,applied) VALUES(1,@version,@applied)
                    ON CONFLICT(id) DO UPDATE SET version=excluded.version, applied=excluded.applied
                    """;
                bump.Parameters.AddWithValue("@version", step.Version);
                bump.Parameters.AddWithValue("@applied", Stamp(applied));
                bump.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        private static void EnsureTables(SqliteConnection db, Action<int>? observe, ref int executed)
        {
            using var transaction = db.BeginTransaction(deferred: false);
            foreach (var statement in NativeStateSchema.AllStatements)
            {
                Execute(db, transaction, statement);
                observe?.Invoke(executed++);
            }
            transaction.Commit();
        }

        private static void Execute(SqliteConnection db, SqliteTransaction transaction, string sql)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}
