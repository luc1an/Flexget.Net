using System.Globalization;

namespace FlexGet.Api.Observability;

internal sealed record TelemetrySettings(Uri? Endpoint, bool Traces, bool Metrics, bool Logs,
    double Sampling, int TimeoutMs, int IntervalMs, int QueueCapacity, string Deployment, string? ApiKey, string? Instance)
{
    internal bool Enabled => Endpoint is not null;
    internal static TelemetrySettings Read(IConfiguration configuration, IHostEnvironment environment)
    {
        var disabled = new TelemetrySettings(null, false, false, false, 0, 500, 2000, 256, "other", null, null);
        var section = configuration.GetSection("FlexGet:Telemetry");
        if (!bool.TryParse(section["Enabled"], out var enabled) || !enabled) return disabled;
        // SDK constructors also read process environment (including experimental
        // persistent retry storage). Never let hidden defaults introduce writes,
        // retry queues or certificate paths outside this explicit configuration.
        if (!SafeSdkEnvironment(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(entry => !string.IsNullOrEmpty(entry.Value?.ToString())).Select(entry => (string)entry.Key))) return disabled;
        // Approval is application-specific. Generic OTEL_* variables never enable
        // telemetry or approve a destination in ordinary production deployments.
        if (!TryEndpoint(section["Endpoint"], out var endpoint) || section["ApprovedEndpoint"] != endpoint.AbsoluteUri) return disabled;
        bool Flag(string key) => section[key] is null || bool.Parse(section[key]!);
        if (new[] { "Traces", "Metrics", "Logs" }.Any(key => section[key] is { } value && !bool.TryParse(value, out _))) return disabled;
        if (!double.TryParse(section["Sampling"] ?? "1", NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var sampling) || !double.IsFinite(sampling) || sampling is < 0 or > 1) return disabled;
        if (!int.TryParse(section["TimeoutMs"] ?? "500", out var timeout) || timeout is < 100 or > 2000) return disabled;
        if (!int.TryParse(section["IntervalMs"] ?? "2000", out var interval) || interval is < 200 or > 30000) return disabled;
        if (!int.TryParse(section["QueueCapacity"] ?? "256", out var capacity) || capacity is < 16 or > 1024) return disabled;
        var deployment = environment.IsDevelopment() ? "development" : environment.IsProduction() ? "production" : environment.IsStaging() ? "staging" : "other";
        var key = section["DashboardApiKey"];
        if (key is not null && !System.Text.RegularExpressions.Regex.IsMatch(key, "\\A[a-zA-Z0-9_+/=-]{16,256}\\z")) return disabled;
        var instance = section["Instance"];
        if (instance is not null && !System.Text.RegularExpressions.Regex.IsMatch(instance, "\\Aapi-[a-z]{8}\\z")) return disabled;
        return new(endpoint, Flag("Traces"), Flag("Metrics"), Flag("Logs"), sampling, timeout, interval, capacity, deployment, key, instance);
    }

    internal static bool TryEndpoint(string? value, out Uri endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var candidate) || candidate.Scheme is not ("http" or "https") ||
            candidate.UserInfo.Length != 0 || candidate.Query.Length != 0 || candidate.Fragment.Length != 0 || candidate.AbsolutePath != "/") return false;
        if (candidate.Scheme == "http" && !candidate.IsLoopback) return false;
        endpoint = candidate;
        return true;
    }

    internal Dictionary<string, object> ResourceAttributes() => new()
    {
        ["service.name"] = "api", ["service.version"] = System.Text.RegularExpressions.Regex.IsMatch(BuildInformation.Current.ApplicationVersion, "\\A[0-9][a-zA-Z0-9.+-]{0,63}\\z") ? BuildInformation.Current.ApplicationVersion : "unknown",
        ["deployment.environment.name"] = Deployment
    };
    public override string ToString() => Enabled ? "Telemetry enabled" : "Telemetry disabled";

    internal static bool SafeSdkEnvironment(IEnumerable<string> names)
    {
        string[] allowed = ["OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_PROTOCOL", "OTEL_EXPORTER_OTLP_HEADERS",
            "OTEL_RESOURCE_ATTRIBUTES", "OTEL_SERVICE_NAME", "OTEL_BSP_SCHEDULE_DELAY", "OTEL_METRIC_EXPORT_INTERVAL",
            "OTEL_BLRP_SCHEDULE_DELAY", "OTEL_BSP_EXPORT_TIMEOUT", "OTEL_BSP_MAX_QUEUE_SIZE", "OTEL_BSP_MAX_EXPORT_BATCH_SIZE"];
        return names.All(name => !name.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase) || allowed.Contains(name, StringComparer.OrdinalIgnoreCase));
    }
}
