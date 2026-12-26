using FlexGet.Api.Simulation;

namespace FlexGet.Api.Execution
{
    public sealed class ExecutionGate
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> importing = new(StringComparer.Ordinal);

        internal SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>
        /// Takes an owner's import turn, or null when it is taken. An operator's import is the one
        /// change of imported history that does not wait for <see cref="Semaphore"/>, so whoever
        /// needs that history to stay what it was holds this turn as well. It never waits.
        /// </summary>
        internal IDisposable? TryHoldImport(string owner)
        {
            var turn = importing.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
            return turn.Wait(0) ? new Turn(turn) : null;
        }

        private sealed class Turn(SemaphoreSlim turn) : IDisposable { public void Dispose() => turn.Release(); }
    }

    /// <summary>Shared task/manual durable add boundary. Callers validate their own plans.</summary>
    public sealed class TransmissionSubmissionService(ITransmissionClient client, IExecutionHistoryStore history, IConfiguration configuration,
        ILogger<TransmissionSubmissionService>? logger = null)
    {
        private static bool Withheld(string reason) => reason.StartsWith("authority-", StringComparison.Ordinal) ||
            reason.StartsWith("database-pairing-", StringComparison.Ordinal) || reason == "series-authority-withheld" ||
            reason == "manual-add-restricted-by-authority" || reason.StartsWith("authority-freeze-", StringComparison.Ordinal);

        public string Endpoint(TransmissionSettings settings) => history.Identity(settings.Endpoint.GetLeftPart(UriPartial.Authority));
        public string HashIdentity(TransmissionSettings settings, string hash) => history.Identity(Endpoint(settings) + ":hash:" + hash);
        public ExecutionEntry Submit(string owner, ExecutionRecord record, int index, ITorrentPayload payload, TransmissionSettings settings, string[] additionalIdentities, Action beforeSend, CancellationToken cancellation, Action? beforeReserve = null,
            ReleaseIdentity? release = null, ProperClaim? proper = null)
        {
            using var activity = Observability.OperationalTelemetry.Start("submission", "transmission");
            long? sending = null;
            try { return SubmitCore(); }
            finally
            {
                // After the outcome is durable; it changes nothing of it.
                Operations.OperationalRecorder.Submission(logger, record, record.Entries[index], sending);
            }

            ExecutionEntry SubmitCore()
            {
            using var ownership = history.AcquireExecutionLease();
            var entry = record.Entries[index];
            string[] identities = [.. additionalIdentities, HashIdentity(settings, payload.Hash)];
            bool reserved = false, mutationStarted = false;
            void Set(ExecutionEntry value)
            {
                entry = value;
                record.Entries[index] = value;
            }
            void Save(ExecutionEntry value)
            {
                Set(value);
                history.Save(owner, record);
            }
            // The receipt and the intent say the same thing, or neither changes.
            void Settle(ExecutionEntry value, IntentOutcome outcome, string[]? released = null)
            {
                Set(value);
                history.SaveOutcome(owner, record, value.Id, outcome, released);
            }

            try
            {
                cancellation.ThrowIfCancellationRequested();
                var session = client.Verify(settings, cancellation).GetAwaiter().GetResult();
                // Complete candidate validation before acquiring any durable reservation.
                beforeReserve?.Invoke();
                // An installation that admits no acquisition for this owner reserves nothing (S2A).
                if ((history as ExecutionHistoryStore)?.InstallationAdmission(owner) is { } withheld)
                {
                    Save(entry with { Status = "blocked", Reason = withheld });
                    return entry;
                }
                SubmissionIntent intent = new(owner, record.Origin == "manual" ? "manual" : "task", release ?? new()) { Proper = proper };
                reserved = history.Reserve(identities, record.Id, entry.Id, payload.Hash, Endpoint(settings), intent);
                if (!reserved)
                {
                    Save(entry with { Status = "native-receipt-present", Reason = (history as IProperReservations)?.ReservationRefusal(identities, intent) ?? "durable-submission-reservation-present" });
                    return entry;
                }

                var existing = client.Find(settings, payload.Hash, cancellation).GetAwaiter().GetResult();
                if (existing is not null)
                {
                    Settle(entry with { Status = "already-present", Reason = "transmission-duplicate", TorrentId = existing.Id },
                        IntentOutcome.PresentBeforeAdd);
                    return entry;
                }

                beforeSend();
                if (!TransmissionSettings.Enabled(configuration))
                    throw new ExecutionProblem("execution-disabled", 403);
                // Durable before the add can start: from here an interruption is uncertain.
                Set(entry with { Status = "submitting", Reason = "submission-in-progress" });
                if (!history.BeginRemoteSubmission(owner, record, entry.Id, identities))
                {
                    // Nothing was sent. Nothing is released either: what is still reserved
                    // stays, and what another submission holds is not this one's to touch.
                    Settle(entry with { Status = "failed", Reason = "submission-reservation-incomplete" }, IntentOutcome.NotSubmitted);
                    return entry;
                }
                history.EnsureOwnership();
                mutationStarted = true;
                var adding = System.Diagnostics.Stopwatch.StartNew();
                TorrentSubmission added;
                try { added = client.Add(settings, payload, session, cancellation).GetAwaiter().GetResult(); }
                finally { sending = (long)adding.Elapsed.TotalMilliseconds; }
                // Transmission returned the torrent: handed off, even when a later option failed.
                Settle(entry with { Status = added.PostOptionsComplete ? added.Duplicate ? "already-present" : "submitted" : "reconciliation-required", Reason = added.PostOptionsComplete ? "transmission-confirmed" : "transmission-post-options-incomplete", TorrentId = added.Id },
                    added.Duplicate ? IntentOutcome.Duplicate : IntentOutcome.Added);
            }
            catch (Exception e) when (e is ExecutionProblem or SimulationProblem or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                bool uncertain = mutationStarted && !(e is ExecutionProblem { DefinitelyNotSubmitted: true });
                string reason = e is ExecutionProblem or SimulationProblem ? e.Message : e is OperationCanceledException ? "execution-cancelled" : "execution-source-unavailable";
                // A safety or authority refusal withholds; it is not a failure of the release,
                // which would be remembered and counted against it.
                var outcome = entry with { Status = uncertain ? "reconciliation-required" : Withheld(reason) ? "blocked" : "failed", Reason = reason };
                if (!reserved)
                    Save(outcome);
                else if (uncertain)
                    Settle(outcome, IntentOutcome.Uncertain);
                else
                    Settle(outcome, IntentOutcome.NotSubmitted, identities);
            }

            return entry;
        }
            }
    }
}
