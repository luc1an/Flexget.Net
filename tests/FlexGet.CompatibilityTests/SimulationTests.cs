using System.Text.Json;
using FlexGet.Core.Execution;
using FlexGet.Simulation;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class SimulationTests
    {
        private static JsonElement Value(object? value) => JsonSerializer.SerializeToElement(value);
        private static SimulationStep Input(string title = "Fixture", Dictionary<string, JsonElement>? fields = null) => new SimulationStep(SimulationAction.Input, Entry: new(title, fields));
        private static SimulationPlugin Plugin(string name, TaskPhase phase, params SimulationStep[] steps) => new(name, phase, 0, steps);
        private static SimulationPlan Plan(params SimulationPlugin[] plugins) => new("synthetic", plugins);
        private static SimulationResult Run(params SimulationPlugin[] plugins) => new TaskSimulator().Run(Plan(plugins));

        [Fact]
        public void NormalPhasesFollowUpstreamOrderAndAbortDoesNotRunNormally()
        {
            var plugins = Enum.GetValues<TaskPhase>().Reverse().Select(phase => Plugin(phase.ToString().ToLowerInvariant(), phase, new SimulationStep(SimulationAction.NoOp))).ToArray();
            var result = Run(plugins);
            Assert.Equal(SimulationStatus.Completed, result.Status);
            Assert.Equal(Enum.GetValues<TaskPhase>().Where(phase => phase != TaskPhase.Abort),
                result.Trace.Where(item => item.Kind == TraceKind.PhaseStarted).Select(item => item.Phase!.Value));
            Assert.DoesNotContain(result.Trace, item => item.Plugin == "abort");
            Assert.Empty(result.Entries);
        }

        [Fact]
        public void PriorityIsDescendingAndTiesKeepExplicitRegistrationOrder()
        {
            var result = Run(Plugin("z-first", TaskPhase.Filter, new SimulationStep(SimulationAction.NoOp)),
                Plugin("priority", TaskPhase.Filter, new SimulationStep(SimulationAction.NoOp)) with { Priority = 10 },
                Plugin("a-second", TaskPhase.Filter, new SimulationStep(SimulationAction.NoOp)));
            Assert.Equal(new[] { "priority", "z-first", "a-second" }, result.Trace.Where(item => item.Kind == TraceKind.PluginStarted).Select(item => item.Plugin));
        }

        [Fact]
        public void PipelineTransformsEntriesAndOnlyRecordsAcceptedOutputIntents()
        {
            var result = Run(
                Plugin("fixture-input", TaskPhase.Input, Input("Keep", new() { ["secret"] = Value("fixture-secret") }), Input("Drop"), Input("Undecided")),
                Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept, Target: new(Id: 1)), new SimulationStep(SimulationAction.Reject, Target: new(Id: 2))),
                Plugin("download", TaskPhase.Download, new SimulationStep(SimulationAction.Download)),
                Plugin("transform", TaskPhase.Modify, new SimulationStep(SimulationAction.PrefixTitle, Target: new(State: EntryState.Accepted), Value: Value("Ready: ")),
                    new SimulationStep(SimulationAction.SetField, Target: new(Id: 1), Field: "quality", Value: Value("720p")),
                    new SimulationStep(SimulationAction.RemoveField, Target: new(Id: 1), Field: "secret")),
                Plugin("output", TaskPhase.Output, new SimulationStep(SimulationAction.Output), new SimulationStep(SimulationAction.Output)));
            Assert.Equal(SimulationStatus.Completed, result.Status);
            Assert.Equal(new[] { EntryState.Accepted, EntryState.Rejected, EntryState.Undecided }, result.Entries.Select(entry => entry.State));
            Assert.Equal("Ready: Keep", result.Entries[0].Title);
            Assert.Equal("Ready: Keep", result.Entries[0].Fields["title"].GetString());
            Assert.Equal("720p", result.Entries[0].Fields["quality"].GetString());
            Assert.False(result.Entries[0].Fields.ContainsKey("secret"));
            Assert.Equal(2, result.Intents.Count);
            Assert.All(result.Intents, intent => Assert.Equal(1, intent.EntryId));
            Assert.Equal(3, result.Trace.Count(item => item.Kind == TraceKind.EntryCompleted));
        }

        [Fact]
        public void SelectorsHaveExplicitTypedEqualityAndStableMembership()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input(fields: new() { ["number"] = Value(1) }), Input(fields: new() { ["number"] = Value("1") })),
                Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept, Target: new(Field: "number", EqualTo: Value(1.0))),
                    new SimulationStep(SimulationAction.Reject, Target: new(State: EntryState.Undecided))));
            Assert.Equal(new[] { EntryState.Accepted, EntryState.Rejected }, result.Entries.Select(entry => entry.State));
        }

        [Fact]
        public void AcceptanceCanBeRejectedAndImmortalProtectionMatchesCoreRules()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input("ordinary"), Input("immortal", new() { ["immortal"] = Value(true) })),
                Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept), new SimulationStep(SimulationAction.Reject), new SimulationStep(SimulationAction.Accept)),
                Plugin("output", TaskPhase.Output, new SimulationStep(SimulationAction.Output)));
            Assert.Equal(EntryState.Rejected, result.Entries[0].State);
            Assert.Equal(EntryState.Accepted, result.Entries[1].State);
            Assert.Equal(2, Assert.Single(result.Intents).EntryId);
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.DecisionIgnored);
        }

        [Fact]
        public void FailedEntryDoesNotAbortTaskAndCanBeAcceptedByLaterRule()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input()),
                Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Fail), new SimulationStep(SimulationAction.Accept)));
            Assert.Equal(SimulationStatus.Completed, result.Status);
            Assert.Equal(EntryState.Accepted, Assert.Single(result.Entries).State);
        }

        [Fact]
        public void RetryRestoresEntriesFieldsAndIdsWithoutReplayingPreviousPlugins()
        {
            var retry = Plugin("transient-input", TaskPhase.Input, Input("second"),
                new SimulationStep(SimulationAction.SetField, Field: "attempt", Value: Value("temporary")),
                new SimulationStep(SimulationAction.Error, Retryable: true, FailThroughAttempt: 1)) with
            { MaxRetries = 1 };
            var result = Run(Plugin("first-input", TaskPhase.Input, Input("first")), retry);
            Assert.Equal(SimulationStatus.Completed, result.Status);
            Assert.Equal(new[] { 1, 2 }, result.Entries.Select(entry => entry.Id));
            Assert.Equal(new[] { "first", "second" }, result.Entries.Select(entry => entry.Title));
            Assert.Equal(1, result.Trace.Count(item => item.Kind == TraceKind.PluginRetry));
            Assert.Single(result.Trace, item => item.Kind == TraceKind.PluginStarted && item.Plugin == "first-input");
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.AttemptRolledBack);
        }

        [Fact]
        public void RetryRemovesFailedAttemptOutputIntents()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input()), Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept)),
                Plugin("output", TaskPhase.Output, new SimulationStep(SimulationAction.Output), new SimulationStep(SimulationAction.Error, Retryable: true, FailThroughAttempt: 1)) with { MaxRetries = 1 });
            Assert.Equal(SimulationStatus.Completed, result.Status);
            Assert.Single(result.Intents);
            Assert.Equal(2, result.Trace.Count(item => item.Kind == TraceKind.WouldOutput));
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.AttemptRolledBack);
        }

        [Theory]
        [InlineData(false, 0, 1)]
        [InlineData(false, 2, 1)]
        [InlineData(true, 0, 1)]
        [InlineData(true, 2, 3)]
        public void ErrorsUseExplicitBoundedRetryPolicy(bool retryable, int retries, int attempts)
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input()),
                Plugin("bad", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept), new SimulationStep(SimulationAction.Error, Retryable: retryable)) with { MaxRetries = retries },
                Plugin("must-not-run", TaskPhase.Output, new SimulationStep(SimulationAction.Output)), Plugin("cleanup", TaskPhase.Abort, new SimulationStep(SimulationAction.NoOp)));
            Assert.Equal(SimulationStatus.Failed, result.Status);
            Assert.Equal(EntryState.Undecided, Assert.Single(result.Entries).State);
            Assert.Equal(attempts, result.Trace.Count(item => item.Kind == TraceKind.PluginStarted && item.Plugin == "bad"));
            Assert.DoesNotContain(result.Trace, item => item.Plugin == "must-not-run");
            Assert.Contains(result.Trace, item => item.Plugin == "cleanup");
        }

        [Fact]
        public void AbortRunsOnlyAbortHandlersAndKeepsPrimaryStatusIfCleanupFails()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input()),
                Plugin("abort", TaskPhase.Filter, new SimulationStep(SimulationAction.Abort)),
                Plugin("later", TaskPhase.Modify, new SimulationStep(SimulationAction.SetField, Field: "unreachable", Value: Value(true))),
                Plugin("bad-cleanup", TaskPhase.Abort, new SimulationStep(SimulationAction.Error)),
                Plugin("cleanup", TaskPhase.Abort, new SimulationStep(SimulationAction.NoOp)));
            Assert.Equal(SimulationStatus.Aborted, result.Status);
            Assert.DoesNotContain(result.Trace, item => item.Plugin == "later");
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.AbortHandlerFailed);
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.PluginCompleted && item.Plugin == "cleanup");
        }

        [Fact]
        public void PreCancelledTokenDoesNoPluginWork()
        {
            using var source = new CancellationTokenSource();
            source.Cancel();
            var result = new TaskSimulator().Run(Plan(Plugin("input", TaskPhase.Input, Input())), source.Token);
            Assert.Equal(SimulationStatus.Cancelled, result.Status);
            Assert.Empty(result.Entries);
            Assert.DoesNotContain(result.Trace, item => item.Kind == TraceKind.PluginStarted);
        }

        [Fact]
        public void SyntheticCancellationRollsBackCurrentAttemptAndStopsWithoutCleanupWork()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input()),
                Plugin("cancel", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept), new SimulationStep(SimulationAction.Cancel)),
                Plugin("cleanup", TaskPhase.Abort, new SimulationStep(SimulationAction.NoOp)));
            Assert.Equal(SimulationStatus.Cancelled, result.Status);
            Assert.Equal(EntryState.Undecided, Assert.Single(result.Entries).State);
            Assert.DoesNotContain(result.Trace, item => item.Plugin == "cleanup");
        }

        [Fact]
        public void LogicalPluginTimeoutIsDeterministicAndRollsBack()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input()),
                Plugin("timeout", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept)) with { StepLimit = 1 },
                Plugin("cleanup", TaskPhase.Abort, new SimulationStep(SimulationAction.NoOp)));
            Assert.Equal(SimulationStatus.TimedOut, result.Status);
            Assert.Equal(EntryState.Undecided, Assert.Single(result.Entries).State);
            Assert.Contains(result.Trace, item => item.Plugin == "cleanup");
        }

        [Theory]
        [InlineData("steps")]
        [InlineData("entries")]
        [InlineData("trace")]
        [InlineData("text")]
        public void ResourceLimitsTerminateWithBoundedTrace(string kind)
        {
            var limits = kind switch
            {
                "steps" => new SimulationLimits(MaxSteps: 2),
                "entries" => new SimulationLimits(MaxEntries: 0),
                "trace" => new SimulationLimits(MaxTraceEvents: 3),
                _ => new SimulationLimits(MaxTextLength: 8)
            };
            var plan = Plan(Plugin("input", TaskPhase.Input, Input("12345678")),
                Plugin("modify", TaskPhase.Modify, new SimulationStep(SimulationAction.PrefixTitle, Value: Value("prefix")))) with
            { Name = "test" };
            var result = new TaskSimulator().Run(plan, limits: limits);
            Assert.Equal(SimulationStatus.LimitExceeded, result.Status);
            Assert.True(result.Trace.Count <= limits.MaxTraceEvents);
            Assert.Equal(TraceKind.RunLimitExceeded, result.Trace[^1].Kind);
        }

        [Fact]
        public void RepeatedConcurrentRunsHaveIdenticalResultsTracesAndNoSharedState()
        {
            var plan = Plan(Plugin("input", TaskPhase.Input, Input()), Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept)),
                Plugin("output", TaskPhase.Output, new SimulationStep(SimulationAction.Output)));
            var simulator = new TaskSimulator();
            var expected = JsonSerializer.Serialize(simulator.Run(plan));
            Parallel.For(0, 20, _ => Assert.Equal(expected, JsonSerializer.Serialize(simulator.Run(plan))));
        }

        [Fact]
        public void TraceNeverContainsEntryDataReasonsFieldNamesOrCredentialValues()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input("secret-title", new() { ["secret-field-name"] = Value("secret-field-value") })),
                Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept, Reason: "secret-reason")));
            var trace = JsonSerializer.Serialize(result.Trace);
            Assert.DoesNotContain("secret-", trace);
            Assert.Equal(Enumerable.Range(1, result.Trace.Count), result.Trace.Select(item => item.Sequence));
        }

        [Fact]
        public void LiteralUrlPathAndCodeFieldsAreNeverEvaluated()
        {
            var result = Run(Plugin("input", TaskPhase.Input, Input(fields: new()
            {
                ["url"] = Value("https://127.0.0.1:1/never-request"),
                ["path"] = Value("/never/write/legacy.sqlite"),
                ["expression"] = Value("{{ execute_external_code() }}")
            })), Plugin("filter", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept)),
                Plugin("download", TaskPhase.Download, new SimulationStep(SimulationAction.Download)), Plugin("output", TaskPhase.Output, new SimulationStep(SimulationAction.Output)));
            Assert.Equal(SimulationStatus.Completed, result.Status);
            Assert.Equal(2, result.Intents.Count);
            Assert.Equal("{{ execute_external_code() }}", result.Entries[0].Fields["expression"].GetString());
        }

        [Theory]
        [InlineData("phase")]
        [InlineData("action")]
        [InlineData("input-phase")]
        [InlineData("download-phase")]
        [InlineData("output-phase")]
        [InlineData("duplicate")]
        [InlineData("null-name")]
        [InlineData("missing-entry")]
        [InlineData("title-type")]
        [InlineData("remove-title")]
        [InlineData("object-field")]
        [InlineData("immortal-type")]
        [InlineData("selector")]
        [InlineData("retries")]
        public void InvalidPlansFailBeforeAnyInterpretation(string kind)
        {
            var plugin = kind switch
            {
                "phase" => Plugin("bad", (TaskPhase)999),
                "action" => Plugin("bad", TaskPhase.Filter, new SimulationStep((SimulationAction)999)),
                "input-phase" => Plugin("bad", TaskPhase.Filter, Input()),
                "download-phase" => Plugin("bad", TaskPhase.Output, new SimulationStep(SimulationAction.Download)),
                "output-phase" => Plugin("bad", TaskPhase.Filter, new SimulationStep(SimulationAction.Output)),
                "null-name" => Plugin(null!, TaskPhase.Filter),
                "missing-entry" => Plugin("bad", TaskPhase.Input, new SimulationStep(SimulationAction.Input)),
                "title-type" => Plugin("bad", TaskPhase.Modify, new SimulationStep(SimulationAction.SetField, Field: "title", Value: Value(1))),
                "remove-title" => Plugin("bad", TaskPhase.Modify, new SimulationStep(SimulationAction.RemoveField, Field: "title")),
                "object-field" => Plugin("bad", TaskPhase.Modify, new SimulationStep(SimulationAction.SetField, Field: "secret", Value: Value(new { password = "fixture-secret" }))),
                "immortal-type" => Plugin("bad", TaskPhase.Modify, new SimulationStep(SimulationAction.SetField, Field: "immortal", Value: Value("true"))),
                "selector" => Plugin("bad", TaskPhase.Filter, new SimulationStep(SimulationAction.Accept, Target: new(Field: "missing-value"))),
                "retries" => Plugin("bad", TaskPhase.Filter) with { MaxRetries = 999 },
                _ => Plugin("bad", TaskPhase.Filter)
            };
            var plan = kind == "duplicate" ? Plan(plugin, plugin) : Plan(plugin);
            var error = Assert.Throws<ArgumentException>(() => new TaskSimulator().Run(plan));
            Assert.DoesNotContain("fixture-secret", error.Message);
        }
    }
}
