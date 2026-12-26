using System.Text.RegularExpressions;
using FlexGet.Configuration;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace FlexGet.Api.Configuration
{
    internal static class TaskYamlMetadata
    {
        internal const int MaximumBytes = 1024 * 1024;
        private const int MaximumNodes = 50000;
        private const int MaximumDepth = 64;

        internal static IReadOnlyList<ConfiguredTask> Read(string text)
        {
            // Bound syntactic depth before constructing the alias graph.
            var parser = new Parser(new StringReader(text));
            var depth = 0;
            var events = 0;
            while (parser.MoveNext())
            {
                if (++events > MaximumNodes) throw ConfiguredTaskReader.InvalidYaml();
                if (parser.Current is MappingStart or SequenceStart && ++depth > MaximumDepth) throw ConfiguredTaskReader.InvalidYaml();
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
                if (parser.Current is NodeEvent node && !node.Tag.IsEmpty &&
                    node.Tag.Value is not ("tag:yaml.org,2002:str" or "tag:yaml.org,2002:int" or "tag:yaml.org,2002:float" or
                    "tag:yaml.org,2002:bool" or "tag:yaml.org,2002:null" or "tag:yaml.org,2002:map" or "tag:yaml.org,2002:seq" or
                    "tag:yaml.org,2002:timestamp" or "tag:yaml.org,2002:binary" or "tag:yaml.org,2002:merge"))
                    throw ConfiguredTaskReader.InvalidYaml();
            }
            var stream = YamlConfigurationReader.Read(new StringReader(text));
            if (stream.Documents.Count == 0) return [];
            if (stream.Documents.Count != 1) throw ConfiguredTaskReader.InvalidYaml();
            var rootNode = stream.Documents[0].RootNode;
            var nodes = 0;
            ValidateGraph(rootNode, new HashSet<YamlNode>(ReferenceEqualityComparer.Instance), 0, ref nodes);
            if (IsNull(rootNode)) return [];
            if (rootNode is not YamlMappingNode root) throw ConfiguredTaskReader.InvalidYaml();
            if (!Entries(root).TryGetValue("tasks", out var taskNode)) return [];
            if (taskNode is not YamlMappingNode tasks) throw ConfiguredTaskReader.InvalidYaml();
            var result = new List<ConfiguredTask>();
            foreach (var (name, config) in Entries(tasks))
            {
                if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl)) throw ConfiguredTaskReader.InvalidYaml();
                if (name.StartsWith('_')) continue;
                if (IsNull(config)) { result.Add(new(name, [])); continue; }
                if (config is not YamlMappingNode mapping) throw ConfiguredTaskReader.InvalidYaml();
                var plugins = Entries(mapping).Keys.ToArray();
                if (plugins.Any(plugin => !Regex.IsMatch(plugin, "^[a-z][a-z0-9_]{0,127}$", RegexOptions.CultureInvariant)))
                    throw ConfiguredTaskReader.InvalidYaml();
                result.Add(new(name, plugins));
            }
            return result;
        }

        private static void ValidateGraph(YamlNode node, HashSet<YamlNode> active, int depth, ref int count)
        {
            if (++count > MaximumNodes || depth > MaximumDepth || !active.Add(node)) throw ConfiguredTaskReader.InvalidYaml();
            if (node is YamlMappingNode map)
                foreach (var pair in map.Children)
                {
                    if (pair.Key is not YamlScalarNode) throw ConfiguredTaskReader.InvalidYaml();
                    ValidateGraph(pair.Key, active, depth + 1, ref count);
                    ValidateGraph(pair.Value, active, depth + 1, ref count);
                }
            else if (node is YamlSequenceNode sequence)
                foreach (var child in sequence.Children) ValidateGraph(child, active, depth + 1, ref count);
            active.Remove(node);
        }

        // YAML merge keys are data composition, not FlexGet's runtime template plugin.
        private static Dictionary<string, YamlNode> Entries(YamlMappingNode map)
        {
            var result = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
            foreach (var pair in map.Children.Where(pair => IsMerge(pair.Key)))
            {
                IEnumerable<YamlNode> sources = pair.Value is YamlSequenceNode sequence ? sequence.Children.Reverse() : [pair.Value];
                foreach (var source in sources)
                {
                    if (source is not YamlMappingNode mapping) throw ConfiguredTaskReader.InvalidYaml();
                    foreach (var (key, value) in Entries(mapping)) result[key] = value;
                    if (result.Count > MaximumNodes) throw ConfiguredTaskReader.InvalidYaml();
                }
            }
            var explicitKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in map.Children.Where(pair => !IsMerge(pair.Key)))
            {
                var key = StringKey(pair.Key);
                if (!explicitKeys.Add(key)) throw ConfiguredTaskReader.InvalidYaml();
                result[key] = pair.Value;
            }
            return result;
        }

        private static bool IsMerge(YamlNode node) => node is YamlScalarNode { Value: "<<", Style: ScalarStyle.Plain } scalar &&
            (scalar.Tag.IsEmpty || scalar.Tag.Value == "tag:yaml.org,2002:merge");

        private static bool IsNull(YamlNode node) => node is YamlScalarNode scalar &&
            (scalar.Tag == "tag:yaml.org,2002:null" || (scalar.Tag.IsEmpty && scalar.Style == ScalarStyle.Plain &&
            (scalar.Value is null or "" or "~" || string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase))));

        private static string StringKey(YamlNode node)
        {
            if (node is not YamlScalarNode { Value: not null } scalar) throw ConfiguredTaskReader.InvalidYaml();
            if (!scalar.Tag.IsEmpty && scalar.Tag.Value != "tag:yaml.org,2002:str") throw ConfiguredTaskReader.InvalidYaml();
            // PyYAML resolves YAML 1.1 implicit booleans, numbers, nulls and dates.
            // Require quotes/!!str for these metadata keys; values are never coerced.
            if (scalar.Tag.IsEmpty && scalar.Style == ScalarStyle.Plain &&
                Regex.IsMatch(scalar.Value, "^(?:~|null|true|false|yes|no|on|off|[-+]?(?:0b[01_]+|0x[0-9a-f_]+|[0-9][0-9_]*(?::[0-5]?[0-9])+|[0-9][0-9_]*(?:\\.[0-9_]*)?(?:e[-+][0-9]+)?|\\.[0-9_]+(?:e[-+][0-9]+)?|\\.inf|\\.nan)|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[t ].*)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw ConfiguredTaskReader.InvalidYaml();
            return scalar.Value;
        }
    }
}
