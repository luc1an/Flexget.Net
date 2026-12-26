using System.Text;
using FlexGet.ConfigurationPreview;
using YamlDotNet.Core;

namespace FlexGet.Api.Configuration;

public sealed record ConfigurationIssue(string Code, string Category, string Message, long? Line = null, long? Column = null);
public sealed record ConfigurationValidation(bool Valid, bool? YamlValid, int TaskCount,
    ConfigurationIssue[] Errors, ConfigurationIssue[] Warnings, string ValidationScope = "FlexGet.NET structural subset; upstream schema unverified");

internal static class ConfigurationEditor
{
    internal static ConfigurationValidation Validate(string yaml, CancellationToken cancellation)
    {
        ConfigurationValidation Error(string code, string category, string message, bool? yamlValid = null, long? line = null, long? column = null) =>
            new(false, yamlValid, 0, [new(code, category, message, line, column)], []);
        try
        {
            if (new UTF8Encoding(false, true).GetByteCount(yaml) > TaskYamlMetadata.MaximumBytes)
                return Error("configuration-too-large", "limit", "Configuration exceeds the 1 MiB UTF-8 limit.");
            cancellation.ThrowIfCancellationRequested();
            var tasks = TaskYamlMetadata.Read(yaml.TrimStart('\uFEFF'));
            var warnings = new List<ConfigurationIssue>
            {
                new("partial-validation", "compatibility", "Plugin schemas and full upstream FlexGet compatibility are not validated. Saving does not authorize execution.")
            };
            var preview = TaskPreviewReader.Preview(yaml.TrimStart('\uFEFF'), cancellation);
            if (preview.Tasks.Any(task => task.ExpansionStatus is "Invalid" or "Conflict" or "LimitExceeded") || preview.Diagnostics.Contains("resource-limit"))
                return Error("task-template-invalid", "structure", "Check task/template mappings, references and merge conflicts; template expansion must remain within supported limits.", true);
            if (preview.Tasks.Any(task => !task.TemplateExpanded || task.DeclaredPlugins.Contains("unknown_plugin")) || preview.Diagnostics.Length > 0)
                warnings.Add(new("unsupported-functionality", "compatibility", "Some plugins, root sections or template constructs are not evaluated by FlexGet.NET. Existing readiness and execution checks still apply."));
            if (yaml.Contains("{?", StringComparison.Ordinal))
                warnings.Add(new("variables-unresolved", "compatibility", "Upstream variable expressions remain literal text. FlexGet.NET does not substitute variables or load variable files or database values."));
            return new(true, true, tasks.Count, [], warnings.ToArray());
        }
        catch (YamlException error)
        {
            // Parser messages can quote credentials or source text. Only marks escape.
            return Error("yaml-syntax", "syntax", "Check YAML indentation, quoting and mapping/sequence delimiters at this location.",
                false, line: error.Start.Line, column: error.Start.Column);
        }
        catch (EncoderFallbackException) { return Error("invalid-utf8", "encoding", "Configuration must contain valid UTF-8 text."); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        { return Error("configuration-structure", "structure", "Use a single YAML mapping with valid task/plugin keys. Duplicate keys, unsafe tags, cyclic aliases and excessive depth or node counts are rejected."); }
    }
}
