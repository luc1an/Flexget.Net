using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Notifications;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution
{
    public sealed record ExecutionEntry(string Id, string Title, string Decision, string Status, string Reason, string? InfoHash = null, long? TorrentId = null, int Attempts = 0, string[]? Provenance = null, ManualSubmissionMetadata? Manual = null)
    {
        // Filled only by the history response projection; never written back to execution state.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public FlexGet.Api.Simulation.MetadataReference? Metadata { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? MetadataKind { get; init; }
        /// <summary>
        /// Content fallback: "candidate" when confirming also authorizes this release if an
        /// earlier selection of its episode is rejected for content, "attempted" once the
        /// execution turned to it for that reason. Null for every other entry.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Fallback { get; init; }
        /// <summary>The initially selected entry this one may stand in for.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? FallbackFor { get; init; }
    }
    /// <summary>
    /// The outcome of one notification delivery. A delivery is a secondary effect of an execution:
    /// it never changes the status of an entry and it never changes the status of the execution.
    /// The status is one of <c>delivered</c>, <c>failed</c>, <c>timed-out</c>, <c>skipped</c>,
    /// <c>unsupported</c> and <c>interrupted</c>. The code is a stable diagnostic that never names
    /// a host, an address, a task, a value or a credential.
    /// <para>
    /// The identity is the stable identity of the notifier the delivery belongs to. It is derived
    /// from the section and the ordinal of the notifier and never contains a destination, a
    /// credential or a token.
    /// </para>
    /// </summary>
    public sealed record NotificationDelivery(string Identity, string Mechanism, string Status, string? Code = null,
        string? Detail = null, string? EntryId = null)
    {
        public override string ToString() => "NotificationDelivery";
    }
    /// <summary>
    /// One execution record. <paramref name="ExecutionBlocker"/> names the reason why the plan
    /// cannot be submitted; it is absent on a plan without a blocker and on every record that was
    /// persisted before the field existed. <paramref name="OrderingMode"/> names the order of the
    /// entries; it is absent on every record that was persisted before the field existed.
    /// <paramref name="Notifications"/> carries the outcome of the notification deliveries of the
    /// execution; it is absent on every record that was persisted before the field existed and on
    /// every record of an execution that requested no notification.
    /// </summary>
    /// <summary>
    /// What a confirmation authorizes beyond the selected releases: after a content rejection,
    /// at most this many further rounds over the releases of the captured feed marked as
    /// candidates. No new feed is read.
    /// </summary>
    public sealed record ContentFallbackNotice(int MaxRounds);
    public sealed record ExecutionRecord(string Id, string Task, string SourceGeneration, string Mode, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, ExecutionEntry[] Entries, string Learning = "not-implemented-legacy-read-only", string Origin = "task", string? ReconciliationTarget = null, string? ExecutionBlocker = null, string OrderingMode = FlexGet.Api.Simulation.CandidateOrdering.Default, NotificationDelivery[]? Notifications = null)
    {
        public bool CanRemove { get; init; }
        public string? RemovalProtection { get; init; }
        /// <summary>Present when the task has a content filter, so another release may be taken.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ContentFallbackNotice? ContentFallback { get; init; }
    }
    /// <summary>
    /// The status of a reported notification outcome. The durable status of the ledger is
    /// translated into the status of a receipt. An attempt without a known outcome is reported
    /// as interrupted: it is never reported as delivered and never as definitely failed.
    /// </summary>
    public static class NotificationOutcomeStatus
    {
        /// <summary>The reported status of a durable attempt.</summary>
        public static string From(string durableStatus) => durableStatus switch
        {
            "delivered" => "delivered",
            "failed" => "failed",
            "timed-out" => "timed-out",
            "skipped" => "skipped",
            "unsupported" => "unsupported",
            _ => "interrupted"
        };
    }

    /// <summary>Owner-scoped ledger filters. Dates are inclusive UTC days.</summary>
    public sealed record ExecutionHistoryFilter(string? Task = null, DateOnly? From = null, DateOnly? To = null, string? Decision = null, string? Status = null, string? Origin = null);
    public sealed record ExecutionHistoryPage(ExecutionRecord[] Items, int Total, int Page, int PerPage, bool Truncated);
    /// <summary>
    /// The durable registration of the notifications of one execution. The state is
    /// <c>registered</c> when the complete expected set of the notifications is durable,
    /// <c>pending</c> when the registration was opened and was never finished and
    /// <c>interrupted</c> when the process stopped before the registration was written. The
    /// notifiers name the identity and the entry of every expected notification and never
    /// contain a destination, a credential or a token.
    /// </summary>
    public sealed record NotificationRegistration(string State, string[] Notifiers);
    public interface IExecutionHistoryStore : INotificationLedger
    {
        IDisposable AcquireExecutionLease();
        void EnsureOwnership();
        string Identity(string value);
        void Save(string owner, ExecutionRecord record);
        /// <summary>
        /// Opens the registration of the notifications of an execution that is about to run. The
        /// registration is opened before the receipt of the execution is written, so a process
        /// that stops before the completion leaves an explicit and recoverable record of an
        /// interrupted registration instead of a receipt without any notification.
        /// </summary>
        void BeginRegistration(string owner, string executionId);
        /// <summary>
        /// Completes one execution and registers the complete expected notification set in one
        /// transaction. The receipt and the registration of the notifications are durable
        /// together: a completed execution always carries the complete set of its registered
        /// notifications, and a registration is never partial.
        /// </summary>
        void Complete(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents);
        /// <summary>
        /// Completes one execution whose notification registration could not be written. The
        /// receipt is durable and every notifier of the expected set is reported as interrupted:
        /// the interruption is explicit and it is never reported as a delivery.
        /// </summary>
        void CompleteWithInterruptedRegistration(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents);
        ExecutionRecord? Get(string owner, string id);
        ExecutionRecord? Receipt(string owner, string id) => Get(owner, id);
        ExecutionRecord[] ReplayReceipts(string owner) => List(owner);
        ExecutionRecord DescribeRemoval(string owner, ExecutionRecord record) => record;
        void Remove(string owner, string id) => throw new ExecutionProblem("history-record-protected", 409);
        ExecutionRecord[] List(string owner);
        ExecutionHistoryPage Query(string owner, ExecutionHistoryFilter filter, int page, int perPage);
        /// <summary>
        /// Acquires every identity, or none. The intent, when given, is written in the same
        /// transaction. A submission that already has an intent acquires nothing again.
        /// </summary>
        bool Reserve(string[] identities, string executionId, string entryId, string hash, string endpoint,
            SubmissionIntent? intent = null);
        void Release(string[] identities, string executionId, string entryId);
        /// <summary>
        /// Saves the receipt that says the entry is being sent. It is durable before the remote
        /// add may start. The intent must be open, and every one of the identities must still be
        /// reserved by this execution and entry for the torrent and endpoint of the intent.
        /// </summary>
        /// <returns>False, with nothing written, when the reservation is not complete.</returns>
        bool BeginRemoteSubmission(string owner, ExecutionRecord record, string entryId, string[] identities);
        /// <summary>
        /// Saves the receipt, moves the intent and, for a definite non-submission, releases the
        /// reservation: all in one transaction.
        /// </summary>
        void SaveOutcome(string owner, ExecutionRecord record, string entryId, IntentOutcome outcome, string[]? release = null);
        bool HasIdentity(string identity);
        string? Endpoint(string executionId, string entryId);
        /// <summary>Durable match keys of one receipt entry, used to rebuild the native state.</summary>
        void SaveStateKeys(string owner, string executionId, string entryId, string[] keys);
        /// <summary>The durable match keys of one receipt entry, or null when none were stored.</summary>
        string[]? StateKeys(string owner, string executionId, string entryId);
    }

    /// <summary>Application ledger, never the imported Python database.</summary>
    public sealed partial class ExecutionHistoryStore : IExecutionHistoryStore, FlexGet.Scheduling.IScheduleRepository, IDisposable
    {
        /// <summary>Upper bound of ledger rows read for one history query.</summary>
        public const int MaximumScan = 1000;
        private readonly string connectionString;
        private readonly byte[] key;
        private readonly ExecutionLedgerOwnership? ownership;
        private bool disposed;
        internal bool IsStopping => ownership?.IsStopping == true;
        /// <summary>How the ledger ownership was acquired, for diagnosis only (OV1.9).</summary>
        internal (string Previous, long Milliseconds)? OwnershipAcquisition =>
            ownership is null ? null : (ownership.Previous, ownership.AcquiredMilliseconds);
        internal static string LedgerPath(IConfiguration configuration) => ExecutionLedgerOwnership.CanonicalPath(
            configuration["FLEXGET_EXECUTION_DB"] ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration["FLEXGET_AUTH_DB"] ?? "data/auth.sqlite"))!, "executions.sqlite"));

        /// <param name="established">
        /// The installation the ledger must belong to (S4B.2). With it nothing is created, and the
        /// ledger is compared on the writing connection before the first statement that changes it.
        /// </param>
        public ExecutionHistoryStore(IConfiguration configuration, bool readOnly = false, TimeProvider? timeProvider = null,
            Authority.InstallationIdentity? established = null)
        {
            scheduleClock = timeProvider ?? TimeProvider.System;
            var path = LedgerPath(configuration);
            if (configuration["FLEXGET_LEGACY_DB"] is { } legacy && !string.IsNullOrWhiteSpace(legacy) && string.Equals(path, ExecutionLedgerOwnership.CanonicalPath(legacy), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Execution storage must be separate from imported history.");
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = readOnly ? SqliteOpenMode.ReadOnly : established is null ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();
            if (readOnly)
            {
                using var read = Open();
                using var command = read.CreateCommand();
                command.CommandText = "SELECT key FROM execution_meta WHERE id=1";
                key = (byte[])command.ExecuteScalar()!;
                return;
            }
            var folder = Path.GetDirectoryName(path)!;
            if (established is null && !Directory.Exists(folder))
            {
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(folder);
                else
                    Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            ownership = ExecutionLedgerOwnership.Acquire(path);
            try
            {
                if (established is null && !File.Exists(path))
                {
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write
                    };
                    if (!OperatingSystem.IsWindows())
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using var created = new FileStream(path, options);
                }

                using var db = Open();
                if (established is not null) Authority.InstallationStorage.RequireLedger(established, db);
                using (var check = db.CreateCommand())
                {
                    check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
                    long tables = (long)check.ExecuteScalar()!;
                    check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='execution_meta'";
                    if (tables > 0 && (long)check.ExecuteScalar()! != 1)
                        throw new InvalidOperationException("Execution storage is not an application execution ledger.");
                }

                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = """
                        CREATE TABLE IF NOT EXISTS execution_meta(id INTEGER PRIMARY KEY CHECK(id=1),key BLOB NOT NULL);
                        CREATE TABLE IF NOT EXISTS executions(id TEXT PRIMARY KEY,owner TEXT NOT NULL,body TEXT NOT NULL,started TEXT NOT NULL);
                        CREATE INDEX IF NOT EXISTS executions_owner ON executions(owner,started);
                        CREATE TABLE IF NOT EXISTS submission_reservations(identity TEXT PRIMARY KEY,execution_id TEXT NOT NULL,entry_id TEXT NOT NULL,hash TEXT NOT NULL,endpoint TEXT NOT NULL);
                        CREATE TABLE IF NOT EXISTS execution_state_keys(execution_id TEXT NOT NULL,entry_id TEXT NOT NULL,keys TEXT NOT NULL,PRIMARY KEY(execution_id,entry_id));
                        CREATE TABLE IF NOT EXISTS notification_attempts(execution_id TEXT NOT NULL,owner TEXT NOT NULL,identity TEXT NOT NULL,entry_id TEXT NOT NULL,mechanism TEXT NOT NULL,status TEXT NOT NULL,code TEXT,detail TEXT,started TEXT NOT NULL,finished TEXT,PRIMARY KEY(execution_id,identity,entry_id));
                        CREATE INDEX IF NOT EXISTS notification_attempts_owner ON notification_attempts(owner,execution_id);
                        CREATE TABLE IF NOT EXISTS notification_registrations(execution_id TEXT NOT NULL,owner TEXT NOT NULL,state TEXT NOT NULL,expected TEXT NOT NULL,updated TEXT NOT NULL,PRIMARY KEY(execution_id,owner));
                        INSERT OR IGNORE INTO execution_meta(id,key) VALUES(1,randomblob(32));
                        """;
                    cmd.ExecuteNonQuery();
                    cmd.CommandText = "SELECT key FROM execution_meta WHERE id=1";
                    key = (byte[])cmd.ExecuteScalar()!;
                }

                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                InitializeScheduleSchema(db);
                InitializeRemovalSchema(db);
                InitializeIntentSchema(db);
                InitializeClaimSchema(db);
                InitializeRejectionSchema(db);
                InitializeImportAuditSchema(db);
                InitializeReleaseObservationSchema(db);
                InitializeRecoverySchema(db);
                InitializePairingSchema(db);
                InitializeInstallationSchema(db);
                RecoverInterruptedExecutions(db);
                RecoverScheduledDispatches(db);
            }
            catch { ownership.Dispose(); throw; }
        }

        public IDisposable AcquireExecutionLease() => ownership?.Enter(execution: true)
            ?? throw new ExecutionProblem("execution-ledger-read-only", 503);
        public void EnsureOwnership()
        {
            if (ownership is null) throw new ExecutionProblem("execution-ledger-read-only", 503);
            ownership.AssertOwned();
        }
        private IDisposable Mutation() => ownership?.Enter(execution: false)
            ?? throw new ExecutionProblem("execution-ledger-read-only", 503);
        public void Dispose()
        {
            ownership?.Dispose();
            disposed = true;
        }

        private void RecoverInterruptedExecutions(SqliteConnection db)
        {
            using var mutation = Mutation();
            // A notification attempt of a prior process that never recorded its outcome is
            // unknown. It is reported as interrupted and it is never retried automatically.
            using (var sweep = db.CreateCommand())
            {
                sweep.CommandText = "UPDATE notification_attempts SET status='interrupted', finished=@finished WHERE status IN ('pending','in-progress')";
                sweep.Parameters.AddWithValue("@finished", DateTimeOffset.UtcNow.ToString("O"));
                sweep.ExecuteNonQuery();
            }
            // A prior process may have died after the remote add. Never infer failure.
            using var read = db.CreateCommand();
            read.CommandText = "SELECT id,owner,body FROM executions";
            using var rows = read.ExecuteReader();
            var recovery = new List<(string Owner, ExecutionRecord Record)>();
            while (rows.Read())
            {
                var record = JsonSerializer.Deserialize<ExecutionRecord>(rows.GetString(2))!;
                if (record.Status == "running")
                    recovery.Add((rows.GetString(1), record with { Status = "reconciliation-required", Entries = record.Entries.Select(e => e.Status == "submitting" ? e with { Status = "reconciliation-required", Reason = "process-interrupted" } : e.Status == "acquiring" ? e with { Status = "failed", Reason = "process-interrupted-before-submission" } : e).ToArray() }));
            }

            rows.Close();
            foreach (var item in recovery)
            {
                // The release, the intents and the receipt of one execution are durable together.
                using var transaction = db.BeginTransaction(deferred: false);
                // The entry never reached "submitting", so nothing was sent.
                foreach (var entry in item.Record.Entries.Where(e => e.Reason == "process-interrupted-before-submission"))
                {
                    Transition(db, transaction, item.Record.Id, entry.Id, IntentOutcome.NotSubmitted);
                    using var cleanup = db.CreateCommand();
                    cleanup.Transaction = transaction;
                    cleanup.CommandText = "DELETE FROM submission_reservations WHERE execution_id=@id AND entry_id=@entry;" +
                        "DELETE FROM episode_proper_claims WHERE execution_id=@id AND entry_id=@entry";
                    cleanup.Parameters.AddWithValue("@id", item.Record.Id);
                    cleanup.Parameters.AddWithValue("@entry", entry.Id);
                    cleanup.ExecuteNonQuery();
                }

                // The process stopped before the completion of the execution. The registration of
                // its notifications was therefore interrupted as well: the interruption is
                // recorded explicitly, so the missing registration is never read as a delivery
                // and never as an execution without notifications.
                WriteReceipt(db, transaction, item.Owner, item.Record with { Status = item.Record.Entries.Any(e => e.Status == "reconciliation-required") ? "reconciliation-required" : "partial" });
                transaction.Commit();
            }

            // An intent still open now belongs to no running process, and nothing establishes
            // that it was not sent. Its reservation stays.
            using (var open = db.CreateCommand())
            {
                open.CommandText = "UPDATE submission_intents SET state='uncertain' WHERE state='reserved'";
                open.ExecuteNonQuery();
            }

            RecoverRegistrations(db);
        }

        /// <summary>
        /// Opens the registration of the notifications of an execution that is about to run. The
        /// registration exists before the receipt of the execution, so a process that stops
        /// before the completion leaves a registration that was never finished.
        /// </summary>
        public void BeginRegistration(string owner, string executionId)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO notification_registrations(execution_id,owner,state,expected,updated)
                VALUES(@execution,@owner,@state,'[]',@updated)
                ON CONFLICT(execution_id,owner) DO UPDATE SET state=excluded.state,updated=excluded.updated
                """;
            command.Parameters.AddWithValue("@execution", executionId);
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@state", RegistrationStates.Pending);
            command.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }

        /// <summary>
        /// Recovers the registrations of the notifications of the executions that never completed,
        /// and repairs the registrations that are incomplete.
        /// <para>
        /// The recovery of one registration is <b>one transaction</b>: the transition of its state
        /// and the creation of the interrupted attempts that report it either both become durable
        /// or neither of them does. A process that stopped between the two operations would lose
        /// the report of the interruption for good, because a registration in the state
        /// <c>interrupted</c> is never recovered again.
        /// </para>
        /// <para>
        /// The recovery is <b>repeatable</b>. It only ever creates the attempts that are missing,
        /// it never replaces an attempt that is already durable, and a registration that was
        /// already recovered is left alone. A recovery that failed is therefore repeated by the
        /// next process, it never duplicates an attempt, and the outcomes that are already
        /// durable never change.
        /// </para>
        /// <para>
        /// A registration that was still open was interrupted: the expected set of its
        /// notifications is unknown, no notifier is contacted and the interruption is reported on
        /// the receipt of the execution. A missing notification is never read as a delivered one.
        /// </para>
        /// </summary>
        private void RecoverRegistrations(SqliteConnection db)
        {
            foreach (RegistrationEntry registration in Registrations(db))
            {
                // The state of the registration and the attempts that report its interruption
                // are written in one transaction.
                using var transaction = db.BeginTransaction(deferred: false);
                // The state of the registration is read again inside the transaction: another
                // process may have recovered it in the meantime.
                RegistrationEntry? current = ReadRegistration(db, transaction, registration.ExecutionId, registration.Owner);
                if (current is null) continue;
                List<ExpectedNotification>? expected = Parse(current.Expected);
                if (current.State == RegistrationStates.Pending || expected is null)
                    MarkInterrupted(db, transaction, current.ExecutionId, current.Owner, expected is null);
                // Invalid metadata cannot identify the original notifiers. Keep existing outcomes
                // and record one explicit unknown registration instead of guessing or aborting startup.
                if (expected is null) current = current with { State = RegistrationStates.Interrupted };
                foreach (NotificationIntent intent in Required(current, expected ?? []))
                    InsertInterrupted(db, transaction, current.Owner, intent);
                transaction.Commit();
            }
        }

        /// <summary>
        /// The attempts that a registration needs in order to be complete. Every attempt that is
        /// already durable is left alone: the recovery never replaces an outcome.
        /// </summary>
        private static IEnumerable<NotificationIntent> Required(RegistrationEntry registration, List<ExpectedNotification> expected)
        {
            if (expected.Count == 0)
            {
                // The expected set of the notifiers was never written: the process stopped before
                // the completion of the execution. The interruption is reported with the identity
                // of the plugin, because the notifiers of the execution are unknown.
                if (registration.State != RegistrationStates.Registered)
                    yield return new NotificationIntent(registration.ExecutionId,
                        RegistrationStates.InterruptedIdentity, RegistrationStates.InterruptedIdentity, null, DateTimeOffset.UtcNow);
                yield break;
            }
            // The expected set is known: a notifier of that set without an attempt is reported
            // as interrupted, so a missing notification is never read as a delivery.
            foreach (ExpectedNotification notifier in expected)
                yield return new NotificationIntent(registration.ExecutionId, notifier.Identity,
                    notifier.Mechanism, notifier.EntryId, DateTimeOffset.UtcNow);
        }

        /// <summary>
        /// Creates the interrupted attempt of one notifier. The attempt is never created twice:
        /// the attempt that is already durable is kept as it is.
        /// </summary>
        private static void InsertInterrupted(SqliteConnection db, SqliteTransaction transaction, string owner, NotificationIntent intent)
        {
            using var attempt = db.CreateCommand();
            attempt.Transaction = transaction;
            attempt.CommandText = """
                INSERT INTO notification_attempts(execution_id,owner,identity,entry_id,mechanism,status,code,detail,started,finished)
                VALUES(@execution,@owner,@identity,@entry,@mechanism,@status,@code,NULL,@started,@finished)
                ON CONFLICT(execution_id,identity,entry_id) DO NOTHING
                """;
            attempt.Parameters.AddWithValue("@execution", intent.ExecutionId);
            attempt.Parameters.AddWithValue("@owner", owner);
            attempt.Parameters.AddWithValue("@identity", intent.Identity);
            attempt.Parameters.AddWithValue("@entry", intent.EntryId ?? "");
            attempt.Parameters.AddWithValue("@mechanism", intent.Mechanism);
            attempt.Parameters.AddWithValue("@status", NotificationAttempt.InterruptedStatus);
            attempt.Parameters.AddWithValue("@code", RegistrationStates.InterruptedCode);
            attempt.Parameters.AddWithValue("@started", DateTimeOffset.UtcNow.ToString("O"));
            attempt.Parameters.AddWithValue("@finished", DateTimeOffset.UtcNow.ToString("O"));
            attempt.ExecuteNonQuery();
        }

        /// <summary>Every registration of the ledger.</summary>
        private static List<RegistrationEntry> Registrations(SqliteConnection db)
        {
            var registrations = new List<RegistrationEntry>();
            using var read = db.CreateCommand();
            read.CommandText = "SELECT execution_id,owner,state,expected FROM notification_registrations";
            using var rows = read.ExecuteReader();
            while (rows.Read())
                registrations.Add(new RegistrationEntry(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3)));
            return registrations;
        }

        /// <summary>One registration of the ledger, as it is stored.</summary>
        private static RegistrationEntry? ReadRegistration(SqliteConnection db, SqliteTransaction transaction, string executionId, string owner)
        {
            using var read = db.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT execution_id,owner,state,expected FROM notification_registrations WHERE execution_id=@execution AND owner=@owner";
            read.Parameters.AddWithValue("@execution", executionId);
            read.Parameters.AddWithValue("@owner", owner);
            using var rows = read.ExecuteReader();
            return rows.Read()
                ? new RegistrationEntry(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3))
                : null;
        }

        /// <summary>The expected notification set, or null when its JSON or required fields are invalid.</summary>
        private static List<ExpectedNotification>? Parse(string expected)
        {
            try
            {
                var notifiers = JsonSerializer.Deserialize<List<ExpectedNotification>>(expected);
                return notifiers is null || notifiers.Count > NotificationLimits.MaximumOutcomes ||
                    notifiers.Any(notifier => !ValidExpected(notifier))
                    ? null : notifiers;
            }
            catch (JsonException) { return null; }
        }

        private static bool ValidExpected(ExpectedNotification? notifier)
        {
            if (notifier is null || !NotificationConfigurationReader.IsMechanismName(notifier.Mechanism) ||
                notifier.Identity is not { Length: > 0 and <= 64 }) return false;
            if (notifier.Identity is not ("notify" or "abort"))
            {
                var parts = notifier.Identity.Split('.');
                if (parts.Length != 2 || parts[0] is not ("entries" or "task" or "abort") ||
                    !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out int ordinal) || ordinal < 0 || ordinal >= NotificationLimits.MaximumNotifiersPerSection) return false;
            }
            return notifier.EntryId is null || notifier.EntryId is { Length: > 1 and <= 4 } entry && entry[0] == 'E' && entry[1] != '0' &&
                int.TryParse(entry.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out int number) && number is > 0 and <= NotificationLimits.MaximumEntriesPerExecution;
        }

        /// <summary>Marks the registration of an execution as interrupted.</summary>
        private static void MarkInterrupted(SqliteConnection db, SqliteTransaction transaction, string executionId, string owner, bool clearExpected = false)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO notification_registrations(execution_id,owner,state,expected,updated)
                VALUES(@execution,@owner,@state,'[]',@updated)
                ON CONFLICT(execution_id,owner) DO UPDATE SET state=excluded.state,updated=excluded.updated,
                    expected=CASE WHEN @clear THEN '[]' ELSE notification_registrations.expected END
                """;
            command.Parameters.AddWithValue("@execution", executionId);
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@state", RegistrationStates.Interrupted);
            command.Parameters.AddWithValue("@clear", clearExpected);
            command.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }

        /// <summary>The states of the durable registration of the notifications of an execution.</summary>
        private static class RegistrationStates
        {
            /// <summary>The registration of the notifications was opened and is not finished.</summary>
            public const string Pending = "pending";
            /// <summary>The complete expected set of the notifications is registered.</summary>
            public const string Registered = "registered";
            /// <summary>The registration of the notifications was interrupted.</summary>
            public const string Interrupted = "interrupted";
            /// <summary>The stable diagnostic of an interrupted registration.</summary>
            public const string InterruptedCode = "notification-registration-interrupted";
            /// <summary>
            /// The identity of the report of an interrupted registration. The notifiers of the
            /// execution are unknown, because the process stopped before their expected set was
            /// written.
            /// </summary>
            public const string InterruptedIdentity = "notify";
        }

        private SqliteConnection Open()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var db = new SqliteConnection(connectionString);
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON";
            cmd.ExecuteNonQuery();
            return db;
        }

        public string Identity(string value) => Identity(key, value);
        private static string Identity(byte[] key, string value) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)));
        /// <summary>The identity of the ledger that holds this key.</summary>
        internal static string LedgerIdOf(byte[] key) => "L" + Identity(key, "native-release-events")[..16];
        public void Save(string owner, ExecutionRecord record)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO executions(id,owner,body,started) VALUES(@id,@owner,@body,@started) ON CONFLICT(id) DO UPDATE SET body=excluded.body WHERE executions.owner=excluded.owner";
            cmd.Parameters.AddWithValue("@id", record.Id);
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.Parameters.AddWithValue("@body", JsonSerializer.Serialize(record));
            cmd.Parameters.AddWithValue("@started", record.StartedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Completes one execution and registers the complete expected notification set in one
        /// transaction.
        /// <para>
        /// The receipt and the registration of the notifications are durable together. A
        /// completed execution therefore always carries the complete set of its registered
        /// notifications, and a registration is never partial: a process that stops between the
        /// completion of the execution and the registration of the notifications cannot leave a
        /// completed execution behind without them.
        /// </para>
        /// </summary>
        public void Complete(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents) =>
            Write(owner, record, intents, NotificationAttempt.PendingStatus, null, RegistrationStates.Registered);

        /// <summary>
        /// Completes one execution whose notification registration could not be written. The
        /// receipt is durable and every notifier of the expected set is reported as interrupted,
        /// so the interruption of the registration is explicit and no missing notification is
        /// ever read as a delivery.
        /// </summary>
        public void CompleteWithInterruptedRegistration(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents) =>
            Write(owner, record, intents, NotificationAttempt.InterruptedStatus, RegistrationStates.InterruptedCode, RegistrationStates.Interrupted);

        /// <summary>
        /// Writes the receipt, the registration of the expected notifications and the state of
        /// every notifier of that set in one transaction.
        /// </summary>
        private void Write(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents,
            string status, string? code, string state)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using (var receipt = db.CreateCommand())
            {
                receipt.Transaction = tx;
                receipt.CommandText = "INSERT INTO executions(id,owner,body,started) VALUES(@id,@owner,@body,@started) ON CONFLICT(id) DO UPDATE SET body=excluded.body WHERE executions.owner=excluded.owner";
                receipt.Parameters.AddWithValue("@id", record.Id);
                receipt.Parameters.AddWithValue("@owner", owner);
                receipt.Parameters.AddWithValue("@body", JsonSerializer.Serialize(record));
                receipt.Parameters.AddWithValue("@started", record.StartedAt.ToString("O"));
                receipt.ExecuteNonQuery();
            }
            using (var registration = db.CreateCommand())
            {
                registration.Transaction = tx;
                registration.CommandText = """
                    INSERT INTO notification_registrations(execution_id,owner,state,expected,updated)
                    VALUES(@execution,@owner,@state,@expected,@updated)
                    ON CONFLICT(execution_id,owner) DO UPDATE SET state=excluded.state,expected=excluded.expected,updated=excluded.updated
                    """;
                registration.Parameters.AddWithValue("@execution", record.Id);
                registration.Parameters.AddWithValue("@owner", owner);
                registration.Parameters.AddWithValue("@state", state);
                registration.Parameters.AddWithValue("@expected", Expected(intents));
                registration.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToString("O"));
                registration.ExecuteNonQuery();
            }
            foreach (NotificationIntent intent in intents)
            {
                using var attempt = db.CreateCommand();
                attempt.Transaction = tx;
                attempt.CommandText = """
                    INSERT INTO notification_attempts(execution_id,owner,identity,entry_id,mechanism,status,code,detail,started,finished)
                    VALUES(@execution,@owner,@identity,@entry,@mechanism,@status,@code,NULL,@started,@finished)
                    ON CONFLICT(execution_id,identity,entry_id) DO UPDATE SET status=excluded.status,code=excluded.code,detail=excluded.detail,finished=excluded.finished
                    WHERE notification_attempts.owner=excluded.owner
                    """;
                attempt.Parameters.AddWithValue("@execution", intent.ExecutionId);
                attempt.Parameters.AddWithValue("@owner", owner);
                attempt.Parameters.AddWithValue("@identity", intent.Identity);
                attempt.Parameters.AddWithValue("@entry", intent.EntryId ?? "");
                attempt.Parameters.AddWithValue("@mechanism", intent.Mechanism);
                attempt.Parameters.AddWithValue("@status", status);
                attempt.Parameters.AddWithValue("@code", (object?)code ?? DBNull.Value);
                attempt.Parameters.AddWithValue("@started", intent.CreatedAt.ToString("O"));
                attempt.Parameters.AddWithValue("@finished", status == NotificationAttempt.PendingStatus ? (object)DBNull.Value : DateTimeOffset.UtcNow.ToString("O"));
                attempt.ExecuteNonQuery();
            }
            tx.Commit();
        }

        /// <summary>The expected notification set of one execution, as it is stored in the ledger.</summary>
        private static string Expected(IReadOnlyList<NotificationIntent> intents) =>
            JsonSerializer.Serialize(intents.Select(intent =>
                new ExpectedNotification(intent.Identity, intent.Mechanism, intent.EntryId)));

        /// <summary>
        /// The durable registration of the notifications of one execution, or null when the
        /// execution never opened one.
        /// </summary>
        public NotificationRegistration? Registration(string owner, string executionId)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT state,expected FROM notification_registrations WHERE execution_id=@execution AND owner=@owner";
            cmd.Parameters.AddWithValue("@execution", executionId);
            cmd.Parameters.AddWithValue("@owner", owner);
            string state, expected;
            using (var rows = cmd.ExecuteReader())
            {
                if (!rows.Read()) return null;
                state = rows.GetString(0);
                expected = rows.GetString(1);
            }
            List<ExpectedNotification> notifiers = Parse(expected) ?? [];
            return new NotificationRegistration(state,
                [.. notifiers.Select(notifier => notifier.EntryId is { Length: > 0 } entry
                    ? notifier.Identity + ":" + entry : notifier.Identity)]);
        }

        /// <summary>One notifier of the expected notification set of an execution.</summary>
        private sealed record ExpectedNotification(string Identity, string Mechanism, string? EntryId);

        /// <summary>One registration of the notifications of an execution, as it is stored.</summary>
        private sealed record RegistrationEntry(string ExecutionId, string Owner, string State, string Expected);

        public ExecutionRecord? Get(string owner, string id)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT body FROM executions WHERE id=@id AND owner=@owner";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@owner", owner);
            return cmd.ExecuteScalar() is string json ? Overlay(owner, JsonSerializer.Deserialize<ExecutionRecord>(json)!) : null;
        }

        /// <summary>Newest first. The native ledger is the only source of execution history.</summary>
        public ExecutionRecord[] List(string owner) => Query(owner, new ExecutionHistoryFilter(), 1, 50).Items;

        public ExecutionHistoryPage Query(string owner, ExecutionHistoryFilter filter, int page, int perPage)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            // Bounded scan of this owner's own rows only.
            cmd.CommandText = "SELECT body FROM executions WHERE owner=@owner ORDER BY started DESC, id DESC LIMIT @scan";
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.Parameters.AddWithValue("@scan", MaximumScan);
            var records = new List<ExecutionRecord>();
            using (var rows = cmd.ExecuteReader())
                while (rows.Read())
                    records.Add(Overlay(owner, JsonSerializer.Deserialize<ExecutionRecord>(rows.GetString(0))!));
            bool truncated = records.Count >= MaximumScan;
            // Deterministic order: newest first, identifier breaks ties.
            records.Sort((a, b) =>
            {
                int byTime = b.StartedAt.UtcDateTime.CompareTo(a.StartedAt.UtcDateTime);
                return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
            });
            var matched = records.Where(record => Matches(record, filter)).ToArray();
            int size = Math.Clamp(perPage, 1, 100);
            int current = Math.Max(page, 1);
            long offset = (long)(current - 1) * size;
            var items = offset >= matched.Length ? Array.Empty<ExecutionRecord>() : matched.Skip((int)offset).Take(size).ToArray();
            return new(items, matched.Length, current, size, truncated);
        }

        private static bool Matches(ExecutionRecord record, ExecutionHistoryFilter filter)
        {
            if (filter.Task is { Length: > 0 } && !string.Equals(record.Task, filter.Task, StringComparison.Ordinal))
                return false;
            if (filter.From is not null || filter.To is not null)
            {
                var day = DateOnly.FromDateTime(record.StartedAt.UtcDateTime);
                if (filter.From is { } start && day < start) return false;
                if (filter.To is { } end && day > end) return false;
            }
            // "failed" selects records with a failed entry; the other values are entry decisions.
            if (filter.Decision is { Length: > 0 } && !record.Entries.Any(entry => string.Equals(entry.Decision, filter.Decision, StringComparison.Ordinal) || filter.Decision == "failed" && entry.Status == "failed"))
                return false;
            if (filter.Status is { Length: > 0 } && !string.Equals(record.Status, filter.Status, StringComparison.Ordinal))
                return false;
            if (filter.Origin is { Length: > 0 } && !string.Equals(record.Origin, filter.Origin, StringComparison.Ordinal))
                return false;
            return true;
        }

        public bool HasIdentity(string identity)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            // A claim can be all that holds an identity once the reservation beside it is released.
            cmd.CommandText = "SELECT 1 FROM submission_reservations WHERE identity=@identity " +
                "UNION ALL SELECT 1 FROM episode_proper_claims WHERE identity=@identity LIMIT 1";
            cmd.Parameters.AddWithValue("@identity", identity);
            return cmd.ExecuteScalar() is not null;
        }

        public bool Reserve(string[] identities, string executionId, string entryId, string hash, string endpoint,
            SubmissionIntent? intent = null)
        {
            // Nothing is reserved on stores that cannot be shown to belong together.
            if (Safety?.Refusal() is { } unsafely) throw new ExecutionProblem(unsafely, 409, definitelyNotSubmitted: true);
            using var mutation = Mutation();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            if (HasIntent(db, tx, executionId, entryId))
                return false;
            // Decided in the transaction that takes the reservation: a plan made earlier
            // cannot stand in for it.
            var held = identities.Distinct().Where(identity => IsHeld(db, tx, identity)).ToArray();
            if (held.Length > 0 && Refusal(db, tx, held, intent) is not null)
                return false;
            foreach (var identity in identities.Distinct())
            {
                if (held.Contains(identity))
                {
                    // The earlier reservation is neither replaced nor removed.
                    InsertClaim(db, tx, identity, executionId, entryId);
                    continue;
                }
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO submission_reservations VALUES(@identity,@execution,@entry,@hash,@endpoint)";
                cmd.Parameters.AddWithValue("@identity", identity);
                cmd.Parameters.AddWithValue("@execution", executionId);
                cmd.Parameters.AddWithValue("@entry", entryId);
                cmd.Parameters.AddWithValue("@hash", hash);
                cmd.Parameters.AddWithValue("@endpoint", endpoint);
                if (cmd.ExecuteNonQuery() != 1)
                    return false;
            }

            if (intent is not null)
            {
                InsertIntent(db, tx, intent, executionId, entryId, endpoint, hash);
            }
            tx.Commit();
            return true;
        }

        public void Release(string[] identities, string executionId, string entryId)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            DeleteReservations(db, tx, identities, executionId, entryId);
            tx.Commit();
        }

        private static void DeleteReservations(SqliteConnection db, SqliteTransaction tx, string[] identities,
            string executionId, string entryId)
        {
            foreach (var identity in identities)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM submission_reservations WHERE identity=@id AND execution_id=@execution AND entry_id=@entry;" +
                    "DELETE FROM episode_proper_claims WHERE identity=@id AND execution_id=@execution AND entry_id=@entry";
                cmd.Parameters.AddWithValue("@id", identity);
                cmd.Parameters.AddWithValue("@execution", executionId);
                cmd.Parameters.AddWithValue("@entry", entryId);
                cmd.ExecuteNonQuery();
            }
        }

        public string? Endpoint(string executionId, string entryId)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT endpoint FROM submission_reservations WHERE execution_id=@execution AND entry_id=@entry LIMIT 1";
            cmd.Parameters.AddWithValue("@execution", executionId);
            cmd.Parameters.AddWithValue("@entry", entryId);
            return cmd.ExecuteScalar() as string;
        }

        /// <summary>
        /// Stores the match keys of one receipt entry next to the receipt. They let the native state
        /// be rebuilt after a restart without keeping them in the public execution record.
        /// </summary>
        public void SaveStateKeys(string owner, string executionId, string entryId, string[] keys)
        {
            using var mutation = Mutation();
            if (keys.Length == 0) return;
            using var db = Open();
            using var cmd = db.CreateCommand();
            // The receipt must exist and belong to the owner before its keys are stored.
            cmd.CommandText = "INSERT INTO execution_state_keys(execution_id,entry_id,keys) SELECT @execution,@entry,@keys WHERE EXISTS(SELECT 1 FROM executions WHERE id=@execution AND owner=@owner) ON CONFLICT(execution_id,entry_id) DO UPDATE SET keys=excluded.keys";
            cmd.Parameters.AddWithValue("@execution", executionId);
            cmd.Parameters.AddWithValue("@entry", entryId);
            cmd.Parameters.AddWithValue("@keys", string.Join(' ', keys));
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.ExecuteNonQuery();
        }

        /// <summary>The stored match keys of one receipt entry, or null when none were stored.</summary>
        public string[]? StateKeys(string owner, string executionId, string entryId)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT k.keys FROM execution_state_keys k JOIN (SELECT id,owner FROM executions UNION ALL SELECT id,owner FROM execution_safety_receipts) e ON e.id=k.execution_id WHERE k.execution_id=@execution AND k.entry_id=@entry AND e.owner=@owner LIMIT 1";
            cmd.Parameters.AddWithValue("@execution", executionId);
            cmd.Parameters.AddWithValue("@entry", entryId);
            cmd.Parameters.AddWithValue("@owner", owner);
            if (cmd.ExecuteScalar() is not string keys || keys.Length == 0) return null;
            return keys.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// Persists the intent of one notifier. The intent is persisted before the notifier is
        /// contacted, so a process that stops during the delivery leaves a trace of the attempt.
        /// The row of an attempt is written once and updated afterwards, so the order of the
        /// attempts never changes.
        /// </summary>
        public void SaveIntent(string owner, NotificationIntent intent)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO notification_attempts(execution_id,owner,identity,entry_id,mechanism,status,code,detail,started,finished)
                VALUES(@execution,@owner,@identity,@entry,@mechanism,'pending',NULL,NULL,@started,NULL)
                ON CONFLICT(execution_id,identity,entry_id) DO UPDATE SET status='pending',code=NULL,detail=NULL,finished=NULL
                WHERE notification_attempts.owner=excluded.owner
                """;
            cmd.Parameters.AddWithValue("@execution", intent.ExecutionId);
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.Parameters.AddWithValue("@identity", intent.Identity);
            cmd.Parameters.AddWithValue("@entry", intent.EntryId ?? "");
            cmd.Parameters.AddWithValue("@mechanism", intent.Mechanism);
            cmd.Parameters.AddWithValue("@started", intent.CreatedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Persists the state of one attempt. The state is written before the notifier is
        /// contacted and again when its outcome is known. An outcome that was not persisted is
        /// never reported: the attempt stays <c>in-progress</c> and is reported as interrupted.
        /// </summary>
        public void SaveAttempt(string owner, NotificationAttempt attempt)
        {
            using var mutation = Mutation();
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO notification_attempts(execution_id,owner,identity,entry_id,mechanism,status,code,detail,started,finished)
                VALUES(@execution,@owner,@identity,@entry,@mechanism,@status,@code,@detail,@started,@finished)
                ON CONFLICT(execution_id,identity,entry_id) DO UPDATE SET status=excluded.status,code=excluded.code,detail=excluded.detail,finished=excluded.finished
                WHERE notification_attempts.owner=excluded.owner
                """;
            cmd.Parameters.AddWithValue("@execution", attempt.ExecutionId);
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.Parameters.AddWithValue("@identity", attempt.Identity);
            cmd.Parameters.AddWithValue("@entry", attempt.EntryId ?? "");
            cmd.Parameters.AddWithValue("@mechanism", attempt.Mechanism);
            cmd.Parameters.AddWithValue("@status", attempt.Status);
            cmd.Parameters.AddWithValue("@code", (object?)attempt.Code ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@detail", (object?)attempt.Detail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@started", (attempt.StartedAt == default ? DateTimeOffset.UtcNow : attempt.StartedAt).ToString("O"));
            cmd.Parameters.AddWithValue("@finished", attempt.FinishedAt is { } finished ? finished.ToString("O") : (object)DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// The durable attempts of one execution, in the order they were planned. The ledger is
        /// the only source of truth of a reported outcome.
        /// </summary>
        public NotificationAttempt[] Attempts(string owner, string executionId)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT identity,mechanism,status,code,detail,entry_id,started,finished FROM notification_attempts WHERE owner=@owner AND execution_id=@execution ORDER BY started, rowid";
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.Parameters.AddWithValue("@execution", executionId);
            var attempts = new List<NotificationAttempt>();
            try
            {
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                    attempts.Add(new NotificationAttempt(executionId, rows.GetString(0), rows.GetString(1),
                        rows.GetString(5) is { Length: > 0 } entry ? entry : null, rows.GetString(2),
                        rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                        Started(rows.GetString(6)), rows.IsDBNull(7) ? null : Started(rows.GetString(7))));
            }
            catch (SqliteException) when (!TableExists(db, "notification_attempts"))
            {
                // A ledger that was created before the notification ledger existed has no
                // attempts. The receipt of such an execution keeps its own outcomes.
                return [];
            }
            return [.. attempts];
        }

        /// <summary>
        /// Rebuilds the outcomes of a receipt from the durable ledger. The ledger is the only
        /// source of truth of a reported outcome: an attempt that was interrupted is reported as
        /// interrupted and never as delivered or as definitely failed.
        /// </summary>
        private ExecutionRecord Overlay(string owner, ExecutionRecord record)
        {
            NotificationAttempt[] attempts = Attempts(owner, record.Id);
            if (attempts.Length == 0) return record;
            return record with
            {
                Notifications = [.. attempts.Select(attempt => new NotificationDelivery(attempt.Identity,
                    attempt.Mechanism, NotificationOutcomeStatus.From(attempt.Status), attempt.Code, attempt.Detail,
                    string.IsNullOrEmpty(attempt.EntryId) ? null : attempt.EntryId))]
            };
        }

        private static DateTimeOffset Started(string value) =>
            DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTimeOffset.UtcNow;

        private static bool TableExists(SqliteConnection db, string name)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name";
            cmd.Parameters.AddWithValue("@name", name);
            return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
    }
}
