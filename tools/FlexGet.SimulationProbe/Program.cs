using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Core.Execution;
using FlexGet.Simulation;
internal static class Program
{
    public static int Main(string[] args)
    {

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            MaxDepth = 32
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        try
        {
            var buffer = new char[1024 * 1024 + 1];
            var count = Console.In.ReadBlock(buffer, 0, buffer.Length);
            if (count > 1024 * 1024) throw new ArgumentException();
            var request = JsonSerializer.Deserialize<ProbeRequest>(new string(buffer, 0, count), options)!;
            var decisions = request.Decisions.Select(sequence =>
            {
                var entry = new Entry("synthetic");
                entry.SetField("immortal", sequence.Immortal);
                return sequence.Actions.Select(action =>
                {
                    switch (action)
                    {
                        case "accept": entry.Accept(); break;
                        case "reject": entry.Reject(); break;
                        case "fail": entry.Fail(); break;
                        default: throw new ArgumentException();
                    }
                    return entry.State.ToString().ToLowerInvariant();
                }).ToArray();
            }).ToArray();
            var plans = request.Plans.Select(plan =>
            {
                var simulator = new TaskSimulator();
                var result = simulator.Run(plan);
                var repeated = simulator.Run(plan);
                if (JsonSerializer.Serialize(result, options) != JsonSerializer.Serialize(repeated, options)) throw new InvalidOperationException();
                var fields = string.Join("", result.Entries.SelectMany(entry => entry.Fields.OrderBy(field => field.Key, StringComparer.Ordinal)
                    .Select(field => field.Key + ":" + field.Value.ValueKind + ":" + field.Value + "\n")));
                return new
                {
                    status = result.Status.ToString().ToLowerInvariant(),
                    states = result.Entries.Select(entry => entry.State.ToString().ToLowerInvariant()).ToArray(),
                    titlesHash = Hash(string.Join("\n", result.Entries.Select(entry => entry.Title))),
                    fieldsHash = Hash(fields),
                    intents = result.Intents.Select(intent => new { action = intent.Action.ToString().ToLowerInvariant(), plugin = intent.Plugin, entryId = intent.EntryId }).ToArray(),
                    phases = result.Trace.Where(item => item.Kind == TraceKind.PhaseStarted).Select(item => item.Phase!.Value.ToString().ToLowerInvariant()).ToArray(),
                    plugins = result.Trace.Where(item => item.Kind == TraceKind.PluginStarted).Select(item => item.Plugin).ToArray(),
                    traceHash = Hash(JsonSerializer.Serialize(result.Trace, options))
                };
            }).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new { decisions, plans }, options));
            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Unsupported or invalid synthetic simulation fixture; private diagnostics suppressed.");
            return 1;
        }

        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }
}
internal sealed record DecisionSequence(bool Immortal, string[] Actions);
internal sealed record ProbeRequest(DecisionSequence[] Decisions, SimulationPlan[] Plans);
