using System.Text;
using System.Text.RegularExpressions;
using FlexGet.TemplateCompiler;
using YamlDotNet.Core;

namespace FlexGet.ConfigurationPreview
{
    /// <summary>Offline analysis only. Public results contain allowlisted identifiers, never values or digests.</summary>
    public static class TaskPreviewReader
    {
        private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
        {
            "rss", "seen", "seen_movies", "series", "quality", "content_filter", "exists_series",
            "retry_failed", "transmission", "notify", "email", "template", "metainfo_quality"
        };

        public static ConfigurationPreview Preview(string yaml, CancellationToken cancellation = default)
        {
            try
            {
                var budget = new WorkBudget(new(), cancellation);
                var root = new CompilerYaml(budget).Read(yaml);
                if (root.Kind != ConfigurationValueKind.Mapping) throw Invalid();
                var tasks = OfflineTemplateCompiler.Section(root, "tasks");
                var templates = OfflineTemplateCompiler.Section(root, "templates");
                if (tasks.Map.Count > 256 || templates.Map.Count > 256) WorkBudget.Limit();
                var rootSectionsUnevaluated = root.Map.Keys.Any(key => key is not ("tasks" or "templates"));
                var output = new List<TaskPreview>();
                foreach (var (name, source) in tasks.Map)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (name.StartsWith('_')) continue;
                    if (name.Length is 0 or > 256 || name.Any(char.IsControl)) throw Invalid();
                    var declared = Plugins(source);
                    var result = Expand(source, templates, cancellation);
                    var success = result.Status == CompilationStatus.Success;
                    var effective = success ? Plugins(result.Configuration!) : [];
                    var blockers = new List<string> { "runtime-schema-unverified", "runtime-registry-unverified",
                        "configuration-completeness-unverified", "task-execution-disabled" };
                    if (rootSectionsUnevaluated) blockers.Add("root-sections-not-evaluated");
                    if (!success) blockers.Add(Diagnostic(result.Diagnostic));
                    if (effective.Contains("unknown_plugin")) blockers.Add("unknown-plugin-identifier");
                    var readiness = declared.Concat(effective).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                        .Select(plugin => Readiness(plugin, success)).ToArray();
                    var warnings = result.Provenance.Any(e => e.Kind == CompilationEventKind.ReferenceAlreadyQueued)
                        ? new[] { "nested-reference-already-queued" } : [];
                    output.Add(new($"T{output.Count + 1}", declared,
                        result.AppliedTemplates.Select(id => $"P{id}").ToArray(), result.Status.ToString(),
                        success, effective, source.Kind == ConfigurationValueKind.Mapping
                            ? source.Map.Keys.Count(key => key.StartsWith('_')) : 0,
                        readiness, readiness.SelectMany(p => p.RequiredExternalInputs).Distinct().Order().ToArray(),
                        readiness.SelectMany(p => p.RequiredPersistentState).Distinct().Order().ToArray(),
                        ["task-execution", "scheduling", "network", "downloads", "notifications", "persistence-writes"],
                        blockers.ToArray(), warnings));
                }
                return new(3, "offline-template-compatibility-analysis", "FlexGet 3.22.6",
                    "unverified", output.Count > 0 && output.All(t => t.TemplateExpanded), false, false,
                    output.Count, templates.Map.Count, output,
                    rootSectionsUnevaluated ? ["root-sections-not-evaluated"] : []);
            }
            catch (CompilationFailure failure)
            {
                if (failure.Status == CompilationStatus.Invalid) throw Invalid();
                return new(3, "offline-template-compatibility-analysis", "FlexGet 3.22.6", "unverified",
                    false, false, false, 0, 0, [], [Diagnostic(failure.Diagnostic)]);
            }
            catch (OperationCanceledException) { throw new OperationCanceledException("Configuration preview cancelled."); }
            catch (Exception failure) when (failure is YamlException or EncoderFallbackException or ArgumentException)
            { throw Invalid(); }
        }

        // Test-only friend access. Raw values/digests cannot cross the public preview boundary.
        internal static TemplateCompilationResult Compare(string yaml, string task)
        {
            try
            {
                var budget = new WorkBudget(new(), default);
                var root = new CompilerYaml(budget).Read(yaml);
                var tasks = OfflineTemplateCompiler.Section(root, "tasks");
                if (!tasks.Map.TryGetValue(task, out var source)) throw Invalid();
                return Expand(source, OfflineTemplateCompiler.Section(root, "templates"), default);
            }
            catch (CompilationFailure failure) { return new(failure.Status, failure.Diagnostic, null, [], []); }
            catch (YamlException) { return new(CompilationStatus.Invalid, CompilationDiagnostic.InvalidYaml, null, [], []); }
        }

        internal static (ConfigurationPreview Report, TemplateCompilationResult Expansion) Select(
            string yaml, string taskId, CancellationToken cancellation)
        {
            var report = Preview(yaml, cancellation);
            var index = report.Tasks.ToList().FindIndex(task => task.Id == taskId);
            if (index < 0) throw Invalid();
            // Same bounded parser and expander as the public structural report; no new YAML semantics.
            var root = new CompilerYaml(new WorkBudget(new(), cancellation)).Read(yaml);
            var source = OfflineTemplateCompiler.Section(root, "tasks").Map.Where(pair => !pair.Key.StartsWith('_')).ElementAt(index).Value;
            return (report, Expand(source, OfflineTemplateCompiler.Section(root, "templates"), cancellation));
        }

        // The pinned web_server root key registers daemon/UI lifecycle handlers, not task filters.
        // This is deliberately narrower than accepting arbitrary application root sections.
        internal static bool HasOnlyTaskIndependentRootSections(string yaml, CancellationToken cancellation)
        {
            var root = new CompilerYaml(new WorkBudget(new(), cancellation)).Read(yaml);
            return root.Kind == ConfigurationValueKind.Mapping && root.Map.Keys.All(k => k is "tasks" or "templates" or "web_server");
        }

        private static TemplateCompilationResult Expand(Value source, Value templates, CancellationToken cancellation)
        {
            var applied = new List<int>();
            var events = new List<CompilationEvent>();
            try
            {
                var budget = new WorkBudget(new(), cancellation);
                ValidateBody(source, budget, false);
                // Upstream validates template plugin configuration independently of whether a template is used.
                foreach (var pair in templates.Map) ValidateBody(pair.Value, budget, true);
                var config = OfflineTemplateCompiler.Clone(source, budget, new(ReferenceEqualityComparer.Instance), 0);
                OfflineTemplateCompiler.Expand(config, templates, budget, applied, (kind, id) =>
                {
                    if (events.Count >= budget.Limits.MaxEvents) WorkBudget.Limit();
                    events.Add(new(events.Count + 1, kind, id));
                });
                var nodes = 0; long bytes = 0;
                var frozen = OfflineTemplateCompiler.Freeze(config, budget, 0, ref nodes, ref bytes);
                return new(CompilationStatus.Success, CompilationDiagnostic.None, frozen, applied, events);
            }
            catch (CompilationFailure failure) { return new(failure.Status, failure.Diagnostic, null, applied, events); }
        }

        private static void ValidateBody(Value value, WorkBudget budget, bool allowNull)
        {
            budget.Step();
            if (allowNull && value.Kind == ConfigurationValueKind.Null) return;
            if (value.Kind != ConfigurationValueKind.Mapping)
                throw new CompilationFailure(CompilationStatus.Invalid, CompilationDiagnostic.InvalidRoot);
            foreach (var (key, option) in value.Map)
            {
                budget.Step();
                if (!Regex.IsMatch(key, "^_?[a-z][a-z0-9_]{0,127}$", RegexOptions.CultureInvariant))
                    throw new CompilationFailure(CompilationStatus.Unsupported, CompilationDiagnostic.UnknownPluginSchema);
                if (key == "template" && !OfflineTemplateCompiler.ValidTemplateControl(option, budget))
                    throw new CompilationFailure(CompilationStatus.Invalid, CompilationDiagnostic.InvalidTemplateReference);
            }
        }

        private static string[] Plugins(Value value) => PublicPlugins(value.Map.Keys);
        private static string[] Plugins(ConfigurationValue value) => PublicPlugins(value.Mapping.Keys);
        private static string[] PublicPlugins(IEnumerable<string> names) => names.Where(n => !n.StartsWith('_'))
            .Select(n => Known.Contains(n) ? n : "unknown_plugin").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        private static PluginReadiness Readiness(string name, bool expanded) => new(name, true, expanded, expanded && name == "template",
            false, name is "metainfo_quality" or "quality" or "series" or "content_filter" or "seen" or "seen_movies" or "retry_failed" or "exists_series",
            name switch { "rss" => ["captured-rss-bytes"], "exists_series" => ["synthetic-filesystem-snapshot"], _ => [] },
            name switch
            {
                "seen" or "seen_movies" => ["synthetic-history-snapshot"],
                "retry_failed" => ["synthetic-failure-snapshot"],
                "series" => ["synthetic-series-history"],
                _ => []
            },
            name is "rss" or "transmission" or "notify" or "email",
            name == "unknown_plugin", name == "template" && expanded ? ["template-control-schema-only"] : ["runtime-schema-unverified"]);

        private static string Diagnostic(CompilationDiagnostic diagnostic) => diagnostic switch
        {
            CompilationDiagnostic.MissingTemplate => "missing-template-reference",
            CompilationDiagnostic.MergeConflict => "template-merge-conflict",
            CompilationDiagnostic.InvalidTemplateReference => "invalid-template-control",
            CompilationDiagnostic.ResourceLimit => "resource-limit",
            CompilationDiagnostic.UnsupportedScalar => "unsupported-yaml-scalar-or-tag",
            CompilationDiagnostic.UnknownPluginSchema => "unsupported-plugin-identifier",
            _ => "invalid-task-or-template-structure"
        };
        private static InvalidDataException Invalid() => new("Invalid configuration preview input.");
    }

    public sealed record ConfigurationPreview(int SchemaVersion, string Mode, string CompatibilityTarget,
        string ConfigurationCompleteness, bool TemplateExpansionVerified, bool RuntimeRegistryVerified,
        bool SideEffectsEnabled, int TaskCount, int TemplateCount, IReadOnlyList<TaskPreview> Tasks, string[] Diagnostics);
    public sealed record TaskPreview(string Id, string[] DeclaredPlugins, string[] AppliedTemplateIds,
        string ExpansionStatus, bool TemplateExpanded, string[] EffectivePlugins, int DisabledDeclaredPluginCount,
        PluginReadiness[] PluginReadiness, string[] RequiredExternalInputs, string[] RequiredPersistentState,
        string[] DisabledSideEffects, string[] Blockers, string[] Warnings);
    public sealed record PluginReadiness(string Plugin, bool StructurallyPresent, bool TemplateExpanded,
        bool SchemaVerified, bool OfflineDecisionSupported, bool SyntheticOfflineDecisionAvailable,
        string[] RequiredExternalInputs, string[] RequiredPersistentState, bool SideEffectsDisabled,
        bool Unsupported, string[] Diagnostics);
}
