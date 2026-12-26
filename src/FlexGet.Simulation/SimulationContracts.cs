using System.Text.Json;
using FlexGet.Core.Execution;

namespace FlexGet.Simulation
{
    // Closed data contracts: no callbacks, services, file/network capabilities or plugin loading.
    public enum SimulationAction { Input, Accept, Reject, Fail, SetField, RemoveField, PrefixTitle, Download, Output, NoOp, Error, Abort, Cancel }
    public enum SimulationStatus { Completed, Failed, Aborted, Cancelled, TimedOut, LimitExceeded }
    public enum TraceKind { RunStarted, PhaseStarted, PhaseCompleted, PluginStarted, PluginCompleted, EntryAdded, DecisionChanged, DecisionIgnored, EntryTransformed, WouldDownload, WouldOutput, PluginFailed, AttemptRolledBack, PluginRetry, EntryCompleted, AbortHandlerFailed, RunCompleted, RunFailed, RunAborted, RunCancelled, RunTimedOut, RunLimitExceeded }

    public sealed record EntrySeed(string Title, IReadOnlyDictionary<string, JsonElement>? Fields = null);
    public sealed record EntrySelector(int? Id = null, EntryState? State = null, string? Field = null, JsonElement EqualTo = default);
    public sealed record SimulationStep(SimulationAction Action, EntrySeed? Entry = null, EntrySelector? Target = null,
        string? Field = null, JsonElement Value = default, string? Reason = null, bool Retryable = false, int FailThroughAttempt = int.MaxValue);
    public sealed record SimulationPlugin(string Name, TaskPhase Phase, int Priority, IReadOnlyList<SimulationStep> Steps,
        int MaxRetries = 0, int StepLimit = 1000);
    public sealed record SimulationPlan(string Name, IReadOnlyList<SimulationPlugin> Plugins);
    public sealed record SimulationLimits(int MaxSteps = 10000, int MaxEntries = 1000, int MaxTraceEvents = 20000, int MaxRetries = 2, int MaxTextLength = 4096);
    public sealed record SimulatedEntry(int Id, string Title, EntryState State, string? Reason, IReadOnlyDictionary<string, JsonElement> Fields);
    public sealed record SimulationIntent(SimulationAction Action, string Plugin, int EntryId);
    // No title, field names/values, reasons, exception messages, timestamps or random IDs.
    public sealed record ExecutionEvent(int Sequence, TraceKind Kind, TaskPhase? Phase = null, string? Plugin = null,
        int Attempt = 0, int? EntryId = null, EntryState? Before = null, EntryState? After = null);
    public sealed record SimulationResult(SimulationStatus Status, IReadOnlyList<SimulatedEntry> Entries,
        IReadOnlyList<SimulationIntent> Intents, IReadOnlyList<ExecutionEvent> Trace, int StepsExecuted);
}
