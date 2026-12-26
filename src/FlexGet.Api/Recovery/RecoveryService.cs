using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery
{
    internal sealed class RecoveryProblem(string code, int status = 409) : Exception(code)
    {
        internal int Status => status;
    }

    /// <param name="Revision">The revision of the conflict the operator reviewed.</param>
    /// <param name="RequestId">Chosen by the caller: repeating it repeats nothing.</param>
    /// <param name="Series">The native series of an attributed manual addition.</param>
    /// <param name="Supersedes">The decision this one replaces.</param>
    internal sealed record RecoveryRequest(string Key, string Revision, string Disposition, string Reason, string RequestId,
        bool Confirm, string? Series = null, string? Supersedes = null);

    internal sealed record DispositionView(string Id, string Type, string Key, string Disposition, string Reason, string Operator,
        string Revision, string? Supersedes, bool Superseded, DateTimeOffset Created, string State, JsonElement Evidence);

    /// <summary>
    /// Review of conflicts and the explicit decisions about them. Nothing runs on its own, no
    /// historical record is changed, the Python database is only read, and nothing is ever
    /// sent to Transmission: the one call is a read of whether a torrent is there.
    /// </summary>
    internal sealed partial class RecoveryService(NativeStateStore state, IExecutionHistoryStore history, ImportedSources sources,
        SeriesImportService imports, ExecutionReconciliationService reconciliation, ITransmissionClient client,
        IConfiguration configuration, ExecutionGate gate, ReleaseEvents releaseEvents, TimeProvider clock, ILogger<RecoveryService> logger,
        Authority.StorePairing pairing)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private IRecoveryLedger Ledger => history as IRecoveryLedger ?? throw new RecoveryProblem("recovery-unavailable", 503);

        /// <summary>The digest of the active source file, read under its lease.</summary>
        private string? SourceFingerprint(CancellationToken cancellation)
        {
            try
            {
                using var lease = sources.Acquire();
                if (lease.DatabasePath is null || !File.Exists(lease.DatabasePath)) return null;
                using var file = File.OpenRead(lease.DatabasePath);
                if (file.Length > ImportedSources.MaxDatabaseBytes) return null;
                cancellation.ThrowIfCancellationRequested();
                return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
        }

        internal Inventory Inventory(string owner, CancellationToken cancellation) =>
            ConflictInventory.Read(state, Ledger, history, owner, SourceFingerprint(cancellation),
                () => GenerationDifferences.Extract(sources, cancellation), cancellation);

        internal IReadOnlyList<DispositionView> Dispositions(string owner, CancellationToken cancellation)
        {
            var all = Ledger.Dispositions(owner);
            var superseded = all.Select(d => d.Supersedes).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
            var events = state.ReleaseEventIds(owner, Ledger.ReleaseLedgerId);
            var intents = Ledger.SubmissionIntents(owner).ToDictionary(i => ConflictKeys.Uncertain(i.ExecutionId, i.EntryId), StringComparer.Ordinal);
            return all.Reverse().Select(d =>
            {
                cancellation.ThrowIfCancellationRequested();
                // Complete only when every effect outside the ledger is established.
                var standing = Standing(state, owner, all, d, cancellation);
                // Complete only when every effect outside the ledger is established.
                if (d.Type == "uncertain-submission")
                    standing = intents.TryGetValue(d.Key, out var intent) && ReleaseEvents.Outcome(intent) is { } fact &&
                        events.Contains(NativeStateStore.ReleaseEventId(Ledger.ReleaseLedgerId, fact))
                        || intent is { ConfiguredSeries: null, CanonicalSeries: null, Kind: "task" } ? "complete" : "pending-projection";
                return new DispositionView(d.Id, d.Type, d.Key, d.Disposition, d.Reason, d.Operator, d.Revision, d.Supersedes,
                    superseded.Contains(d.Id), d.Created, standing,
                    JsonDocument.Parse(d.Evidence).RootElement.Clone());
            }).ToArray();
        }

        /// <summary>What a decision would change, for each decision a conflict allows.</summary>
        internal static string[] Consequences(string type, string disposition, Restoration? restoration = null) => (type, disposition) switch
        {
            ("uncertain-submission", "happened") when restoration is not null => restoration.Contradicts
                ? ["counts-as-downloaded", "protection-restored-without-replacing-another-holder",
                    "records-a-contradiction-with-later-submissions", "the-series-stays-blocked-for-native-history"]
                : ["counts-as-downloaded", "protection-restored", "never-sent-again"],
            ("uncertain-submission", "happened") => ["counts-as-downloaded", "reservation-kept", "never-sent-again"],
            ("uncertain-submission", "not-happened") => ["releases-only-this-submissions-reservation-and-claims",
                "earlier-holders-kept", "a-later-run-may-submit-the-release", "nothing-is-retried-automatically", "cannot-be-undone-to-free-it-again"],
            ("source-generation", _) => ["archives-all-imported-history-of-this-owner", "every-series-pending-until-the-next-import",
                "old-generation-kept", "cannot-be-undone"],
            ("manual-submission", "unrelated") => ["attestation-not-proof", "stops-withholding-every-series"],
            ("manual-submission", "attributed") => ["attestation-not-proof", "withholds-that-series-only", "no-position-established"],
            (_, ConflictInventory.Revoke) => ["the-conflict-withholds-again"],
            _ => ["attestation-not-proof", "no-position-established", "stops-withholding"]
        };

        /// <summary>Lets a test interrupt an effect. Unused by the application.</summary>
        internal Action<string>? Observe { get; set; }

        internal async Task<RecoveryDisposition> Decide(string owner, string operatorId, RecoveryRequest request, CancellationToken cancellation)
        {
            Validate(request);
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                new[] { request.Key, request.Revision, request.Disposition, request.Reason, request.Series ?? "", request.Supersedes ?? "" }))));
            // No execution and no import runs while a decision is made, so what was reviewed
            // cannot change under it, and two decisions are made one after the other.
            if (!await gate.Semaphore.WaitAsync(0, cancellation)) throw new RecoveryProblem("execution-busy");
            try
            {
                using var ownership = history.AcquireExecutionLease();
                using var turn = imports.TryHold(owner) ?? throw new RecoveryProblem("series-import-busy");
                if (Ledger.Dispositions(owner).FirstOrDefault(d => d.RequestId == request.RequestId) is { } existing)
                    return existing.RequestDigest == digest ? existing : throw new RecoveryProblem("recovery-request-reused");
                // A decision can release submission protection; on stores that do not belong
                // together nothing is decided. Reading the conflicts stays available.
                RequirePairing();

                var inventory = Inventory(owner, cancellation);
                var conflict = inventory.Conflicts.FirstOrDefault(c => c.Key == request.Key)
                    ?? throw new RecoveryProblem("recovery-conflict-unknown", 404);
                if (conflict.Revision != request.Revision) throw new RecoveryProblem("recovery-evidence-stale");
                if (!conflict.Options.Contains(request.Disposition)) throw new RecoveryProblem("recovery-disposition-not-allowed", 422);
                var current = conflict.Disposition;
                if (request.Supersedes is not null && request.Supersedes != current?.Id) throw new RecoveryProblem("recovery-superseded-not-current");
                if (conflict.Resolved && request.Supersedes is null) throw new RecoveryProblem("recovery-already-resolved");

                var series = request.Disposition == "attributed"
                    ? state.GetSeries(owner, request.Series ?? "", cancellation)?.Id ?? throw new RecoveryProblem("recovery-series-unknown", 422)
                    : null;
                // Retiring a generation would change the protected baseline of a frozen series.
                if (conflict.Type == "source-generation" && request.Disposition == "accept-new-generation" && state.FrozenSeries(owner).Count > 0)
                    throw new RecoveryProblem("recovery-series-frozen");
                // Only a retirement has an effect outside the ledger still to be made.
                var applied = conflict.Type != "source-generation" || request.Disposition != "accept-new-generation";
                var evidence = JsonSerializer.Serialize(conflict.Evidence, Json);
                var disposition = new RecoveryDisposition("RD" + Guid.NewGuid().ToString("N"), owner, operatorId, conflict.Type,
                    conflict.Key, JsonSerializer.Serialize(new { series = series ?? conflict.Series, conflict.SeriesName, conflict.Episode }, Json),
                    evidence, conflict.Revision, request.Disposition, request.Reason, request.RequestId, digest, request.Supersedes,
                    clock.GetUtcNow(), applied);
                {
                    state.FenceBaselines(owner, "recovery-review-required");
                    try
                    {
                        if (conflict.Type == "uncertain-submission") await Recover(owner, disposition, cancellation);
                        else Ledger.RecordDisposition(disposition);
                    }
                    catch (InvalidOperationException e) when (e.Message.StartsWith("recovery-", StringComparison.Ordinal) ||
                        e.Message.StartsWith("disposition-", StringComparison.Ordinal))
                    { throw new RecoveryProblem(e.Message); }
                    if (!applied) Apply(owner, disposition.Id);
                }
                Observability.OperationalLog.Write(logger, Observability.OperationalEvents.RecoveryRecorded,
                    ("ReasonCode", disposition.Type), ("Outcome", disposition.Disposition));
                return Ledger.Dispositions(owner).Single(d => d.Id == disposition.Id);
            }
            finally { gate.Semaphore.Release(); }
        }

        /// <summary>
        /// Makes the effects of a recorded decision outside the ledger that are not made yet.
        /// Repeating it changes nothing. The ledger record is what is authoritative.
        /// </summary>
        private void RequirePairing()
        {
            // The pairing itself (S2A): per-series authority an earlier build left is not a
            // pairing mismatch, and the decisions that concern it refuse for what it is.
            if (pairing.Verify() is { Paired: false }) throw new RecoveryProblem("database-pairing-mismatch");
        }

        internal void Apply(string owner, string id)
        {
            RequirePairing();
            var all = Ledger.Dispositions(owner);
            var disposition = all.FirstOrDefault(d => d.Id == id)
                ?? throw new RecoveryProblem("recovery-disposition-unknown", 404);
            try
            {
                if (disposition.Type == "source-generation")
                {
                    // Only a retirement that was decided and not since replaced is made. A
                    // revocation, above all, retires nothing.
                    if (disposition.Disposition != "accept-new-generation") return;
                    if (all.Last(d => d.Key == disposition.Key).Id != disposition.Id)
                        throw new RecoveryProblem("recovery-disposition-replaced");
                    state.RetireSourceGeneration(owner, disposition.Key[(disposition.Key.IndexOf(':') + 1)..], disposition.Id,
                        ReviewedScope(disposition), () => Observe?.Invoke("before-retirement-commit"));
                    Observe?.Invoke("retired-before-applied");
                    Ledger.MarkApplied(owner, id);
                }
                else releaseEvents.Project(owner);
            }
            catch (InvalidOperationException e) when (e.Message == "source-generation-changed-since-review")
            { throw new RecoveryProblem("recovery-scope-changed"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            {
                // Recorded and reported as pending; applying it again completes it.
                logger.LogWarning("A recovery decision is recorded but not yet applied: {ErrorType}.", e.GetType().Name);
            }
        }

        private static string ReviewedScope(RecoveryDisposition disposition) =>
            // A record without a reviewed scope cannot say what was agreed to.
            RecordedScope(disposition) ?? throw new RecoveryProblem("recovery-scope-changed");

        private static string? RecordedScope(RecoveryDisposition disposition)
        {
            using var evidence = JsonDocument.Parse(disposition.Evidence);
            return evidence.RootElement.TryGetProperty("scope", out var scope) && scope.TryGetProperty("digest", out var digest)
                ? digest.GetString() : null;
        }

        /// <summary>
        /// Where a decision with an effect outside the ledger stands: <c>complete</c>,
        /// <c>pending-projection</c> while the effect can still be made, <c>replaced</c> by a
        /// later decision, or <c>lapsed</c> because what was reviewed is no longer there. The
        /// last two are never made.
        /// </summary>
        internal static string Standing(NativeStateStore state, string owner, IReadOnlyList<RecoveryDisposition> all,
            RecoveryDisposition d, CancellationToken cancellation)
        {
            if (d.Applied || d.Type == "source-generation" && d.Disposition != "accept-new-generation") return "complete";
            if (all.Last(other => other.Key == d.Key).Id != d.Id) return "replaced";
            if (d.Type != "source-generation") return "pending-projection";
            // Retired and not yet recorded as applied: applying again records it.
            if (state.GenerationRetired(owner, d.Key[(d.Key.IndexOf(':') + 1)..])) return "pending-projection";
            return state.SourceGeneration(owner, cancellation)?.Id == d.Key[(d.Key.IndexOf(':') + 1)..]
                && RecordedScope(d) == state.PreviewRetirement(owner, cancellation).Digest ? "pending-projection" : "lapsed";
        }

        internal (IReadOnlyList<object> Items, int Total) Generations(string owner, int page, int perPage, CancellationToken cancellation)
        {
            var (items, total) = state.RetiredGenerations(owner, page, perPage, cancellation);
            var decisions = Ledger.Dispositions(owner).ToDictionary(d => d.Id, StringComparer.Ordinal);
            return ([.. items.Select(item =>
            {
                var decision = decisions.GetValueOrDefault(item.DispositionId);
                string? reviewed = null;
                if (decision is not null)
                {
                    using var evidence = JsonDocument.Parse(decision.Evidence);
                    if (evidence.RootElement.TryGetProperty("scope", out var scope)) reviewed = scope.GetProperty("digest").GetString();
                }
                return (object)new
                {
                    item.GenerationId, item.DispositionId, item.RetiredAt, item.Basis, item.Contradiction, item.SourceFingerprints,
                    affectedSeries = item.Series, item.Integrity, item.Tables, item.Digest,
                    decisionRecorded = decision is not null,
                    // The ledger holds what was reviewed, apart from the archive itself.
                    matchesReview = reviewed is null || item.Digest is null ? (bool?)null : reviewed == item.Digest
                };
            })], total);
        }

        internal async Task<IReadOnlyList<DispositionView>> Retry(string owner, string id, CancellationToken cancellation)
        {
            if (!await gate.Semaphore.WaitAsync(0, cancellation)) throw new RecoveryProblem("execution-busy");
            try
            {
                using var ownership = history.AcquireExecutionLease();
                using var turn = imports.TryHold(owner) ?? throw new RecoveryProblem("series-import-busy");
                Apply(owner, id);
                return Dispositions(owner, cancellation);
            }
            finally { gate.Semaphore.Release(); }
        }

        /// <summary>The operator's conclusion about an uncertain submission.</summary>
        private async Task Recover(string owner, RecoveryDisposition disposition, CancellationToken cancellation)
        {
            var intent = Ledger.SubmissionIntents(owner).FirstOrDefault(i => ConflictKeys.Uncertain(i.ExecutionId, i.EntryId) == disposition.Key)
                ?? throw new RecoveryProblem("recovery-conflict-unknown", 404);
            var record = history.Get(owner, intent.ExecutionId) ?? throw new RecoveryProblem("recovery-receipt-unavailable");
            var index = Array.FindIndex(record.Entries, e => e.Id == intent.EntryId);
            if (index < 0) throw new RecoveryProblem("recovery-receipt-unavailable");
            var happened = disposition.Disposition == "happened";
            if (!happened) await RequireAbsent(record, intent, cancellation);

            var entries = record.Entries.ToArray();
            // "blocked", never "failed": a failure would be remembered against the release.
            entries[index] = entries[index] with
            {
                Status = happened ? "already-present" : "blocked",
                Reason = happened ? "operator-attested-submitted" : "operator-attested-not-submitted"
            };
            record = record with
            {
                Entries = entries,
                Status = entries.Any(e => e.Status == "reconciliation-required") ? "reconciliation-required"
                    : entries.Any(e => e.Status is "failed" or "blocked") ? "partial" : "completed",
                FinishedAt = record.FinishedAt ?? clock.GetUtcNow()
            };
            Ledger.RecoverSubmission(disposition, intent.ExecutionId, intent.EntryId, happened, record);

            // As a reconciliation does: both can be repeated, and are on the next execution.
            if (happened)
                try { state.Remember(owner, record.Id, record.Task, entries[index], history.StateKeys(owner, record.Id, entries[index].Id)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException) { }
            releaseEvents.Project(owner);
        }

        /// <summary>
        /// A torrent that is not there proves nothing, but one that is there disproves "not
        /// sent". Without an answer from the same server nothing is released.
        /// </summary>
        private async Task RequireAbsent(ExecutionRecord record, StoredSubmissionIntent intent, CancellationToken cancellation)
        {
            TransmissionSubmissionTarget target;
            try
            {
                TransmissionSettings settings;
                try { settings = reconciliation.ReadSettings(record, cancellation); }
                catch (ExecutionProblem) { settings = TransmissionSettings.Read(configuration); }
                if (history.Identity(settings.Endpoint.GetLeftPart(UriPartial.Authority)) != intent.Endpoint)
                    throw new RecoveryProblem("transmission-target-changed", 422);
                target = new(settings);
            }
            catch (Exception e) when (e is ExecutionProblem or IOException or UnauthorizedAccessException)
            { throw new RecoveryProblem("recovery-transmission-unavailable", 503); }
            try
            {
                await client.Verify(target.Settings, cancellation);
                if (await client.Find(target.Settings, intent.Hash, cancellation) is not null)
                    throw new RecoveryProblem("recovery-torrent-present", 422);
            }
            catch (Exception e) when (e is ExecutionProblem or IOException or HttpRequestException or TimeoutException)
            { throw new RecoveryProblem("recovery-transmission-unavailable", 503); }
        }

        private sealed record TransmissionSubmissionTarget(TransmissionSettings Settings);

        private static void Validate(RecoveryRequest request)
        {
            if (!request.Confirm) throw new RecoveryProblem("recovery-confirmation-required", 400);
            if (request.Key is not { Length: > 0 and <= 512 } || request.Revision is null || !Hex().IsMatch(request.Revision) ||
                request.Disposition is not { Length: > 0 and <= 64 } || request.RequestId is null || !Identifier().IsMatch(request.RequestId) ||
                request.Reason is not { Length: > 0 and <= 512 } || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Any(char.IsControl) ||
                request.Series?.Length > 64 || request.Supersedes?.Length > 64)
                throw new RecoveryProblem("recovery-input-invalid", 400);
        }

        [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
        private static partial Regex Hex();
        [GeneratedRegex("^[A-Za-z0-9-]{8,64}$", RegexOptions.CultureInvariant)]
        private static partial Regex Identifier();
    }
}
