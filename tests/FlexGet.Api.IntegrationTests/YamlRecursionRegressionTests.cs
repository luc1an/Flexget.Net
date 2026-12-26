using System.Diagnostics;
using FlexGet.Api.Configuration;
using FlexGet.Configuration;
using FlexGet.TemplateCompiler;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// CVE-2026-142212 (GHSA-r5w3-c3gf-w53h): before YamlDotNet 18.1.2, loading a self-aliasing
/// collection used as a mapping key recursed in the node hash until the stack overflowed, which
/// ends the process and cannot be caught. Each case therefore runs in its own child process with a
/// bounded wait, so a regression fails this test instead of terminating the test host.
/// </summary>
public sealed class YamlRecursionRegressionTests
{
    private const string Mode = "--yaml-recursion-cve-2026-142212";

    private static readonly Dictionary<string, string> Documents = new(StringComparer.Ordinal)
    {
        ["sequence-key"] = "? &a [*a]\n: x\n",
        ["mapping-key"] = "? &a {k: *a}\n: x\n",
        ["task-sequence-key"] = "tasks:\n  t:\n    ? &a [*a]\n    : x\n",
    };

    [Theory]
    [InlineData("library", "sequence-key", "loaded")]
    [InlineData("library", "mapping-key", "loaded")]
    [InlineData("library", "task-sequence-key", "loaded")]
    [InlineData("tasks", "sequence-key", "refused InvalidDataException")]
    [InlineData("tasks", "mapping-key", "refused InvalidDataException")]
    [InlineData("tasks", "task-sequence-key", "refused InvalidDataException")]
    [InlineData("template", "sequence-key", "refused")]
    [InlineData("template", "task-sequence-key", "refused")]
    public async Task ASelfAliasingKeyNeitherEndsTheProcessNorIsAccepted(string reader, string document, string expected)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(LedgerProcess).Assembly.Location);
        start.ArgumentList.Add(Mode); start.ArgumentList.Add(reader); start.ArgumentList.Add(document);
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var line = (await output).Trim();
            Assert.True(process.ExitCode == 0, $"The child process ended with {process.ExitCode}: {line} {(await error).Trim()}");
            if (expected == "refused") Assert.StartsWith("refused ", line);
            else Assert.Equal(expected, line);
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    /// <summary>The child: reads one synthetic document and prints what happened. A stack overflow prints nothing.</summary>
    internal static int Child(string reader, string document)
    {
        var yaml = Documents[document];
        try
        {
            switch (reader)
            {
                case "library":
                    _ = YamlConfigurationReader.Read(new StringReader(yaml));
                    Console.WriteLine("loaded");
                    break;
                case "tasks":
                    _ = TaskYamlMetadata.Read(yaml);
                    Console.WriteLine("accepted");
                    break;
                case "template":
                    var result = OfflineTemplateCompiler.Compile(yaml, "t");
                    Console.WriteLine(result.Status == CompilationStatus.Success ? "accepted" : $"refused {result.Status} {result.Diagnostic}");
                    break;
                default: return 2;
            }
        }
        catch (Exception e) { Console.WriteLine("refused " + e.GetType().Name); }
        return 0;
    }

    internal static bool Handles(string[] args) => args.Length == 3 && args[0] == Mode;
}
