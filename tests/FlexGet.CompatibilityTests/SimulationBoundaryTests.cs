using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Core.Execution;
using FlexGet.Simulation;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class SimulationBoundaryTests
    {
        public static IEnumerable<object[]> Plans()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/simulation-plans.json")));
            foreach (var item in document.RootElement.EnumerateArray()) yield return [item.GetProperty("name").GetString()!, item.GetRawText()];
        }

        [Theory]
        [MemberData(nameof(Plans))]
        public void SharedSyntheticCorpusIsRepeatableAndCompletesWithoutEffects(string name, string json)
        {
            _ = name;
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            var plan = JsonSerializer.Deserialize<SimulationPlan>(json, options)!;
            var runner = new TaskSimulator();
            var first = runner.Run(plan);
            Assert.Equal(SimulationStatus.Completed, first.Status);
            Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(runner.Run(plan)));
            Assert.Equal(TraceKind.RunCompleted, first.Trace[^1].Kind);
        }

        [Fact]
        public void ReturnedSnapshotsAreReadOnlyAndDetachedFromInputLifetime()
        {
            using var document = JsonDocument.Parse("\"fixture-value\"");
            var fields = new Dictionary<string, JsonElement> { ["field"] = document.RootElement };
            var result = new TaskSimulator().Run(new("fixture", [new("input", TaskPhase.Input, 0,
                [new(SimulationAction.Input, Entry: new("title", fields))])]));
            fields["field"] = JsonSerializer.SerializeToElement("later");
            document.Dispose();
            Assert.Equal("fixture-value", result.Entries[0].Fields["field"].GetString());
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, JsonElement>)result.Entries[0].Fields).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<SimulatedEntry>)result.Entries).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<ExecutionEvent>)result.Trace).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<SimulationIntent>)result.Intents).Clear());
        }

        [Fact]
        public void RuntimeFieldLimitRollsBackWithoutAddingTheExtraField()
        {
            var fields = Enumerable.Range(1, 127).ToDictionary(index => "field" + index, _ => JsonSerializer.SerializeToElement(0));
            var result = new TaskSimulator().Run(new("fixture", [
                new("input", TaskPhase.Input, 0, [new(SimulationAction.Input, Entry: new("title", fields))]),
                new("modify", TaskPhase.Modify, 0, [new(SimulationAction.SetField, Field: "extra", Value: JsonSerializer.SerializeToElement(1))])]));
            Assert.Equal(SimulationStatus.LimitExceeded, result.Status);
            Assert.Equal(128, Assert.Single(result.Entries).Fields.Count);
            Assert.False(result.Entries[0].Fields.ContainsKey("extra"));
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.AttemptRolledBack);
        }

        [Fact]
        public void CompletionEventsPrecedeExitPlugins()
        {
            var result = new TaskSimulator().Run(new("fixture", [
                new("input", TaskPhase.Input, 0, [new(SimulationAction.Input, Entry: new("title"))]),
                new("exit", TaskPhase.Exit, 0, [new(SimulationAction.NoOp)])]));
            var completed = Assert.Single(result.Trace, item => item.Kind == TraceKind.EntryCompleted);
            var exit = Assert.Single(result.Trace, item => item.Kind == TraceKind.PluginStarted && item.Plugin == "exit");
            Assert.True(completed.Sequence < exit.Sequence);
        }

        [Fact]
        public void MinimumTraceBudgetStillExportsOneTerminalEvent()
        {
            var result = new TaskSimulator().Run(new("fixture", []), limits: new(MaxTraceEvents: 2));
            Assert.Equal(SimulationStatus.LimitExceeded, result.Status);
            Assert.Equal(2, result.Trace.Count);
            Assert.Equal(TraceKind.RunStarted, result.Trace[0].Kind);
            Assert.Equal(TraceKind.RunLimitExceeded, result.Trace[1].Kind);
        }

        [Fact]
        public void FieldMapInsertionOrderDoesNotChangeDeterministicResults()
        {
            SimulationPlan Plan(Dictionary<string, JsonElement> fields) => new("fixture", [
                new("input", TaskPhase.Input, 0, [new(SimulationAction.Input, Entry: new("title", fields))])]);
            var first = Plan(new() { ["a"] = JsonSerializer.SerializeToElement(1), ["b"] = JsonSerializer.SerializeToElement(2) });
            var second = Plan(new() { ["b"] = JsonSerializer.SerializeToElement(2), ["a"] = JsonSerializer.SerializeToElement(1) });
            var simulator = new TaskSimulator();
            Assert.Equal(JsonSerializer.Serialize(simulator.Run(first)), JsonSerializer.Serialize(simulator.Run(second)));
        }

        [Fact]
        public void SelectorNonmatchesStillConsumeThePluginWorkBudget()
        {
            var result = new TaskSimulator().Run(new("fixture", [
                new("input", TaskPhase.Input, 0, [new(SimulationAction.Input, Entry: new("title"))]),
                new("filter", TaskPhase.Filter, 0, [new(SimulationAction.Accept, Target: new(Id: 999))], StepLimit: 1)]));
            Assert.Equal(SimulationStatus.TimedOut, result.Status);
            Assert.Equal(EntryState.Undecided, result.Entries[0].State);
            Assert.Contains(result.Trace, item => item.Kind == TraceKind.AttemptRolledBack);
        }

        [Theory]
        [InlineData("steps")]
        [InlineData("entries")]
        [InlineData("trace")]
        [InlineData("retries")]
        [InlineData("text")]
        public void InvalidLimitConfigurationsAreRejected(string kind)
        {
            var limits = kind switch
            {
                "steps" => new SimulationLimits(MaxSteps: 0),
                "entries" => new SimulationLimits(MaxEntries: -1),
                "trace" => new SimulationLimits(MaxTraceEvents: 1),
                "retries" => new SimulationLimits(MaxRetries: 1000),
                _ => new SimulationLimits(MaxTextLength: 0)
            };
            Assert.Throws<ArgumentException>(() => new TaskSimulator().Run(new("fixture", []), limits: limits));
        }
    }
}
