using FlexGet.Api.Configuration;
using FlexGet.Api.State;
using FlexGet.ConfigurationPreview;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Execution
{
    /// <summary>Read-only resolution of uncertain task/manual adds; never retries a mutation.</summary>
    public sealed class ExecutionReconciliationService(ImportedSources sources, IConfiguration configuration, ITransmissionClient client, IExecutionHistoryStore history, ExecutionGate gate, NativeStateStore state, ReleaseEvents? releaseEvents = null)
    {
        private readonly SemaphoreSlim running = gate.Semaphore;
        private string Endpoint(TransmissionSettings settings) => history.Identity(settings.Endpoint.GetLeftPart(UriPartial.Authority));
        public async Task<ExecutionRecord> Reconcile(string owner, string id, CancellationToken cancellation)
        {
            if (!await running.WaitAsync(0, cancellation))
                throw new ExecutionProblem("execution-busy", 409);
            try
            {
                using var ownership = history.AcquireExecutionLease();
                var record = history.Get(owner, id) ?? throw new ExecutionProblem("execution-unavailable", 404);
                var settings = ReadSettings(record, cancellation);
                if (record.Origin == "manual" && record.ReconciliationTarget != history.Identity(settings.Endpoint.AbsoluteUri))
                    throw new ExecutionProblem("transmission-target-changed");
                await client.Verify(settings, cancellation);
                for (int i = 0; i < record.Entries.Length; i++)
                {
                    var entry = record.Entries[i];
                    if (entry.Status != "reconciliation-required" || entry.InfoHash is null)
                        continue;
                    if (history.Endpoint(id, entry.Id) != Endpoint(settings))
                        throw new ExecutionProblem("transmission-target-changed");
                    var found = await client.Find(settings, entry.InfoHash, cancellation);
                    if (found is not null && entry.Reason != "transmission-post-options-incomplete")
                    {
                        record.Entries[i] = entry with
                        {
                            Status = "already-present",
                            Reason = "transmission-reconciled-no-learning",
                            TorrentId = found.Id
                        };
                        history.SaveOutcome(owner, record, entry.Id, IntentOutcome.Reconciled);
                        // The torrent is in Transmission, so the episode is remembered exactly once.
                        Remember(owner, record, i);
                    }
                    // An absent hash or uncertain post-options stays unresolved; no automatic add or mutation.
                }

                record = record with
                {
                    Status = record.Entries.Any(e => e.Status == "reconciliation-required") ? "reconciliation-required" : "completed",
                    FinishedAt = DateTimeOffset.UtcNow
                };
                history.Save(owner, record);
                releaseEvents?.Project(owner);
                return record;
            }
            finally
            {
                running.Release();
            }
        }

        /// <summary>Completes the native state update of a reconciled submission. The store is idempotent.</summary>
        private void Remember(string owner, ExecutionRecord record, int index)
        {
            try { state.Remember(owner, record.Id, record.Task, record.Entries[index], history.StateKeys(owner, record.Id, record.Entries[index].Id)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            {
                // The receipt stays durable; the next execution replays the missing state.
            }
        }

        internal TransmissionSettings ReadSettings(ExecutionRecord record, CancellationToken cancellation)
        {
            if (record.Origin == "manual") return TransmissionSettings.Read(configuration);

            // Finish thread-affine source reads before awaiting the RPC client.
            using var lease = sources.Acquire();
            var yaml = File.ReadAllText(lease.ConfigurationPath
                ?? throw new ExecutionProblem("execution-sources-unavailable"));
            var tasks = ConfiguredTaskReader.ReadSnapshot(yaml);
            int index = tasks.ToList().FindIndex(task => task.Name == record.Task);
            if (index < 0) throw new ExecutionProblem("configured-task-not-found");
            var expanded = TaskPreviewReader.Select(yaml, "T" + (index + 1), cancellation)
                .Expansion.Configuration ?? throw new ExecutionProblem("execution-configuration-unsupported");
            return TransmissionSettings.Read(configuration, expanded);
        }

    }
}
