using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FlexGet.ConfigurationPreview;

namespace FlexGet.DecisionPreview.Cli
{
    /// <summary>A bounded manifest for the existing CLI; never discovers inputs or runs multiple tasks.</summary>
    internal sealed class PreviewScenario
    {
        private readonly ScenarioDocument document;
        private readonly string root;
        private PreviewScenario(ScenarioDocument document, string root) { this.document = document; this.root = root; }
        internal static PreviewScenario Load(string path)
        {
            var value = PreviewInputJson.ReadDocument<ScenarioDocument>(LocalPreviewFiles.ReadText(path));
            if (value.Profile != "offline-scenario-v1" || value.Expected is null ||
                !Regex.IsMatch(value.TaskId, "\\AT[1-9][0-9]{0,2}\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) ||
                value.InputFormat is not ("feed" or "entries") || value.EarlyFilterOrder is not (null or "seen-first" or "retry-first") ||
                value.Expected.TaskId != value.TaskId || value.Expected.FullRuntimeSupported || value.Expected.SideEffectsEnabled ||
                value.Expected.SchemaVersion != 2) throw new InvalidDataException();
            _ = PreviewInputJson.Clock(value.EvaluationTime);
            return new(value, Path.GetDirectoryName(Path.GetFullPath(path))!);
        }

        internal Dictionary<string, string> Arguments(string report)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["--config-copy"] = Resolve(document.Configuration),
                ["--input"] = Resolve(document.Input),
                ["--state"] = Resolve(document.State),
                ["--task"] = document.TaskId,
                ["--clock"] = document.EvaluationTime,
                ["--input-format"] = document.InputFormat,
                ["--report"] = report
            };
            if (document.EarlyFilterOrder is not null) values.Add("--early-order", document.EarlyFilterOrder);
            return values;
        }

        internal bool Matches(DecisionPreviewReport actual)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
            return JsonElement.DeepEquals(JsonSerializer.SerializeToElement(document.Expected, options), JsonSerializer.SerializeToElement(actual, options));
        }

        private string Resolve(string relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || relative.Any(char.IsControl) || Path.IsPathRooted(relative) ||
                relative.Contains(':') || relative.Contains('\\') || relative.Split('/').Any(segment => segment is ".." or "." or "")) throw new InvalidDataException();
            var result = Path.GetFullPath(Path.Combine(root, relative));
            if (!result.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException();
            return result;
        }

        private sealed record ScenarioDocument(string Profile, string Configuration, string TaskId, string Input,
            string InputFormat, string State, string EvaluationTime, string? EarlyFilterOrder, DecisionPreviewReport Expected);
    }
}
