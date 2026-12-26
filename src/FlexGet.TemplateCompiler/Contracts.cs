using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlexGet.TemplateCompiler
{
    public enum CompilationStatus { Success, Excluded, Invalid, Unsupported, Conflict, Cancelled, LimitExceeded }
    public enum CompilationDiagnostic
    {
        None, InvalidYaml, InvalidRoot, UnsupportedRoot, UnknownTask, InvalidTemplateReference,
        UnknownPluginSchema, InvalidPluginValue, MissingTemplate, MergeConflict, UnsupportedScalar,
        InvalidLimits, ResourceLimit, Cancellation, TemplateFiltered
    }
    public enum CompilationEventKind
    {
        Validated, GlobalMissing, EmptyTemplate, ReferenceAlreadyQueued, TemplateMerged,
        Completed, Excluded, Failed
    }
    public enum ConfigurationValueKind { Null, Boolean, Integer, Float, String, Mapping, Sequence }

    public sealed record CompilerLimits(int MaxBytes = 1_048_576, int MaxNodes = 50_000,
        int MaxDepth = 64, int MaxOperations = 200_000, int MaxExpansions = 2048,
        int MaxEvents = 4096, int MaxTextLength = 16_384, int MaxOutputBytes = 1_048_576);

    // Numeric template ordinals only: no names, field paths, scalar values or exception text.
    public sealed record CompilationEvent(int Sequence, CompilationEventKind Kind, int? TemplateId = null);
    public sealed record TemplateCompilationResult(CompilationStatus Status, CompilationDiagnostic Diagnostic,
        ConfigurationValue? Configuration, IReadOnlyList<int> AppliedTemplates,
        IReadOnlyList<CompilationEvent> Provenance);

    /// <summary>Detached immutable synthetic data. This result is not a redacted log.</summary>
    public sealed class ConfigurationValue
    {
        public ConfigurationValueKind Kind { get; }
        public string? StringValue { get; }
        public long? IntegerValue { get; }
        public double? FloatValue { get; }
        public bool? BooleanValue { get; }
        public IReadOnlyDictionary<string, ConfigurationValue> Mapping { get; }
        public IReadOnlyList<ConfigurationValue> Items { get; }

        internal ConfigurationValue(ConfigurationValueKind kind, object? scalar,
            Dictionary<string, ConfigurationValue>? mapping = null, ConfigurationValue[]? items = null)
        {
            Kind = kind;
            StringValue = scalar as string;
            IntegerValue = scalar is long integer ? integer : null;
            FloatValue = scalar is double number ? number : null;
            BooleanValue = scalar is bool boolean ? boolean : null;
            Mapping = new ReadOnlyDictionary<string, ConfigurationValue>(mapping ?? new(StringComparer.Ordinal));
            Items = Array.AsReadOnly(items ?? []);
        }

        /// <summary>Typed tree digest for offline comparisons; not an anonymization guarantee.</summary>
        public string Digest()
        {
            var payload = Kind switch
            {
                ConfigurationValueKind.Null => "N",
                ConfigurationValueKind.Boolean => BooleanValue!.Value ? "B1" : "B0",
                ConfigurationValueKind.Integer => "I" + IntegerValue!.Value.ToString(CultureInfo.InvariantCulture),
                ConfigurationValueKind.Float => "F" + BitConverter.DoubleToUInt64Bits(FloatValue!.Value).ToString("x16", CultureInfo.InvariantCulture),
                ConfigurationValueKind.String => "S" + StringValue,
                ConfigurationValueKind.Sequence => "L" + string.Concat(Items.Select(item => item.Digest())),
                _ => "M" + string.Concat(Mapping.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => Hash("S" + pair.Key) + pair.Value.Digest()))
            };
            return Hash(payload);
        }

        private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        public JsonElement ToJson()
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream)) Write(writer);
            using var document = JsonDocument.Parse(stream.ToArray(), new JsonDocumentOptions { MaxDepth = 128 });
            return document.RootElement.Clone();
        }

        private void Write(Utf8JsonWriter writer)
        {
            switch (Kind)
            {
                case ConfigurationValueKind.Null: writer.WriteNullValue(); break;
                case ConfigurationValueKind.Boolean: writer.WriteBooleanValue(BooleanValue!.Value); break;
                case ConfigurationValueKind.Integer: writer.WriteNumberValue(IntegerValue!.Value); break;
                case ConfigurationValueKind.Float: writer.WriteNumberValue(FloatValue!.Value); break;
                case ConfigurationValueKind.String: writer.WriteStringValue(StringValue); break;
                case ConfigurationValueKind.Sequence:
                    writer.WriteStartArray(); foreach (var item in Items) item.Write(writer); writer.WriteEndArray(); break;
                default:
                    writer.WriteStartObject();
                    foreach (var pair in Mapping.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    { writer.WritePropertyName(pair.Key); pair.Value.Write(writer); }
                    writer.WriteEndObject(); break;
            }
        }
    }
}
