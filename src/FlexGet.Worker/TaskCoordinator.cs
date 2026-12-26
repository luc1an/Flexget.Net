using System.Collections.Concurrent;
using FlexGet.Core.Execution;

namespace FlexGet.Worker
{
    public sealed record TaskRunStatus(string TaskName, string State, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? Error);

    /// <summary>Serializes executions per task; different tasks may run concurrently.</summary>
    public sealed class TaskCoordinator
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, TaskRunStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
        private readonly TaskRunner _runner;

        public TaskCoordinator(TaskRunner runner) => _runner = runner;

        public IReadOnlyCollection<TaskRunStatus> GetStatuses() => _statuses.Values.ToArray();

        public async Task<TaskContext> ExecuteAsync(string taskName, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
            var gate = _locks.GetOrAdd(taskName, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException($"Task '{taskName}' is already running.");

            var started = DateTimeOffset.UtcNow;
            _statuses[taskName] = new(taskName, "Running", started, null, null);
            try
            {
                var result = await _runner.RunAsync(taskName, cancellationToken).ConfigureAwait(false);
                _statuses[taskName] = new(taskName, "Completed", started, DateTimeOffset.UtcNow, null);
                return result;
            }
            catch (OperationCanceledException)
            {
                _statuses[taskName] = new(taskName, "Cancelled", started, DateTimeOffset.UtcNow, null);
                throw;
            }
            catch (Exception ex)
            {
                _statuses[taskName] = new(taskName, "Failed", started, DateTimeOffset.UtcNow, ex.Message);
                throw;
            }
            finally { gate.Release(); }
        }
    }
}
