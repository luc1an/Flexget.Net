using System.Text.Json;
using FlexGet.TemplateCompiler;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class TemplateCompilerTests
    {
        public static IEnumerable<object[]> Cases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/template-cases.json")));
            foreach (var item in document.RootElement.EnumerateArray()) yield return [item.GetProperty("id").GetString()!, item.Clone()];
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void SharedSyntheticCorpus(string id, JsonElement item)
        {
            Assert.NotEmpty(id);
            var result = OfflineTemplateCompiler.Compile(item.GetProperty("yaml").GetString()!, item.GetProperty("task").GetString()!,
                item.TryGetProperty("filter", out var filter) ? filter.GetString() : null);
            Assert.Equal(item.GetProperty("status").GetString(), result.Status.ToString());
            Assert.Equal(item.GetProperty("diagnostic").GetString(), result.Diagnostic.ToString());
            Assert.Equal(result.Status == CompilationStatus.Success, result.Configuration is not null);
            Assert.Equal(Enumerable.Range(1, result.Provenance.Count), result.Provenance.Select(e => e.Sequence));
        }

        [Fact]
        public void ExistingScalarsWinAndListsAppendWithoutDeduplication()
        {
            var result = Compile("templates: {base: {fixture_data: {name: inherited, list: [same, same], new: 1}}}\ntasks: {demo: {template: base, fixture_data: {name: direct, list: [same]}}}");
            var data = result.Configuration!.Mapping["fixture_data"].Mapping;
            Assert.Equal("direct", data["name"].StringValue);
            Assert.Equal(3, data["list"].Items.Count);
            Assert.Equal(1, data["new"].IntegerValue);
        }

        [Fact]
        public void NestedTemplateQueueIsBreadthFirstAndMutatesOriginalList()
        {
            var result = Compile("templates: {a: {template: nested, fixture_items: [a]}, b: {fixture_items: [b]}, nested: {fixture_items: [nested]}}\ntasks: {demo: {template: [a, b]}}");
            Assert.Equal([1, 2, 3], result.AppliedTemplates);
            Assert.Equal(["a", "b", "global", "nested"], result.Configuration!.Mapping["template"].Items.Select(v => v.StringValue));
            Assert.Equal(["a", "b", "nested"], result.Configuration.Mapping["fixture_items"].Items.Select(v => v.StringValue));
        }

        [Fact]
        public void TaskAliasesSurviveCloneWhileTemplateNewKeysDeepCopySeparately()
        {
            var result = Compile("templates: {base: {fixture_data: {left: {items: [inherited]}}}}\ntasks: {demo: {template: base, fixture_data: {left: &same {items: [direct]}, right: *same}}}");
            var data = result.Configuration!.Mapping["fixture_data"].Mapping;
            Assert.Equal(data["left"].Digest(), data["right"].Digest());
            Assert.Equal(2, data["right"].Mapping["items"].Items.Count);
        }

        [Fact]
        public void CyclicTemplateReferencesAreBoundedByUpstreamQueueMembership()
        {
            var result = Compile("templates: {a: {template: b, fixture_items: [a]}, b: {template: a, fixture_items: [b]}}\ntasks: {demo: {template: a}}");
            Assert.Equal([1, 2], result.AppliedTemplates);
            Assert.Contains(result.Provenance, e => e.Kind == CompilationEventKind.ReferenceAlreadyQueued);
        }

        [Fact]
        public void ResultsAndProvenanceAreImmutableDetachedAndDeterministic()
        {
            const string input = "templates: {base: {fixture_items: [item]}}\ntasks: {demo: {template: base}}";
            var first = Compile(input); var second = Compile(input);
            Assert.Equal(first.Configuration!.Digest(), second.Configuration!.Digest());
            Assert.Equal(first.Provenance, second.Provenance);
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, ConfigurationValue>)first.Configuration.Mapping).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<ConfigurationValue>)first.Configuration.Mapping["fixture_items"].Items).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<int>)first.AppliedTemplates).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<CompilationEvent>)first.Provenance).Clear());
            Assert.NotSame(first.Configuration, second.Configuration);
            using var json = JsonDocument.Parse(first.Configuration.ToJson().GetRawText());
            Assert.Equal("item", json.RootElement.GetProperty("fixture_items")[0].GetString());
        }

        [Fact]
        public async Task ParallelCompilesShareNoMutableState()
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Compile("tasks: {demo: {fixture_data: [1, 1.0, true]}}"))));
            Assert.Single(results.Select(r => r.Configuration!.Digest()).Distinct());
        }

        [Fact]
        public void ScalarKindsRemainExplicitAndQuotedValuesStayStrings()
        {
            var result = Compile("tasks: {demo: {fixture_data: [1, 1.0, true, null, 'true', 010, 0x10, 1:02]}}")
                .Configuration!.Mapping["fixture_data"].Items;
            Assert.Equal(ConfigurationValueKind.Integer, result[0].Kind);
            Assert.Equal(ConfigurationValueKind.Float, result[1].Kind);
            Assert.Equal(ConfigurationValueKind.Boolean, result[2].Kind);
            Assert.Equal(ConfigurationValueKind.Null, result[3].Kind);
            Assert.Equal(ConfigurationValueKind.String, result[4].Kind);
            Assert.Equal(8, result[5].IntegerValue); Assert.Equal(16, result[6].IntegerValue); Assert.Equal(62, result[7].IntegerValue);
            Assert.NotEqual(result[0].Digest(), result[1].Digest());
        }

        [Fact]
        public void FailuresAndProvenanceContainNoInputDataAndNoPartialResult()
        {
            var result = OfflineTemplateCompiler.Compile("templates: {base: {fixture_data: {FIXTURE_SECRET: confidential}}}\ntasks: {demo: {template: base, fixture_data: secret}}", "demo");
            Assert.Equal(CompilationStatus.Conflict, result.Status);
            Assert.Null(result.Configuration);
            var metadata = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("FIXTURE_SECRET", metadata); Assert.DoesNotContain("confidential", metadata);
            Assert.DoesNotContain("base", metadata); Assert.DoesNotContain("demo", metadata);
            Assert.Equal(CompilationEventKind.Failed, result.Provenance[^1].Kind);
        }

        [Fact]
        public void PreCancelledCompilationStopsBeforeParsing()
        {
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var result = OfflineTemplateCompiler.Compile("malformed: [", "demo", cancellation: cancellation.Token);
            Assert.Equal(CompilationStatus.Cancelled, result.Status); Assert.Null(result.Configuration);
        }

        public static IEnumerable<object[]> LimitedCases()
        {
            yield return [new CompilerLimits(MaxBytes: 10), "tasks: {demo: {}}"];
            yield return [new CompilerLimits(MaxNodes: 2), "tasks: {demo: {}}"];
            yield return [new CompilerLimits(MaxDepth: 2), "tasks: {demo: {fixture_data: [1]}}"];
            yield return [new CompilerLimits(MaxOperations: 2), "tasks: {demo: {}}"];
            yield return [new CompilerLimits(MaxExpansions: 1), "templates: {base: {}}\ntasks: {demo: {template: [base, base]}}"];
            yield return [new CompilerLimits(MaxEvents: 2), "templates: {base: {}}\ntasks: {demo: {template: base}}"];
            yield return [new CompilerLimits(MaxTextLength: 3), "tasks: {demo: {}}"];
            yield return [new CompilerLimits(MaxOutputBytes: 10), "tasks: {demo: {}}"];
        }

        [Theory]
        [MemberData(nameof(LimitedCases))]
        public void EveryWorkAndOutputLimitFailsClosed(CompilerLimits limits, string yaml)
        {
            var result = OfflineTemplateCompiler.Compile(yaml, "demo", limits: limits);
            Assert.Equal(CompilationStatus.LimitExceeded, result.Status); Assert.Null(result.Configuration);
            Assert.True(result.Provenance.Count <= limits.MaxEvents);
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 0)]
        [InlineData(1_048_577, 4096)]
        public void InvalidLimitsReturnSafeDiagnostic(int bytes, int events)
        {
            var result = OfflineTemplateCompiler.Compile("tasks: {demo: {}}", "demo", limits: new(MaxBytes: bytes, MaxEvents: events));
            Assert.Equal(CompilationDiagnostic.InvalidLimits, result.Diagnostic); Assert.Null(result.Configuration);
        }

        [Fact]
        public void InvalidUtf16AndAliasExpansionAreRejectedWithoutMessages()
        {
            var result = OfflineTemplateCompiler.Compile("tasks: {demo: {fixture_text: '\ud800'}}", "demo");
            Assert.Equal(CompilationStatus.Invalid, result.Status);
            var escaped = OfflineTemplateCompiler.Compile("tasks: {demo: {fixture_text: \"\\ud800\"}}", "demo");
            Assert.Equal(CompilationStatus.Invalid, escaped.Status);
            var yaml = "tasks: {demo: {fixture_data: &a [item, item]}}";
            Assert.Equal(CompilationStatus.LimitExceeded, OfflineTemplateCompiler.Compile(yaml, "demo", limits: new(MaxOutputBytes: 32)).Status);
        }

        [Fact]
        public void RepeatedReferenceCandidateScansConsumeTheLogicalWorkBudget()
        {
            var names = Enumerable.Range(0, 200).Select(i => $"p{i}").ToArray();
            var yaml = "templates:\n  base: {template: [" + string.Join(",", Enumerable.Repeat("p199", 1000)) + "]}\n" +
                string.Concat(names.Select(name => $"  {name}: {{}}\n")) +
                "tasks: {demo: {template: [base," + string.Join(",", names) + "]}}";
            var result = OfflineTemplateCompiler.Compile(yaml, "demo", limits: new(MaxOperations: 50_000));
            Assert.Equal(CompilationStatus.LimitExceeded, result.Status);
            Assert.Contains(result.Provenance, item => item.Kind == CompilationEventKind.ReferenceAlreadyQueued);
            Assert.DoesNotContain(result.Provenance, item => item.Kind == CompilationEventKind.TemplateMerged);
        }

        [Fact]
        public void AliasInducedOutputDepthEitherProjectsSafelyOrFailsClosed()
        {
            var incoming = string.Concat(Enumerable.Repeat("{nested: ", 30)) + "value" + new string('}', 30);
            var succeeded = 0; var limited = 0;
            for (var depth = 20; depth <= 35; depth++)
            {
                var nested = string.Concat(Enumerable.Repeat("{nested: ", depth)) + "{items: *shared}" + new string('}', depth);
                var yaml = "templates: {base: {fixture_items: [" + incoming + "]}}\n" +
                    "tasks: {demo: {template: base, fixture_items: &shared [], fixture_data: " + nested + "}}";
                var result = OfflineTemplateCompiler.Compile(yaml, "demo");
                if (result.Status == CompilationStatus.Success)
                { Assert.Equal(JsonValueKind.Object, result.Configuration!.ToJson().ValueKind); succeeded++; }
                else
                { Assert.Equal(CompilationStatus.LimitExceeded, result.Status); Assert.Null(result.Configuration); limited++; }
            }
            Assert.True(succeeded > 0); Assert.True(limited > 0);
        }

        [Fact]
        public void CompilerHasNoApplicationProjectReferencesOrRuntimeInterfaces()
        {
            var assembly = typeof(OfflineTemplateCompiler).Assembly;
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name!.StartsWith("FlexGet.", StringComparison.Ordinal));
            Assert.DoesNotContain(assembly.GetExportedTypes(), type => type.IsInterface);
            Assert.Equal("synthetic-v1", OfflineTemplateCompiler.SchemaVersion);
        }

        private static TemplateCompilationResult Compile(string yaml)
        {
            var result = OfflineTemplateCompiler.Compile(yaml, "demo");
            Assert.Equal(CompilationStatus.Success, result.Status);
            return result;
        }
    }
}
