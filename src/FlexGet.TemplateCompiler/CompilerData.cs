using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace FlexGet.TemplateCompiler
{
    internal sealed class CompilationFailure(CompilationStatus status, CompilationDiagnostic diagnostic) : Exception
    {
        internal CompilationStatus Status { get; } = status;
        internal CompilationDiagnostic Diagnostic { get; } = diagnostic;
    }

    internal sealed class Value(ConfigurationValueKind kind, object? scalar = null)
    {
        internal ConfigurationValueKind Kind { get; } = kind;
        internal object? Scalar { get; } = scalar;
        internal Dictionary<string, Value> Map { get; } = new(StringComparer.Ordinal);
        internal List<Value> Items { get; } = [];
        internal static Value Text(string text) => new(ConfigurationValueKind.String, text);
    }

    internal sealed class WorkBudget(CompilerLimits limits, CancellationToken cancellation)
    {
        internal CompilerLimits Limits { get; } = limits;
        private int operations;
        internal void Step(int depth = 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++operations > Limits.MaxOperations || depth > Limits.MaxDepth) Limit();
        }
        internal static void Limit() => throw new CompilationFailure(CompilationStatus.LimitExceeded, CompilationDiagnostic.ResourceLimit);
    }

    internal sealed class CompilerYaml(WorkBudget budget)
    {
        private const string Prefix = "tag:yaml.org,2002:";
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static readonly Regex BooleanPattern = Pattern("^(?:yes|Yes|YES|no|No|NO|true|True|TRUE|false|False|FALSE|on|On|ON|off|Off|OFF)$");
        private static readonly Regex IntegerPattern = Pattern("^[-+]?(?:0b[01_]+|0[0-7_]+|(?:0|[1-9][0-9_]*)|0x[0-9a-fA-F_]+|[1-9][0-9_]*(?::[0-5]?[0-9])+)$");
        private static readonly Regex FloatPattern = Pattern("^(?:[-+]?[0-9][0-9_]*\\.[0-9_]*(?:[eE][-+][0-9]+)?|\\.[0-9][0-9_]*(?:[eE][-+][0-9]+)?|[-+]?[0-9][0-9_]*(?::[0-5]?[0-9])+\\.[0-9_]*|[-+]?\\.(?:inf|Inf|INF)|\\.(?:nan|NaN|NAN))$");
        private static readonly Regex TimestampPattern = Pattern("^(?:[0-9]{4}-[0-9]{2}-[0-9]{2}|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[Tt]|[ \\t]+)[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:\\.[0-9]*)?(?:[ \\t]*(?:Z|[-+][0-9]{1,2}(?::[0-9]{2})?))?)$");
        private readonly Dictionary<YamlNode, Value> memo = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<YamlNode> active = new(ReferenceEqualityComparer.Instance);
        private int converted;

        private static Regex Pattern(string expression) => new(expression, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        internal Value Read(string text)
        {
            if (text.Length > budget.Limits.MaxBytes || StrictUtf8.GetByteCount(text) > budget.Limits.MaxBytes)
                WorkBudget.Limit();
            var parser = new Parser(new StringReader(text));
            var events = 0; var depth = 0;
            while (parser.MoveNext())
            {
                budget.Step();
                if (++events > budget.Limits.MaxNodes) WorkBudget.Limit();
                if (parser.Current is MappingStart or SequenceStart && ++depth > budget.Limits.MaxDepth) WorkBudget.Limit();
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
                if (parser.Current is NodeEvent node && !node.Tag.IsEmpty &&
                    node.Tag.Value is not (Prefix + "str" or Prefix + "int" or Prefix + "float" or Prefix + "bool" or
                        Prefix + "null" or Prefix + "map" or Prefix + "seq" or Prefix + "merge")) Unsupported();
            }
            var stream = new YamlStream(); stream.Load(new StringReader(text));
            if (stream.Documents.Count != 1) Invalid();
            return ConvertNode(stream.Documents[0].RootNode, 0);
        }

        private Value ConvertNode(YamlNode node, int depth)
        {
            budget.Step(depth);
            if (!active.Add(node)) Invalid();
            try
            {
                if (memo.TryGetValue(node, out var existing)) return existing;
                if (++converted > budget.Limits.MaxNodes) WorkBudget.Limit();
                Value result;
                if (node is YamlScalarNode scalar) result = Scalar(scalar);
                else if (node is YamlSequenceNode sequence)
                {
                    result = new(ConfigurationValueKind.Sequence);
                    foreach (var child in sequence.Children) result.Items.Add(ConvertNode(child, depth + 1));
                }
                else if (node is YamlMappingNode mapping)
                {
                    result = new(ConfigurationValueKind.Mapping);
                    foreach (var pair in mapping.Children.Where(pair => IsMerge(pair.Key)))
                    {
                        var sources = pair.Value is YamlSequenceNode sourcesSequence ? sourcesSequence.Children.AsEnumerable().Reverse() : [pair.Value];
                        foreach (var source in sources)
                        {
                            var merged = ConvertNode(source, depth + 1);
                            if (merged.Kind != ConfigurationValueKind.Mapping) Invalid();
                            foreach (var item in merged.Map) { budget.Step(depth); result.Map[item.Key] = item.Value; }
                        }
                    }
                    var explicitKeys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var pair in mapping.Children.Where(pair => !IsMerge(pair.Key)))
                    {
                        var key = ConvertNode(pair.Key, depth + 1);
                        if (key.Kind != ConfigurationValueKind.String) Invalid();
                        if (!explicitKeys.Add((string)key.Scalar!)) Invalid();
                        result.Map[(string)key.Scalar!] = ConvertNode(pair.Value, depth + 1);
                    }
                }
                else { Invalid(); return null!; }
                memo[node] = result;
                return result;
            }
            finally { active.Remove(node); }
        }

        private static bool IsMerge(YamlNode node) => node is YamlScalarNode { Value: "<<" } scalar &&
            (scalar.Tag == Prefix + "merge" || scalar.Tag.IsEmpty && scalar.Style == ScalarStyle.Plain);

        private Value Scalar(YamlScalarNode node)
        {
            var text = node.Value ?? "";
            if (text.Length > budget.Limits.MaxTextLength) WorkBudget.Limit();
            _ = StrictUtf8.GetByteCount(text); // YAML escapes must not introduce invalid UTF-16 either.
            var tag = node.Tag.IsEmpty ? "" : node.Tag.Value;
            if (tag == Prefix + "str" || tag == "" && node.Style != ScalarStyle.Plain) return Value.Text(text);
            if (tag == Prefix + "null" || tag == "" && text is "" or "~" or "null" or "Null" or "NULL")
                return new(ConfigurationValueKind.Null);
            if (tag == Prefix + "bool" || tag == "" && BooleanPattern.IsMatch(text))
            {
                var lower = text.ToLowerInvariant();
                if (lower is not ("yes" or "no" or "on" or "off" or "true" or "false")) Invalid();
                return new(ConfigurationValueKind.Boolean, lower is "yes" or "on" or "true");
            }
            if (tag == Prefix + "int" || tag == "" && IntegerPattern.IsMatch(text))
                return new(ConfigurationValueKind.Integer, Integer(text));
            if (tag == Prefix + "float" || tag == "" && FloatPattern.IsMatch(text))
            {
                // Finite double subset; nonfinite and sexagesimal floats are explicit unsupported cases.
                if (text.Contains(':') || !double.TryParse(text.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    || !double.IsFinite(number)) { Unsupported(); return null!; }
                return new(ConfigurationValueKind.Float, number);
            }
            if (tag != "" || TimestampPattern.IsMatch(text)) Unsupported();
            return Value.Text(text);
        }

        private static long Integer(string text)
        {
            var clean = text.Replace("_", ""); var sign = 1;
            if (clean.StartsWith('-')) { sign = -1; clean = clean[1..]; }
            else if (clean.StartsWith('+')) clean = clean[1..];
            var radix = 10;
            if (clean.StartsWith("0b", StringComparison.Ordinal)) { radix = 2; clean = clean[2..]; }
            else if (clean.StartsWith("0x", StringComparison.Ordinal)) { radix = 16; clean = clean[2..]; }
            else if (clean.Contains(':')) radix = 60;
            else if (clean.Length > 1 && clean.StartsWith('0')) { radix = 8; clean = clean[1..]; }
            BigInteger result = 0;
            var parts = radix == 60 ? clean.Split(':') : clean.Select(c => c.ToString()).ToArray();
            if (parts.Length == 0) Invalid();
            foreach (var part in parts)
            {
                int digit;
                if (radix == 60)
                { if (!int.TryParse(part, CultureInfo.InvariantCulture, out digit)) { Invalid(); return 0; } }
                else { digit = "0123456789abcdef".IndexOf(part, StringComparison.OrdinalIgnoreCase); }
                if (digit < 0 || radix != 60 && digit >= radix) Invalid();
                result = result * radix + digit;
                if (result > (BigInteger)long.MaxValue + 1) Unsupported();
            }
            result *= sign;
            if (result < long.MinValue || result > long.MaxValue) Unsupported();
            return (long)result;
        }

        private static void Invalid() => throw new CompilationFailure(CompilationStatus.Invalid, CompilationDiagnostic.InvalidYaml);
        private static void Unsupported() => throw new CompilationFailure(CompilationStatus.Unsupported, CompilationDiagnostic.UnsupportedScalar);
    }
}
