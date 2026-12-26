using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FlexGet.ConfigPreview;
using FlexGet.ConfigurationPreview;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class ConfigurationPreviewSecurityTests
    {
        public static IEnumerable<object[]> ReferenceCases() => JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures/real-template-cases.json"))).RootElement.EnumerateArray()
            .Select(item => new object[] { item.GetProperty("id").GetString()!, item.GetRawText() });

        [Theory, MemberData(nameof(ReferenceCases))]
        public void MatchesPinnedUpstreamGolden(string id, string fixtureJson)
        {
            _ = id;
            using var document = JsonDocument.Parse(fixtureJson);
            var fixture = document.RootElement;
            var result = TaskPreviewReader.Compare(fixture.GetProperty("yaml").GetString()!, fixture.GetProperty("task").GetString()!);
            var expected = fixture.GetProperty("expected");
            Assert.Equal(expected.GetProperty("status").GetString(), result.Status.ToString());
            Assert.Equal(expected.GetProperty("diagnostic").GetString(), result.Diagnostic.ToString());
            Assert.Equal(expected.GetProperty("digest").GetString(), result.Configuration?.Digest());
            Assert.Equal(expected.GetProperty("appliedTemplates").EnumerateArray().Select(x => x.GetInt32()), result.AppliedTemplates);
        }

        [Fact]
        public void ReportIsDeterministicAndNeverContainsValuesOrFingerprints()
        {
            const string yaml = """
                tasks:
                  PRIVATE_JOB:
                    template: PRIVATE_BASE
                    rss: https://127.0.0.1:1/?passkey=URL_SECRET
                    _transmission: {password: DISABLED_SECRET}
                templates:
                  PRIVATE_BASE:
                    transmission: {password: PASSWORD_SECRET}
                    notify: {email: alice@example.invalid}
                    private_plugin: token-secret
                """;
            // A custom identifier is masked even when supported template expansion succeeds.
            Assert.True(TaskPreviewReader.Preview(yaml).TemplateExpansionVerified);
            var first = JsonSerializer.Serialize(TaskPreviewReader.Preview(yaml));
            Assert.Equal(first, JsonSerializer.Serialize(TaskPreviewReader.Preview(yaml)));
            foreach (var value in new[] { "PRIVATE_JOB", "PRIVATE_BASE", "URL_SECRET", "DISABLED_SECRET", "PASSWORD_SECRET",
                         "alice@example.invalid", "private_plugin", "token-secret", "Digest", "127.0.0.1" })
                Assert.DoesNotContain(value, first);
        }

        [Theory]
        [InlineData("tasks: {demo: {rss: x, rss: y}}")]
        [InlineData("tasks: {demo: {rss: x, 'rss': y}}")]
        [InlineData("templates: {a: {rss: {key: x, 'key': y}}}\ntasks: {demo: {}}")]
        [InlineData("tasks: {demo: {rss: &loop [*loop]}}")]
        [InlineData("tasks: {demo: {rss: [unterminated}")]
        [InlineData("tasks: {demo: {}}\n---\ntasks: {}")]
        public void InvalidYamlErrorsAreConstant(string yaml)
        {
            Assert.Equal("Invalid configuration preview input.", Assert.Throws<InvalidDataException>(() => TaskPreviewReader.Preview(yaml)).Message);
        }

        [Theory]
        [InlineData("!include private-token")]
        [InlineData("!!python/object:secret {}")]
        [InlineData("2001-01-01")]
        [InlineData("!!binary YWJj")]
        [InlineData(".nan")]
        public void UnsupportedConstructsNeverBecomeEffective(string value)
        {
            var report = TaskPreviewReader.Preview("tasks: {demo: {rss: " + value + "}}");
            Assert.False(report.TemplateExpansionVerified);
            Assert.Empty(report.Tasks);
            Assert.Contains("unsupported-yaml-scalar-or-tag", report.Diagnostics);
        }

        [Theory]
        [InlineData("true")]
        [InlineData("null")]
        [InlineData("[false]")]
        [InlineData("{name: secret}")]
        public void TemplateControlSchemaIsEnforced(string control)
        {
            var task = Assert.Single(TaskPreviewReader.Preview("tasks: {demo: {template: " + control + "}}").Tasks);
            Assert.False(task.TemplateExpanded);
            Assert.Empty(task.EffectivePlugins);
            Assert.Contains("invalid-template-control", task.Blockers);
        }

        [Fact]
        public void NullTemplateIsEmptyButNullTaskIsInvalid()
        {
            var report = TaskPreviewReader.Preview("templates: {a: null}\ntasks: {valid: {template: a}, invalid: null}");
            Assert.True(report.Tasks[0].TemplateExpanded);
            Assert.Empty(report.Tasks[0].AppliedTemplateIds);
            Assert.False(report.Tasks[1].TemplateExpanded);
        }

        [Fact]
        public void DisabledPluginsNeverAppearReadyAndUnknownNamesAreMasked()
        {
            var task = Assert.Single(TaskPreviewReader.Preview("tasks: {demo: {_transmission: {password: secret}, custom: x, seen: true, rss: x}}").Tasks);
            Assert.Equal(1, task.DisabledDeclaredPluginCount);
            Assert.DoesNotContain("transmission", task.EffectivePlugins);
            Assert.Contains("unknown_plugin", task.EffectivePlugins);
            Assert.All(task.PluginReadiness, plugin => Assert.False(plugin.OfflineDecisionSupported));
            Assert.Contains("captured-rss-bytes", task.RequiredExternalInputs);
            Assert.Contains("synthetic-history-snapshot", task.RequiredPersistentState);
            Assert.Contains("task-execution-disabled", task.Blockers);
        }

        [Fact]
        public void FailedExpansionKeepsDeclaredReadinessDistinctFromEffectivePlugins()
        {
            var task = Assert.Single(TaskPreviewReader.Preview("tasks: {demo: {template: missing, rss: private-url, seen: true}}").Tasks);
            Assert.Empty(task.EffectivePlugins);
            Assert.All(task.PluginReadiness, plugin => Assert.False(plugin.TemplateExpanded));
            Assert.Contains("captured-rss-bytes", task.RequiredExternalInputs);
            Assert.Contains("synthetic-history-snapshot", task.RequiredPersistentState);
            Assert.Contains("missing-template-reference", task.Blockers);
        }

        [Fact]
        public void CancellationAndResourceLimitsAreBounded()
        {
            Assert.Throws<OperationCanceledException>(() => TaskPreviewReader.Preview("tasks: {}", new CancellationToken(true)));
            Assert.Contains("resource-limit", TaskPreviewReader.Preview(new string('a', 1_048_577)).Diagnostics);
            var large = "tasks: {demo: {rss: " + new string('[', 66) + "x" + new string(']', 66) + "}}";
            Assert.Contains("resource-limit", TaskPreviewReader.Preview(large).Diagnostics);
            var yaml = "templates: {a: {quality: [" + string.Join(',', Enumerable.Repeat("item", 300)) + "]}}\ntasks: {demo: {template: [" + string.Join(',', Enumerable.Repeat("a", 300)) + "]}}";
            var task = Assert.Single(TaskPreviewReader.Preview(yaml).Tasks);
            Assert.False(task.TemplateExpanded);
            Assert.Empty(task.EffectivePlugins);
            Assert.Contains("resource-limit", task.Blockers);
        }

        [Fact]
        public void PureCompilerHasNoRuntimeServices()
        {
            var references = typeof(TaskPreviewReader).Assembly.GetReferencedAssemblies().Select(x => x.Name!).ToArray();
            foreach (var forbidden in new[] { "FlexGet.Api", "FlexGet.Persistence", "FlexGet.Worker", "FlexGet.OfflinePipeline", "System.Net.Http" })
                Assert.DoesNotContain(forbidden, references);
            // The authenticated captured-RSS endpoint now hosts this pure compiler.
            Assert.Contains(typeof(FlexGet.Api.Configuration.ConfiguredTaskReader).Assembly.GetReferencedAssemblies(),
                item => item.Name == "FlexGet.ConfigurationPreview");
        }

        [Fact]
        public void CliReadsOnlyExplicitCopyAndDoesNotContactEndpointsOrDatabase()
        {
            using var files = new LocalFiles();
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                File.WriteAllText(files.Source, $"tasks: {{private_task: {{rss: 'http://127.0.0.1:{port}/?secret=MARKER', transmission: {{host: localhost, password: MARKER}}}}}}");
                var before = SHA256.HashData(File.ReadAllBytes(files.Source));
                var result = files.Run();
                Assert.Equal(0, result.Code);
                Assert.DoesNotContain("MARKER", result.Output + result.Error + File.ReadAllText(files.Target));
                Assert.False(listener.Pending());
                Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(files.Source)));
                Assert.Equal(2, Directory.GetFiles(files.Root).Length);
                Assert.False(JsonDocument.Parse(File.ReadAllText(files.Target)).RootElement.GetProperty("sideEffectsEnabled").GetBoolean());
                if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(files.Target));
                else
                {
                    var acl = new FileInfo(files.Target).GetAccessControl();
                    Assert.True(acl.AreAccessRulesProtected);
                    var owner = WindowsIdentity.GetCurrent().User;
                    foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                        Assert.Equal(owner, rule.IdentityReference);
                }
            }
            finally { listener.Stop(); }
        }

        [Fact]
        public void CliRejectsTraversalOverlapExistingFilesDirectoriesAndBadEncoding()
        {
            using var files = new LocalFiles();
            File.WriteAllText(files.Source, "tasks: {demo: {}}");
            foreach (var target in new[] { files.Source, files.Root, Path.Combine(files.Root, "child", "..", "preview.json") })
                Assert.Equal(1, files.Run(target: target).Code);
            File.WriteAllText(files.Target, "PRIVATE_EXISTING");
            Assert.Equal(1, files.Run().Code);
            Assert.Equal("PRIVATE_EXISTING", File.ReadAllText(files.Target));
            File.Delete(files.Target);
            File.WriteAllBytes(files.Source, [0xff, 0xfe, 0xff]);
            var failed = files.Run();
            Assert.Equal(1, failed.Code);
            Assert.Equal("Configuration preview failed; no private details emitted." + Environment.NewLine, failed.Error);
            Assert.False(File.Exists(files.Target));
        }

        [Fact]
        public void CliRejectsSymlinkAncestorsAndHardlinkedExistingOutput()
        {
            using var files = new LocalFiles();
            File.WriteAllText(files.Source, "tasks: {demo: {}}");
            var links = Path.Combine(files.Root, "link");
            if (OperatingSystem.IsWindows()) Link("/J", links, files.Root);
            else Directory.CreateSymbolicLink(links, files.Root);
            try
            {
                Assert.Equal(1, files.Run(source: Path.Combine(links, "source.yml")).Code);
                Assert.Equal(1, files.Run(target: Path.Combine(links, "preview.json")).Code);
            }
            finally { Directory.Delete(links); }
            if (OperatingSystem.IsWindows()) Link("/H", files.Target, files.Source);
            else
            {
                using var process = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { files.Source, files.Target } });
                process!.WaitForExit(); Assert.Equal(0, process.ExitCode);
            }
            Assert.Equal(1, files.Run().Code);
            Assert.Equal("tasks: {demo: {}}", File.ReadAllText(files.Source));
        }

        [Fact]
        public void CliRequiresIgnoredRepositoryOutputAndHonorsCancellation()
        {
            using var files = new LocalFiles();
            Directory.CreateDirectory(Path.Combine(files.Root, ".git"));
            File.WriteAllText(files.Source, "tasks: {demo: {}}");
            Assert.Equal(1, files.Run().Code);
            var ignored = Path.Combine(files.Root, ".artifacts");
            Directory.CreateDirectory(ignored);
            var target = Path.Combine(ignored, "preview.json");
            Assert.Equal(1, files.Run(target: target, cancellation: new CancellationToken(true)).Code);
            Assert.False(File.Exists(target));
            Assert.Equal(0, files.Run(target: target).Code);
        }

        [Fact]
        public void UnixSymlinkFilesAndDeniedPermissionsFailClosed()
        {
            if (OperatingSystem.IsWindows()) return; // Windows junction/ACL checks above exercise its native primitives.
            using var files = new LocalFiles();
            File.WriteAllText(files.Source, "tasks: {demo: {}}");
            var alias = Path.Combine(files.Root, "alias.yml");
            File.CreateSymbolicLink(alias, files.Source);
            Assert.Equal(1, files.Run(source: alias).Code);
            File.Delete(alias);
            File.SetUnixFileMode(files.Source, UnixFileMode.None);
            try { Assert.Equal(1, files.Run().Code); }
            finally { File.SetUnixFileMode(files.Source, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            File.SetUnixFileMode(files.Root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { Assert.Equal(1, files.Run().Code); }
            finally { File.SetUnixFileMode(files.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }

        private static void Link(string mode, string link, string target)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe")
            { ArgumentList = { "/c", "mklink", mode, link, target }, RedirectStandardOutput = true, RedirectStandardError = true });
            process!.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        private sealed class LocalFiles : IDisposable
        {
            public string Root { get; } = Path.Combine(Path.GetTempPath(), "flexget-preview-" + Guid.NewGuid().ToString("N"));
            public string Source => Path.Combine(Root, "source.yml");
            public string Target => Path.Combine(Root, "preview.json");
            public LocalFiles() => Directory.CreateDirectory(Root);
            public (int Code, string Output, string Error) Run(string? source = null, string? target = null, CancellationToken cancellation = default)
            {
                using var stdout = new StringWriter(); using var stderr = new StringWriter();
                var code = PreviewCommand.Run(["--config-copy", source ?? Source, "--report", target ?? Target], stdout, stderr, cancellation);
                return (code, stdout.ToString(), stderr.ToString());
            }
            public void Dispose() => Directory.Delete(Root, true);
        }
    }
}
