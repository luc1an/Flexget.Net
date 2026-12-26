using System.Text;
using YamlDotNet.Core;

namespace FlexGet.TemplateCompiler
{
    /// <summary>
    /// Closed, offline synthetic configuration compiler. Fixed fixture schema v1 only;
    /// no plugin registry, callbacks, substitutions, rendering, I/O or execution services.
    /// </summary>
    public static class OfflineTemplateCompiler
    {
        public const string SchemaVersion = "synthetic-v1";

        public static TemplateCompilationResult Compile(string yaml, string taskName,
            string? templateFilter = null, CompilerLimits? limits = null, CancellationToken cancellation = default)
        {
            var events = new List<CompilationEvent>();
            var applied = new List<int>();
            limits ??= new();
            try
            {
                ValidateLimits(limits);
                var budget = new WorkBudget(limits, cancellation);
                budget.Step();
                if (yaml is null || taskName is null) Fail(CompilationDiagnostic.InvalidRoot);
                var root = new CompilerYaml(budget).Read(yaml!);
                if (root.Kind != ConfigurationValueKind.Mapping) Fail(CompilationDiagnostic.InvalidRoot);
                if (root.Map.Keys.Any(key => key is not ("tasks" or "templates")))
                    throw new CompilationFailure(CompilationStatus.Unsupported, CompilationDiagnostic.UnsupportedRoot);
                var tasks = Section(root, "tasks"); var templates = Section(root, "templates");
                if (tasks.Map.Count > 256 || templates.Map.Count > 256) WorkBudget.Limit();
                if (taskName!.Length > 256 || templateFilter?.Length > 256) WorkBudget.Limit();
                foreach (var pair in tasks.Map)
                {
                    budget.Step(); ValidateName(pair.Key); ValidateBody(pair.Value, budget, allowNull: false);
                }
                foreach (var pair in templates.Map)
                {
                    budget.Step(); ValidateName(pair.Key); ValidateBody(pair.Value, budget, allowNull: true);
                }
                if (!tasks.Map.TryGetValue(taskName, out var source)) Fail(CompilationDiagnostic.UnknownTask);
                var config = Clone(source!, budget, new(ReferenceEqualityComparer.Instance), 0);
                AddEvent(CompilationEventKind.Validated);
                config.Map.TryGetValue("template", out var control);
                if (!string.IsNullOrEmpty(templateFilter) && control is not { Kind: ConfigurationValueKind.Boolean, Scalar: false }
                    && !MatchesFilter(control, templateFilter, budget))
                {
                    AddTerminal(CompilationEventKind.Excluded);
                    return Result(CompilationStatus.Excluded, CompilationDiagnostic.TemplateFiltered, null);
                }
                Expand(config, templates, budget, applied, AddEvent);
                ValidateBody(config, budget, allowNull: false);
                var outputNodes = 0; long outputBytes = 0;
                var frozen = Freeze(config, budget, 0, ref outputNodes, ref outputBytes);
                AddTerminal(CompilationEventKind.Completed);
                return Result(CompilationStatus.Success, CompilationDiagnostic.None, frozen);
            }
            catch (CompilationFailure failure)
            { AddTerminal(CompilationEventKind.Failed); return Result(failure.Status, failure.Diagnostic, null); }
            catch (OperationCanceledException)
            { AddTerminal(CompilationEventKind.Failed); return Result(CompilationStatus.Cancelled, CompilationDiagnostic.Cancellation, null); }
            catch (Exception failure) when (failure is YamlException or EncoderFallbackException)
            { AddTerminal(CompilationEventKind.Failed); return Result(CompilationStatus.Invalid, CompilationDiagnostic.InvalidYaml, null); }

            void AddEvent(CompilationEventKind kind, int? id = null)
            {
                if (events.Count >= limits.MaxEvents - 1) WorkBudget.Limit();
                events.Add(new(events.Count + 1, kind, id));
            }
            void AddTerminal(CompilationEventKind kind)
            {
                // Invalid limits cannot result in an allocation or unbounded trace.
                if (limits.MaxEvents is >= 2 and <= 100_000 && events.Count < limits.MaxEvents)
                    events.Add(new(events.Count + 1, kind));
            }
            TemplateCompilationResult Result(CompilationStatus status, CompilationDiagnostic diagnostic, ConfigurationValue? config) =>
                new(status, diagnostic, config, Array.AsReadOnly(applied.ToArray()), Array.AsReadOnly(events.ToArray()));
        }

        // Shared exact-source template queue/merge mechanics; schema profiles remain separate.
        internal static void Expand(Value config, Value templates, WorkBudget budget, List<int> applied,
            Action<CompilationEventKind, int?> eventSink)
        {
            var ids = templates.Map.Keys.Select((name, index) => (name, id: index + 1))
                .ToDictionary(item => item.name, item => item.id, StringComparer.Ordinal);
            void AddEvent(CompilationEventKind kind, int? id = null) => eventSink(kind, id);
            config.Map.TryGetValue("template", out var control);
            if (control is { Kind: ConfigurationValueKind.Boolean, Scalar: false }) return;
            // For a list, upstream mutates task.config['template'] itself. Keep alias identity.
            var queue = control?.Kind == ConfigurationValueKind.Sequence ? control.Items : new List<Value>();
            if (control?.Kind == ConfigurationValueKind.String) queue.Add(control);
            var noGlobal = Find(queue, "no_global", budget);
            if (noGlobal >= 0)
            {
                queue.RemoveAt(noGlobal);
                var global = Find(queue, "global", budget);
                if (global >= 0) queue.RemoveAt(global);
            }
            else if (Find(queue, "global", budget) < 0) queue.Add(Value.Text("global"));
            var expansions = 0;
            for (var index = 0; index < queue.Count; index++)
            {
                budget.Step();
                if (++expansions > budget.Limits.MaxExpansions) WorkBudget.Limit();
                var name = (string)queue[index].Scalar!;
                if (!templates.Map.TryGetValue(name, out var inherited))
                {
                    if (name == "global") { AddEvent(CompilationEventKind.GlobalMissing); continue; }
                    Fail(CompilationDiagnostic.MissingTemplate);
                }
                var id = ids[name];
                if (inherited!.Kind == ConfigurationValueKind.Null)
                { AddEvent(CompilationEventKind.EmptyTemplate, id); continue; }
                if (inherited.Map.TryGetValue("template", out var nested))
                {
                    IEnumerable<Value> references = nested.Kind == ConfigurationValueKind.Sequence ? nested.Items :
                        nested.Kind == ConfigurationValueKind.String ? [nested] : [];
                    foreach (var reference in references)
                    {
                        budget.Step();
                        if (Find(queue, (string)reference.Scalar!, budget) >= 0)
                            AddEvent(CompilationEventKind.ReferenceAlreadyQueued, id);
                        else queue.Add(reference);
                    }
                }
                Merge(inherited, config, budget, 0, omitTemplate: true);
                AddEvent(CompilationEventKind.TemplateMerged, id); applied.Add(id);
            }
        }

        internal static void ValidateLimits(CompilerLimits limits)
        {
            if (limits.MaxBytes is < 1 or > 1_048_576 || limits.MaxNodes is < 1 or > 50_000 || limits.MaxDepth is < 1 or > 64 ||
                limits.MaxOperations is < 1 or > 1_000_000 || limits.MaxExpansions is < 1 or > 10_000 ||
                limits.MaxEvents is < 2 or > 100_000 || limits.MaxTextLength is < 1 or > 16_384 || limits.MaxOutputBytes is < 1 or > 1_048_576)
                Fail(CompilationDiagnostic.InvalidLimits);
        }

        internal static Value Section(Value root, string key)
        {
            if (!root.Map.TryGetValue(key, out var section)) return new(ConfigurationValueKind.Mapping);
            if (section.Kind != ConfigurationValueKind.Mapping) Fail(CompilationDiagnostic.InvalidRoot);
            return section;
        }

        private static void ValidateName(string name)
        {
            if (name.Length > 256) WorkBudget.Limit();
            if (name.Any(char.IsControl)) Fail(CompilationDiagnostic.InvalidRoot);
        }

        private static void ValidateBody(Value body, WorkBudget budget, bool allowNull)
        {
            budget.Step();
            if (allowNull && body.Kind == ConfigurationValueKind.Null) return;
            if (body.Kind != ConfigurationValueKind.Mapping) Fail(CompilationDiagnostic.InvalidRoot);
            foreach (var pair in body.Map)
            {
                budget.Step();
                if (pair.Key.StartsWith('_')) continue; // Upstream disabled plugin schema accepts opaque config.
                var valid = pair.Key switch
                {
                    "fixture_data" => true,
                    "fixture_flag" => pair.Value.Kind == ConfigurationValueKind.Boolean,
                    "fixture_items" => pair.Value.Kind == ConfigurationValueKind.Sequence,
                    "fixture_text" => pair.Value.Kind == ConfigurationValueKind.String,
                    "fixture_count" => pair.Value.Kind == ConfigurationValueKind.Integer,
                    "template" => ValidTemplateControl(pair.Value, budget),
                    _ => throw new CompilationFailure(CompilationStatus.Unsupported, CompilationDiagnostic.UnknownPluginSchema)
                };
                if (!valid) Fail(pair.Key == "template" ? CompilationDiagnostic.InvalidTemplateReference : CompilationDiagnostic.InvalidPluginValue);
            }
        }

        internal static bool ValidTemplateControl(Value value, WorkBudget budget)
        {
            if (value.Kind == ConfigurationValueKind.String || value is { Kind: ConfigurationValueKind.Boolean, Scalar: false }) return true;
            if (value.Kind != ConfigurationValueKind.Sequence) return false;
            foreach (var item in value.Items)
            { budget.Step(); if (item.Kind != ConfigurationValueKind.String) return false; }
            return true;
        }

        private static int Find(List<Value> values, string name, WorkBudget budget)
        {
            for (var i = 0; i < values.Count; i++)
            { budget.Step(); if ((string)values[i].Scalar! == name) return i; }
            return -1;
        }

        private static bool MatchesFilter(Value? control, string filter, WorkBudget budget) => control?.Kind switch
        {
            // Upstream tests membership BEFORE prepare_config: string membership is substring matching.
            ConfigurationValueKind.String => ((string)control.Scalar!).Contains(filter, StringComparison.Ordinal),
            ConfigurationValueKind.Sequence => Find(control.Items, filter, budget) >= 0,
            _ => false
        };

        internal static Value Clone(Value value, WorkBudget budget, Dictionary<Value, Value> memo, int depth)
        {
            budget.Step(depth);
            if (memo.TryGetValue(value, out var existing)) return existing;
            var clone = new Value(value.Kind, value.Scalar); memo[value] = clone;
            foreach (var item in value.Map) clone.Map.Add(item.Key, Clone(item.Value, budget, memo, depth + 1));
            foreach (var item in value.Items) clone.Items.Add(Clone(item, budget, memo, depth + 1));
            return clone;
        }

        private static void Merge(Value incoming, Value target, WorkBudget budget, int depth, bool omitTemplate = false)
        {
            budget.Step(depth);
            foreach (var pair in incoming.Map)
            {
                budget.Step(depth);
                if (omitTemplate && pair.Key == "template") continue;
                if (!target.Map.TryGetValue(pair.Key, out var existing))
                    target.Map[pair.Key] = Clone(pair.Value, budget, new(ReferenceEqualityComparer.Instance), depth + 1);
                else if (existing.Kind == ConfigurationValueKind.Mapping && pair.Value.Kind == ConfigurationValueKind.Mapping)
                    Merge(pair.Value, existing, budget, depth + 1);
                else if (existing.Kind == ConfigurationValueKind.Sequence && pair.Value.Kind == ConfigurationValueKind.Sequence)
                    existing.Items.AddRange(Clone(pair.Value, budget, new(ReferenceEqualityComparer.Instance), depth + 1).Items);
                else if (existing.Kind == ConfigurationValueKind.Mapping || pair.Value.Kind == ConfigurationValueKind.Mapping)
                    throw new CompilationFailure(CompilationStatus.Conflict, CompilationDiagnostic.MergeConflict);
                // Existing scalar wins, including scalar/list mismatches; upstream never overwrites it.
            }
        }

        internal static ConfigurationValue Freeze(Value value, WorkBudget budget, int depth, ref int nodes, ref long bytes)
        {
            budget.Step(depth);
            if (++nodes > budget.Limits.MaxNodes) WorkBudget.Limit();
            bytes += value.Kind == ConfigurationValueKind.String ? 6L * Encoding.UTF8.GetByteCount((string)value.Scalar!) + 2 : 24;
            if (bytes > budget.Limits.MaxOutputBytes) WorkBudget.Limit();
            Dictionary<string, ConfigurationValue>? map = null;
            ConfigurationValue[]? items = null;
            if (value.Kind == ConfigurationValueKind.Mapping)
            {
                map = new(StringComparer.Ordinal);
                foreach (var pair in value.Map)
                {
                    bytes += 6L * Encoding.UTF8.GetByteCount(pair.Key) + 3;
                    if (bytes > budget.Limits.MaxOutputBytes) WorkBudget.Limit();
                    map.Add(pair.Key, Freeze(pair.Value, budget, depth + 1, ref nodes, ref bytes));
                }
            }
            if (value.Kind == ConfigurationValueKind.Sequence)
            {
                items = new ConfigurationValue[value.Items.Count];
                for (var i = 0; i < items.Length; i++) items[i] = Freeze(value.Items[i], budget, depth + 1, ref nodes, ref bytes);
            }
            return new(value.Kind, value.Scalar, map, items);
        }

        private static void Fail(CompilationDiagnostic diagnostic) => throw new CompilationFailure(CompilationStatus.Invalid, diagnostic);
    }
}
