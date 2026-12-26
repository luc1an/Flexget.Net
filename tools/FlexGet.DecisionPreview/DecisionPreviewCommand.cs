using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.ConfigurationPreview;

namespace FlexGet.DecisionPreview.Cli
{
    public static class DecisionPreviewCommand
    {
        public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation = default)
        {
            try
            {
                PreviewScenario? scenario = null;
                Dictionary<string, string> values;
                string[] scenarioSources = [];
                if (args.Length == 4 && args[0] == "--scenario" && args[2] == "--report")
                {
                    scenario = PreviewScenario.Load(args[1]);
                    values = scenario.Arguments(args[3]);
                    scenarioSources = [args[1]];
                }
                else
                {
                    if (args.Length is < 12 or > 16 || args.Length % 2 != 0) throw new InvalidDataException();
                    values = new(StringComparer.Ordinal);
                    for (int i = 0; i < args.Length; i += 2)
                        if (args[i] is not ("--config-copy" or "--input" or "--state" or "--task" or "--clock" or "--early-order" or "--input-format" or "--report") || !values.TryAdd(args[i], args[i + 1])) throw new InvalidDataException();
                }
                var yaml = LocalPreviewFiles.ReadText(values["--config-copy"]);
                var input = values.GetValueOrDefault("--input-format", "entries") switch
                {
                    "entries" => PreviewInputJson.ReadInput(LocalPreviewFiles.ReadText(values["--input"])),
                    "feed" => new CapturedInput(feed: LocalPreviewFiles.Read(values["--input"])),
                    _ => throw new InvalidDataException()
                };
                var state = PreviewInputJson.ReadState(LocalPreviewFiles.ReadText(values["--state"]));
                var request = new DecisionPreviewRequest(values["--task"], input, state, PreviewInputJson.Clock(values["--clock"]), values.GetValueOrDefault("--early-order"));
                var report = DecisionPreviewEngine.Preview(yaml, request, cancellation: cancellation);
                if (scenario is null && report.Status is (PreviewStatus.InvalidInput or PreviewStatus.Cancelled or PreviewStatus.LimitExceeded)) throw new InvalidDataException();
                if (scenario is not null && !scenario.Matches(report)) throw new InvalidDataException();
                cancellation.ThrowIfCancellationRequested();
                var payload = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { WriteIndented = true, NewLine = "\n", Converters = { new JsonStringEnumConverter() } });
                LocalPreviewFiles.WriteReport(values["--report"], payload, [values["--config-copy"], values["--input"], values["--state"], .. scenarioSources]);
                stdout.WriteLine("Offline decision preview written; no task or external action executed.");
                return 0;
            }
            catch { stderr.WriteLine("Decision preview failed; no private details emitted."); return 1; }
        }
    }
}
