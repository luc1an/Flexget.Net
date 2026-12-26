using System.Collections.ObjectModel;
using System.Text.Json;
using FlexGet.Core.Execution;

namespace FlexGet.Simulation
{
    /// <summary>Deterministic bounded interpreter for synthetic plans. No executable plugin extensions.</summary>
    public sealed class TaskSimulator
    {
        public SimulationResult Run(SimulationPlan plan, CancellationToken cancellationToken = default, SimulationLimits? limits = null)
        {
            limits ??= new();
            var prepared = SimulationValidation.Prepare(plan, limits);
            return new RunState(limits, cancellationToken).Execute(prepared);
        }

        private sealed class Stop(SimulationStatus status) : Exception
        {
            internal SimulationStatus Status { get; } = status;
        }
        private sealed class PluginFailure(bool retryable) : Exception
        {
            internal bool Retryable { get; } = retryable;
        }
        private sealed record RuntimeEntry(int Id, Entry Value);

        private sealed class RunState(SimulationLimits limits, CancellationToken cancellationToken)
        {
            private List<RuntimeEntry> entries = [];
            private List<SimulationIntent> intents = [];
            private readonly List<ExecutionEvent> trace = [];
            private int steps;
            private int nextId = 1;
            private TaskPhase? phase;
            private SimulationPlugin? plugin;
            private int attempt;
            private int pluginSteps;

            internal SimulationResult Execute(SimulationPlan plan)
            {
                var status = SimulationStatus.Completed;
                try
                {
                    Record(TraceKind.RunStarted);
                    CheckCancellation();
                    foreach (var current in Enum.GetValues<TaskPhase>().Where(value => value != TaskPhase.Abort))
                    {
                        phase = current;
                        plugin = null;
                        attempt = 0;
                        Record(TraceKind.PhaseStarted);
                        if (current == TaskPhase.Exit)
                            foreach (var entry in entries)
                            {
                                CheckCancellation();
                                Record(TraceKind.EntryCompleted, entry.Id);
                            }
                        foreach (var handler in Ordered(plan, current)) ExecutePlugin(handler);
                        plugin = null;
                        attempt = 0;
                        Record(TraceKind.PhaseCompleted);
                    }
                    CheckCancellation();
                }
                catch (PluginFailure) { status = SimulationStatus.Failed; }
                catch (Stop stop) { status = stop.Status; }

                if (status is SimulationStatus.Failed or SimulationStatus.Aborted or SimulationStatus.TimedOut)
                {
                    phase = TaskPhase.Abort;
                    foreach (var handler in Ordered(plan, TaskPhase.Abort))
                    {
                        try { ExecutePlugin(handler, abortHandler: true); }
                        catch (PluginFailure) { TryRecordAbortFailure(); }
                        catch (Stop stop)
                        {
                            if (stop.Status is SimulationStatus.Cancelled or SimulationStatus.LimitExceeded)
                            {
                                status = stop.Status;
                                break;
                            }
                            TryRecordAbortFailure();
                        }
                    }
                }

                // One terminal slot is reserved even when the trace budget is exhausted.
                var terminal = status switch
                {
                    SimulationStatus.Completed => TraceKind.RunCompleted,
                    SimulationStatus.Aborted => TraceKind.RunAborted,
                    SimulationStatus.Cancelled => TraceKind.RunCancelled,
                    SimulationStatus.TimedOut => TraceKind.RunTimedOut,
                    SimulationStatus.LimitExceeded => TraceKind.RunLimitExceeded,
                    _ => TraceKind.RunFailed
                };
                trace.Add(new(trace.Count + 1, terminal));
                return new(status, Array.AsReadOnly(entries.Select(Snapshot).ToArray()),
                    Array.AsReadOnly(intents.ToArray()), Array.AsReadOnly(trace.ToArray()), steps);
            }

            private static IEnumerable<SimulationPlugin> Ordered(SimulationPlan plan, TaskPhase phase) => plan.Plugins
                .Select((value, index) => (value, index)).Where(item => item.value.Phase == phase)
                .OrderByDescending(item => item.value.Priority).ThenBy(item => item.index).Select(item => item.value);

            private void ExecutePlugin(SimulationPlugin handler, bool abortHandler = false)
            {
                plugin = handler;
                var savedEntries = entries.Select(Snapshot).ToArray();
                var savedIntents = intents.ToArray();
                var savedId = nextId;
                for (attempt = 1; ; attempt++)
                {
                    pluginSteps = 0;
                    try
                    {
                        CheckCancellation();
                        Record(TraceKind.PluginStarted);
                        foreach (var instruction in handler.Steps) ExecuteStep(instruction);
                        Record(TraceKind.PluginCompleted);
                        return;
                    }
                    catch (PluginFailure failure)
                    {
                        Restore(savedEntries, savedIntents, savedId);
                        Record(TraceKind.PluginFailed);
                        Record(TraceKind.AttemptRolledBack);
                        if (abortHandler || !failure.Retryable || attempt > handler.MaxRetries) throw;
                        Record(TraceKind.PluginRetry);
                    }
                    catch (Stop)
                    {
                        Restore(savedEntries, savedIntents, savedId);
                        if (trace.Count < limits.MaxTraceEvents - 1) Record(TraceKind.AttemptRolledBack);
                        throw;
                    }
                }
            }

            private void ExecuteStep(SimulationStep instruction)
            {
                Tick();
                switch (instruction.Action)
                {
                    case SimulationAction.NoOp: return;
                    case SimulationAction.Error:
                        if (attempt <= instruction.FailThroughAttempt) throw new PluginFailure(instruction.Retryable);
                        return;
                    case SimulationAction.Abort: throw new Stop(SimulationStatus.Aborted);
                    case SimulationAction.Cancel: throw new Stop(SimulationStatus.Cancelled);
                    case SimulationAction.Input:
                        if (entries.Count >= limits.MaxEntries) throw new Stop(SimulationStatus.LimitExceeded);
                        var entry = new Entry(instruction.Entry!.Title);
                        foreach (var field in instruction.Entry.Fields ?? new Dictionary<string, JsonElement>())
                            entry.SetField(field.Key, Scalar(field.Value));
                        entries.Add(new(nextId++, entry));
                        Record(TraceKind.EntryAdded, entries[^1].Id);
                        return;
                }
                // Budget every candidate, including nonmatches, and freeze selection
                // before decision changes can affect membership.
                var selected = new List<RuntimeEntry>();
                foreach (var candidate in entries)
                {
                    Tick();
                    if (Matches(candidate, instruction.Target)) selected.Add(candidate);
                }
                foreach (var item in selected)
                {
                    CheckCancellation();
                    var before = item.Value.State;
                    switch (instruction.Action)
                    {
                        case SimulationAction.Accept: item.Value.Accept(instruction.Reason); break;
                        case SimulationAction.Reject: item.Value.Reject(instruction.Reason); break;
                        case SimulationAction.Fail: item.Value.Fail(instruction.Reason); break;
                        case SimulationAction.SetField:
                            if (!item.Value.Fields.ContainsKey(instruction.Field!) && item.Value.Fields.Count >= 128) throw new Stop(SimulationStatus.LimitExceeded);
                            item.Value.SetField(instruction.Field!, Scalar(instruction.Value));
                            break;
                        case SimulationAction.RemoveField: item.Value.RemoveField(instruction.Field!); break;
                        case SimulationAction.PrefixTitle:
                            var title = instruction.Value.GetString() + item.Value.Title;
                            if (title.Length > limits.MaxTextLength) throw new Stop(SimulationStatus.LimitExceeded);
                            item.Value.SetField("title", title);
                            break;
                        case SimulationAction.Download:
                        case SimulationAction.Output:
                            if (item.Value.State != EntryState.Accepted) continue;
                            var intent = new SimulationIntent(instruction.Action, plugin!.Name, item.Id);
                            if (!intents.Contains(intent))
                            {
                                intents.Add(intent);
                                Record(instruction.Action == SimulationAction.Output ? TraceKind.WouldOutput : TraceKind.WouldDownload, item.Id);
                            }
                            continue;
                    }
                    Record(instruction.Action is SimulationAction.Accept or SimulationAction.Reject or SimulationAction.Fail
                        ? before == item.Value.State ? TraceKind.DecisionIgnored : TraceKind.DecisionChanged
                        : TraceKind.EntryTransformed, item.Id, before, item.Value.State);
                }
            }

            private void Tick()
            {
                CheckCancellation();
                if (steps >= limits.MaxSteps) throw new Stop(SimulationStatus.LimitExceeded);
                if (pluginSteps >= plugin!.StepLimit) throw new Stop(SimulationStatus.TimedOut);
                steps++;
                pluginSteps++;
            }

            private void CheckCancellation()
            {
                if (cancellationToken.IsCancellationRequested) throw new Stop(SimulationStatus.Cancelled);
            }

            private void Record(TraceKind kind, int? id = null, EntryState? before = null, EntryState? after = null)
            {
                if (trace.Count >= limits.MaxTraceEvents - 1) throw new Stop(SimulationStatus.LimitExceeded);
                trace.Add(new(trace.Count + 1, kind, phase, plugin?.Name, attempt, id, before, after));
            }

            private void TryRecordAbortFailure()
            {
                // Reporting cleanup failure must not replace the primary failure.
                if (trace.Count < limits.MaxTraceEvents - 1) Record(TraceKind.AbortHandlerFailed);
            }

            private static bool Matches(RuntimeEntry item, EntrySelector? selector)
            {
                if (selector is null) return true;
                if (selector.Id is int id && id != item.Id) return false;
                if (selector.State is EntryState state && item.Value.State != state) return false;
                if (selector.Field is null) return true;
                if (!item.Value.TryGetField(selector.Field, out var value)) return false;
                var actual = JsonSerializer.SerializeToElement(value);
                var expected = selector.EqualTo;
                if (actual.ValueKind != expected.ValueKind) return false;
                if (actual.ValueKind == JsonValueKind.Number)
                    return actual.TryGetDecimal(out var left) && expected.TryGetDecimal(out var right)
                        ? left == right : actual.GetDouble() == expected.GetDouble();
                return actual.ToString() == expected.ToString();
            }

            private static object? Scalar(JsonElement value) => value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => value.Clone()
            };

            private static SimulatedEntry Snapshot(RuntimeEntry item) => new(item.Id, item.Value.Title, item.Value.State, item.Value.Reason,
                new ReadOnlyDictionary<string, JsonElement>(item.Value.Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value), StringComparer.Ordinal)));

            private void Restore(IEnumerable<SimulatedEntry> savedEntries, IEnumerable<SimulationIntent> savedIntents, int id)
            {
                entries = savedEntries.Select(saved =>
                {
                    var entry = new Entry(saved.Title);
                    // Restore decisions before immortal fields, which can block Reject.
                    switch (saved.State)
                    {
                        case EntryState.Accepted: entry.Accept(saved.Reason); break;
                        case EntryState.Rejected: entry.Reject(saved.Reason); break;
                        case EntryState.Failed: entry.Fail(saved.Reason); break;
                    }
                    foreach (var field in saved.Fields) entry.SetField(field.Key, Scalar(field.Value));
                    return new RuntimeEntry(saved.Id, entry);
                }).ToList();
                intents = savedIntents.ToList();
                nextId = id;
            }
        }
    }
}
