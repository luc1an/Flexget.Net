using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Core.Execution;

namespace FlexGet.Simulation
{
    internal static class SimulationValidation
    {
        internal static SimulationPlan Prepare(SimulationPlan plan, SimulationLimits limits)
        {
            ArgumentNullException.ThrowIfNull(plan);
            if (limits.MaxSteps is < 1 or > 1000000 || limits.MaxEntries is < 0 or > 10000 ||
                limits.MaxTraceEvents is < 2 or > 1000000 || limits.MaxRetries is < 0 or > 10 || limits.MaxTextLength is < 1 or > 16384)
                throw Invalid();
            var characters = 0;
            void Text(string? value, bool required = false)
            {
                if (required && string.IsNullOrWhiteSpace(value)) throw Invalid();
                if (value is null) return;
                if (value.Length > limits.MaxTextLength || (characters += value.Length) > 1024 * 1024) throw Invalid();
            }
            JsonElement Scalar(JsonElement value)
            {
                if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)) throw Invalid();
                if (value.ValueKind == JsonValueKind.Number && (!value.TryGetDouble(out var number) || !double.IsFinite(number))) throw Invalid();
                Text(value.ToString());
                return value.Clone();
            }
            Text(plan.Name, required: true);
            if (plan.Plugins is null || plan.Plugins.Count > 256 || plan.Plugins.Any(plugin => plugin is null)) throw Invalid();
            if (plan.Plugins.GroupBy(plugin => (plugin.Phase, (plugin.Name ?? string.Empty).ToLowerInvariant())).Any(group => group.Count() > 1)) throw Invalid();
            var prepared = new List<SimulationPlugin>();
            var totalSteps = 0;
            foreach (var plugin in plan.Plugins)
            {
                Text(plugin.Name, required: true);
                if (!Regex.IsMatch(plugin.Name, "^[a-z][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant) || !Enum.IsDefined(plugin.Phase) ||
                    plugin.MaxRetries < 0 || plugin.MaxRetries > limits.MaxRetries || plugin.StepLimit < 1 || plugin.StepLimit > 1000000 ||
                    plugin.Steps is null || (totalSteps += plugin.Steps.Count) > 10000) throw Invalid();
                var steps = new List<SimulationStep>();
                foreach (var step in plugin.Steps)
                {
                    if (step is null || !Enum.IsDefined(step.Action) || step.FailThroughAttempt < 0) throw Invalid();
                    Text(step.Field);
                    Text(step.Reason);
                    if ((step.Action == SimulationAction.Input && plugin.Phase != TaskPhase.Input) ||
                        (step.Action == SimulationAction.Download && plugin.Phase != TaskPhase.Download) ||
                        (step.Action == SimulationAction.Output && plugin.Phase != TaskPhase.Output)) throw Invalid();
                    var value = step.Value.ValueKind == JsonValueKind.Undefined ? default : Scalar(step.Value);
                    if (step.Action is SimulationAction.SetField or SimulationAction.RemoveField)
                    {
                        Text(step.Field, required: true);
                        if (step.Action == SimulationAction.RemoveField && step.Field == "title") throw Invalid();
                        if (step.Action == SimulationAction.SetField && value.ValueKind == JsonValueKind.Undefined) throw Invalid();
                        if (step.Field == "title" && (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))) throw Invalid();
                        if (step.Field == "immortal" && value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False)) throw Invalid();
                    }
                    if (step.Action == SimulationAction.PrefixTitle && value.ValueKind != JsonValueKind.String) throw Invalid();
                    EntrySeed? seed = null;
                    if (step.Action == SimulationAction.Input)
                    {
                        if (step.Entry is null) throw Invalid();
                        Text(step.Entry.Title, required: true);
                        if (step.Entry.Fields?.Count > 128) throw Invalid();
                        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        foreach (var pair in (step.Entry.Fields ?? new Dictionary<string, JsonElement>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                        {
                            Text(pair.Key, required: true);
                            var field = Scalar(pair.Value);
                            if (pair.Key == "title" && (field.ValueKind != JsonValueKind.String || field.GetString() != step.Entry.Title)) throw Invalid();
                            if (pair.Key == "immortal" && field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
                            fields.Add(pair.Key, field);
                        }
                        if (fields.Count + (fields.ContainsKey("title") ? 0 : 1) > 128) throw Invalid();
                        seed = new(step.Entry.Title, new ReadOnlyDictionary<string, JsonElement>(fields));
                    }
                    else if (step.Entry is not null) throw Invalid();
                    EntrySelector? selector = null;
                    if (step.Target is not null)
                    {
                        if (step.Target.Id is <= 0 || (step.Target.State is EntryState state && !Enum.IsDefined(state)) ||
                            (step.Target.Field is null) != (step.Target.EqualTo.ValueKind == JsonValueKind.Undefined)) throw Invalid();
                        Text(step.Target.Field, required: step.Target.Field is not null);
                        selector = step.Target with { EqualTo = step.Target.EqualTo.ValueKind == JsonValueKind.Undefined ? default : Scalar(step.Target.EqualTo) };
                    }
                    steps.Add(step with { Entry = seed, Value = value, Target = selector });
                }
                prepared.Add(plugin with { Steps = Array.AsReadOnly(steps.ToArray()) });
            }
            return plan with { Plugins = Array.AsReadOnly(prepared.ToArray()) };
        }

        private static ArgumentException Invalid() => new("Invalid or unsupported synthetic simulation plan.");
    }
}
