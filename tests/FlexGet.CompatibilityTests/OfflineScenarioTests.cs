using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlexGet.ConfigurationPreview;
using FlexGet.DecisionPreview;
using FlexGet.DecisionPreview.Cli;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class OfflineScenarioTests
    {
        private static string Root => Path.Combine(AppContext.BaseDirectory, "Fixtures/offline-scenarios");
        public static IEnumerable<object[]> Scenarios() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "matrix.json")))
            .RootElement.GetProperty("scenarios").EnumerateArray().Select(row => new object[] { row.GetProperty("id").GetString()!, row.GetRawText() });

        [Theory, MemberData(nameof(Scenarios))]
        public void FilesToPrivateReportMatchDecisionsProvenanceAndSourceEvidence(string id, string json)
        {
            using var rowDocument = JsonDocument.Parse(json);
            var row = rowDocument.RootElement;
            var manifest = Path.Combine(Root, id + ".scenario.json");
            var sources = new[] { manifest, Path.Combine(Root, row.GetProperty("configuration").GetString()!),
                Path.Combine(Root, row.GetProperty("input").GetString()!), Path.Combine(Root, row.GetProperty("state").GetString()!) };
            var before = sources.Select(path => SHA256.HashData(File.ReadAllBytes(path))).ToArray();
            using var temporary = new PrivateDirectory();
            var first = Path.Combine(temporary.Path, "first.json");
            var second = Path.Combine(temporary.Path, "second.json");
            using var stdout = new StringWriter(); using var stderr = new StringWriter();
            Assert.Equal(0, DecisionPreviewCommand.Run(["--scenario", manifest, "--report", first], stdout, stderr));
            Assert.Equal(0, DecisionPreviewCommand.Run(["--scenario", manifest, "--report", second], stdout, stderr));
            Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
            Assert.DoesNotContain((byte)13, File.ReadAllBytes(first));
            Assert.Equal((byte)10, File.ReadAllBytes(first)[^1]);
            Assert.Empty(stderr.ToString());
            for (int i = 0; i < sources.Length; i++) Assert.Equal(before[i], SHA256.HashData(File.ReadAllBytes(sources[i])));
            Assert.Equal(2, Directory.GetFiles(temporary.Path).Length);
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first));
            using var actualDocument = JsonDocument.Parse(File.ReadAllText(first));
            var actual = actualDocument.RootElement;
            using var expectedDocument = JsonDocument.Parse(File.ReadAllText(manifest));
            Assert.True(JsonElement.DeepEquals(expectedDocument.RootElement.GetProperty("expected"), actual));
            Assert.Equal(row.GetProperty("taskId").GetString(), actual.GetProperty("taskId").GetString());
            Assert.False(actual.GetProperty("fullRuntimeSupported").GetBoolean()); Assert.False(actual.GetProperty("sideEffectsEnabled").GetBoolean());
            var entries = actual.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(row.GetProperty("assertions").GetProperty("decisions").EnumerateArray().Select(e => e.GetString()), entries.Select(e => e.GetProperty("decision").GetString()));
            var codes = actual.GetProperty("issues").EnumerateArray().Concat(entries.SelectMany(e => e.GetProperty("blockers").EnumerateArray())).Select(i => i.GetProperty("code").GetString()).ToArray();
            foreach (var code in row.GetProperty("assertions").GetProperty("codes").EnumerateArray()) Assert.Contains(code.GetString(), codes);
            foreach (var entry in entries)
            {
                Assert.NotEmpty(entry.GetProperty("provenance").EnumerateArray());
                Assert.All(entry.GetProperty("potentialActions").EnumerateArray(), action => Assert.Equal("Disabled", action.GetProperty("status").GetString()));
            }
            if (!row.GetProperty("sourceVerified").GetBoolean()) return;
            using var evidenceDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "reference-evidence.json")));
            var evidence = evidenceDocument.RootElement.GetProperty("scenarios").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
            var expected = evidence.GetProperty("comparison");
            Assert.Equal(expected.GetProperty("decisions").EnumerateArray().Select(e => e.GetString()), entries.Select(e => e.GetProperty("observedDecision").GetString()));
            for (int i = 0; i < entries.Length; i++)
            {
                var provenance = entries[i].GetProperty("provenance").EnumerateArray().ToArray();
                var stages = provenance.Where(p => p.GetProperty("evaluated").GetBoolean() && p.GetProperty("plugin").GetString() is not ("template" or "captured-input"))
                    .Select(p => new[] { p.GetProperty("plugin").GetString(), p.GetProperty("before").GetString(), p.GetProperty("after").GetString() }).ToArray();
                Assert.Equal(expected.GetProperty("stages")[i].EnumerateArray().Select(s => s.EnumerateArray().Select(e => e.GetString()).ToArray()).ToArray(), stages);
                Assert.Equal(expected.GetProperty("qualityRules")[i].EnumerateArray().Select(e => e.GetString()),
                    provenance.FirstOrDefault(p => p.GetProperty("plugin").GetString() == "quality") is { ValueKind: JsonValueKind.Object } quality
                        ? quality.GetProperty("ruleIds").EnumerateArray().Select(e => e.GetString()) : []);
                Assert.Equal(expected.GetProperty("provisional")[i].GetBoolean(), entries[i].GetProperty("provisional").GetBoolean());
                Assert.True(JsonElement.DeepEquals(expected.GetProperty("series")[i], entries[i].GetProperty("seriesIdentified")));
            }
            var graph = TaskPreviewReader.Preview(File.ReadAllText(sources[1]));
            var task = graph.Tasks.Single(t => t.Id == row.GetProperty("taskId").GetString());
            Assert.Equal(evidence.GetProperty("templateIds").EnumerateArray().Select(e => e.GetString()), task.AppliedTemplateIds);
            Assert.Equal(evidence.GetProperty("effectivePlugins").EnumerateArray().Select(e => e.GetString()), task.EffectivePlugins);
        }

        [Fact]
        public void StructuralFixtureMatchesPublishedInventoryAndProjectionIsExplicit()
        {
            var graph = TaskPreviewReader.Preview(File.ReadAllText(Path.Combine(Root, "configurations/full-structure.synthetic.yml")));
            using var inventory = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/phase-5a-inventory.json")));
            var tasks = inventory.RootElement.GetProperty("configurationGraph").GetProperty("tasks").EnumerateArray().ToArray();
            Assert.Equal(2, graph.TaskCount); Assert.Equal(4, graph.TemplateCount);
            for (int i = 0; i < tasks.Length; i++)
            {
                Assert.Equal(tasks[i].GetProperty("declaredPlugins").EnumerateArray().Select(e => e.GetString()), graph.Tasks[i].DeclaredPlugins);
                Assert.Equal(tasks[i].GetProperty("effectiveDeclaredPlugins").EnumerateArray().Select(e => e.GetString()), graph.Tasks[i].EffectivePlugins);
                Assert.Equal(tasks[i].GetProperty("appliedTemplatesInOrder").EnumerateArray().Select(e => e.GetString()), graph.Tasks[i].AppliedTemplateIds);
            }
            var projection = TaskPreviewReader.Preview(File.ReadAllText(Path.Combine(Root, "configurations/supported-projection.synthetic.yml")));
            Assert.Contains("exists_series", graph.Tasks[1].EffectivePlugins);
            Assert.DoesNotContain("exists_series", projection.Tasks[1].EffectivePlugins);
            using var matrix = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "matrix.json")));
            var rows = matrix.RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
            Assert.Equal(63, rows.Length); Assert.Equal(47, rows.Count(r => r.GetProperty("sourceVerified").GetBoolean()));
            foreach (var task in new[] { "T1", "T2" })
            {
                var categories = rows.Where(r => r.GetProperty("taskId").GetString() == task).Select(r => r.GetProperty("category").GetString()).ToArray();
                foreach (var category in new[] { "new-empty-state", "previously-seen", "quality-match", "quality-reject", "missing-feed-metadata", "retry-wait", "retry-clock-boundary", "retry-exhausted", "simultaneous-filters", "missing-state", "unsupported-quality", "missing-template", "template-reversed", "ambiguous-state-with-missing-metadata" })
                    Assert.Contains(category, categories);
            }
        }

        [Theory]
        [InlineData("taskId", "private-task")]
        [InlineData("taskId", "T1\n")]
        [InlineData("taskId", "T999")]
        [InlineData("configuration", "../PRIVATE_SECRET.yml")]
        [InlineData("configuration", "/PRIVATE_SECRET.yml")]
        [InlineData("input", "inputs/../PRIVATE_SECRET.json")]
        [InlineData("state", "https://PRIVATE_HOST/state.json")]
        [InlineData("inputFormat", "network")]
        public void InvalidScenarioFieldsFailBeforeCreatingReport(string field, string value)
        {
            using var fixture = new ScenarioCopy();
            fixture.Document[field] = value;
            fixture.Write();
            Assert.Equal(1, fixture.Run()); Assert.False(File.Exists(fixture.Report));
            Assert.DoesNotContain("PRIVATE", fixture.Stdout.ToString() + fixture.Stderr.ToString());
        }

        [Fact]
        public void InvalidExpectedUnknownDuplicateOversizedAndMissingFilesAreRefused()
        {
            using var fixture = new ScenarioCopy();
            fixture.Document["expected"]!["sideEffectsEnabled"] = true;
            fixture.Write(); Assert.Equal(1, fixture.Run());
            fixture.Reset(); fixture.Document["expected"]!["entries"]![0]!["decision"] = "Accepted";
            fixture.Write(); Assert.Equal(1, fixture.Run());
            fixture.Reset(); fixture.Document["unknown"] = "PRIVATE_SECRET";
            fixture.Write(); Assert.Equal(1, fixture.Run());
            fixture.Reset(); File.WriteAllText(fixture.Manifest, "{\"profile\":\"a\",\"profile\":\"b\"}"); Assert.Equal(1, fixture.Run());
            File.WriteAllText(fixture.Manifest, new string('x', 1_048_577)); Assert.Equal(1, fixture.Run());
            fixture.Reset(); File.Delete(fixture.State); Assert.Equal(1, fixture.Run());
            File.WriteAllText(fixture.State, "{malformed PRIVATE_SECRET"); Assert.Equal(1, fixture.Run());
            Assert.False(File.Exists(fixture.Report));
        }

        [Theory]
        [InlineData("configuration")]
        [InlineData("input")]
        [InlineData("state")]
        public void OversizedReferencedFilesFailWithoutOutput(string field)
        {
            using var fixture = new ScenarioCopy();
            var path = Path.Combine(fixture.Directory, fixture.Document[field]!.GetValue<string>());
            File.WriteAllText(path, new string('x', 1_048_577));
            var before = SHA256.HashData(File.ReadAllBytes(path));
            Assert.Equal(1, fixture.Run()); Assert.False(File.Exists(fixture.Report));
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
        }

        [Fact]
        public void LimitedScenarioEvaluationReturnsNoPartialDecisions()
        {
            using var fixture = new ScenarioCopy();
            var config = File.ReadAllText(Path.Combine(fixture.Directory, "copy.synthetic.yml"));
            var request = new DecisionPreviewRequest("T1", PreviewInputJson.ReadInput(File.ReadAllText(Path.Combine(fixture.Directory, "input.json"))),
                PreviewInputJson.ReadState(File.ReadAllText(fixture.State)), PreviewInputJson.Clock("2026-10-24T12:00:00Z"), "seen-first");
            var report = DecisionPreviewEngine.Preview(config, request, new(MaxWork: 1));
            Assert.Equal(PreviewStatus.LimitExceeded, report.Status);
            Assert.Empty(report.Entries); Assert.False(report.Progress.PipelineEvaluated);
            Assert.False(report.SideEffectsEnabled); Assert.False(report.FullRuntimeSupported);
            Assert.False(File.Exists(fixture.Report));
        }

        [Fact]
        public void ScenarioProtectsAllSourcesExistingOutputAndCancellation()
        {
            using var fixture = new ScenarioCopy();
            var original = File.ReadAllBytes(fixture.Manifest);
            Assert.Equal(1, fixture.Run(output: fixture.Manifest));
            Assert.Equal(original, File.ReadAllBytes(fixture.Manifest));
            Assert.Equal(1, fixture.Run(output: fixture.State));
            Assert.Equal(1, fixture.Run(cancellation: new(true)));
            Assert.False(File.Exists(fixture.Report));
            Assert.Equal(0, fixture.Run()); var report = File.ReadAllBytes(fixture.Report);
            Assert.Equal(1, fixture.Run()); Assert.Equal(report, File.ReadAllBytes(fixture.Report));
            Assert.DoesNotContain(fixture.Directory, System.Text.Encoding.UTF8.GetString(report));
        }

        [Fact]
        public void ScenarioRejectsSymlinkAncestorsAndExistingHardlinkedOutput()
        {
            using var fixture = new ScenarioCopy();
            var link = Path.Combine(fixture.Directory, "linked");
            if (OperatingSystem.IsWindows()) Link("/J", link, fixture.Directory);
            else System.IO.Directory.CreateSymbolicLink(link, fixture.Directory);
            try
            {
                var original = fixture.Document["state"]!.GetValue<string>();
                fixture.Document["state"] = "linked/state.json"; fixture.Write();
                Assert.Equal(1, fixture.Run());
                fixture.Document["state"] = original; fixture.Write();
                Assert.Equal(1, fixture.Run(output: Path.Combine(link, "report.json")));
            }
            finally { System.IO.Directory.Delete(link); }
            if (OperatingSystem.IsWindows()) Link("/H", fixture.Report, fixture.Manifest);
            else { using var process = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { fixture.Manifest, fixture.Report } }); process!.WaitForExit(); Assert.Equal(0, process.ExitCode); }
            var before = File.ReadAllBytes(fixture.Manifest); Assert.Equal(1, fixture.Run());
            Assert.Equal(before, File.ReadAllBytes(fixture.Manifest));
        }

        [Fact]
        public void PrivateScenarioDataStaysLocalWithNoNetworkOrExtraWrites()
        {
            using var fixture = new ScenarioCopy();
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try
            {
                var config = Path.Combine(fixture.Directory, "copy.synthetic.yml");
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                File.WriteAllText(config, $"tasks: {{PRIVATE_TASK: {{seen: false, retry_failed: false, rss: 'http://127.0.0.1:{port}/?passkey=PRIVATE_TOKEN', quality: 1080p, transmission: {{password: PRIVATE_PASSWORD}}}}}}");
                var input = Path.Combine(fixture.Directory, "input.json");
                File.WriteAllText(input, "{\"profile\":\"captured-preview-v1\",\"entries\":[{\"title\":\"PRIVATE_TITLE.720p\",\"url\":\"http://127.0.0.1:1/PRIVATE_URL\",\"files\":[\"PRIVATE_PATH\"]}]}");
                var request = new DecisionPreviewRequest("T1", PreviewInputJson.ReadInput(File.ReadAllText(input)), PreviewInputJson.ReadState(File.ReadAllText(fixture.State)), PreviewInputJson.Clock("2026-10-24T12:00:00Z"), "seen-first");
                fixture.Document["expected"] = JsonNode.Parse(JsonSerializer.Serialize(DecisionPreviewEngine.Preview(File.ReadAllText(config), request), ReportOptions())); fixture.Write();
                var sources = new[] { fixture.Manifest, config, input, fixture.State };
                var hashes = sources.Select(path => SHA256.HashData(File.ReadAllBytes(path))).ToArray();
                int count = System.IO.Directory.GetFiles(fixture.Directory).Length;
                Assert.Equal(0, fixture.Run()); Assert.False(listener.Pending());
                Assert.Equal(count + 1, System.IO.Directory.GetFiles(fixture.Directory).Length);
                for (int i = 0; i < sources.Length; i++) Assert.Equal(hashes[i], SHA256.HashData(File.ReadAllBytes(sources[i])));
                var payload = File.ReadAllText(fixture.Report) + fixture.Stdout + fixture.Stderr;
                foreach (var secret in new[] { "PRIVATE_TASK", "PRIVATE_TOKEN", "PRIVATE_PASSWORD", "PRIVATE_TITLE", "PRIVATE_URL", "PRIVATE_PATH", fixture.Directory }) Assert.DoesNotContain(secret, payload);
            }
            finally { listener.Stop(); }
        }

        private static JsonSerializerOptions ReportOptions() => new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        private static void Link(string mode, string link, string target)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", mode, link, target }, RedirectStandardOutput = true, RedirectStandardError = true });
            process!.WaitForExit(); Assert.Equal(0, process.ExitCode);
        }
        private sealed class PrivateDirectory : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flexget-scenario-" + Guid.NewGuid().ToString("N"));
            public PrivateDirectory() => System.IO.Directory.CreateDirectory(Path);
            public void Dispose() => System.IO.Directory.Delete(Path, true);
        }
        private sealed class ScenarioCopy : IDisposable
        {
            private readonly PrivateDirectory temporary = new();
            public string Directory => temporary.Path;
            public string Manifest => Path.Combine(Directory, "scenario.json");
            public string Report => Path.Combine(Directory, "report.json");
            public string State => Path.Combine(Directory, "state.json");
            public JsonObject Document { get; private set; } = null!;
            public StringWriter Stdout { get; } = new(); public StringWriter Stderr { get; } = new();
            public ScenarioCopy() => Reset();
            public void Reset()
            {
                var original = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "S01.scenario.json")))!.AsObject();
                File.Copy(Path.Combine(Root, original["configuration"]!.GetValue<string>()), Path.Combine(Directory, "copy.synthetic.yml"), true);
                var entryInput = new { profile = "captured-preview-v1", entries = new[] { new { title = "Fixture.Movie.720p", url = "https://fixture.invalid/item" } } };
                File.WriteAllText(Path.Combine(Directory, "input.json"), JsonSerializer.Serialize(entryInput));
                File.Copy(Path.Combine(Root, original["state"]!.GetValue<string>()), State, true);
                Document = original; Document["configuration"] = "copy.synthetic.yml"; Document["input"] = "input.json"; Document["inputFormat"] = "entries"; Document["state"] = "state.json";
                var request = new DecisionPreviewRequest("T1", PreviewInputJson.ReadInput(File.ReadAllText(Path.Combine(Directory, "input.json"))), PreviewInputJson.ReadState(File.ReadAllText(State)), PreviewInputJson.Clock("2026-10-24T12:00:00Z"), "seen-first");
                Document["expected"] = JsonNode.Parse(JsonSerializer.Serialize(DecisionPreviewEngine.Preview(File.ReadAllText(Path.Combine(Directory, "copy.synthetic.yml")), request), ReportOptions()));
                Write();
            }
            public void Write() => File.WriteAllText(Manifest, Document.ToJsonString());
            public int Run(string? output = null, CancellationToken cancellation = default) => DecisionPreviewCommand.Run(["--scenario", Manifest, "--report", output ?? Report], Stdout, Stderr, cancellation);
            public void Dispose() { Stdout.Dispose(); Stderr.Dispose(); temporary.Dispose(); }
        }
    }
}
