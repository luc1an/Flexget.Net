using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlexGet.Development;

internal static class DevelopmentTelemetry
{
    private const string FileName = ".dashboard-telemetry.json";
    private sealed record Approval(int Version, string? Endpoint);

    internal static void Approve(string root, string? endpoint)
    {
        DevelopmentStorage.ValidateTree(root);
        if (endpoint is not null && !IsDashboard(endpoint, out _))
            throw new InvalidOperationException("development-dashboard-endpoint-invalid");
        var path = Path.Combine(root, FileName);
        var pending = path + ".pending-" + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = new FileStream(pending, options))
            {
                JsonSerializer.Serialize(file, new Approval(1, endpoint));
                file.Flush(true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    internal static void Apply(Dictionary<string, string> settings, string root, IReadOnlyDictionary<string, string?> environment)
    {
        // A standalone Stage 2 API remains telemetry-disabled. Only the launcher
        // writes this private approval; raw inherited OTEL variables are not proof.
        var path = Path.Combine(root, FileName);
        if (!File.Exists(path)) return;
        try
        {
            if (new FileInfo(path).Length > 2048) return;
            var approval = JsonSerializer.Deserialize<Approval>(File.ReadAllText(path));
            if (approval is not { Version: 1, Endpoint: { } approved } || !IsDashboard(approved, out var endpoint) ||
                !IsDashboard(environment.GetValueOrDefault("OTEL_EXPORTER_OTLP_ENDPOINT"), out var actual) || endpoint != actual) return;
            string? key = null;
            if (environment.GetValueOrDefault("OTEL_EXPORTER_OTLP_HEADERS") is { Length: > 0 } headers)
            {
                const string prefix = "x-otlp-api-key=";
                if (headers.Length > 768 || !headers.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
                key = Uri.UnescapeDataString(headers[prefix.Length..]);
                if (!Regex.IsMatch(key, "\\A[a-zA-Z0-9_+/=-]{16,256}\\z")) return;
            }
            settings["FlexGet:Telemetry:Enabled"] = "true";
            settings["FlexGet:Telemetry:Endpoint"] = endpoint.AbsoluteUri;
            settings["FlexGet:Telemetry:ApprovedEndpoint"] = endpoint.AbsoluteUri;
            if (key is not null) settings["FlexGet:Telemetry:DashboardApiKey"] = key;
            // Only the orchestrator's bounded resource UID is used; other
            // inherited resource attributes, service names and detectors are ignored.
            var attributes = environment.GetValueOrDefault("OTEL_RESOURCE_ATTRIBUTES") ?? "";
            foreach (var attribute in attributes.Split(','))
                if (attribute.StartsWith("service.instance.id=", StringComparison.Ordinal) &&
                    Regex.IsMatch(attribute[20..], "\\Aapi-[a-z]{8}\\z")) settings["FlexGet:Telemetry:Instance"] = attribute[20..];
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or UriFormatException)
        { /* Invalid approval disables telemetry, never changes API behavior. */ }
    }

    private static bool IsDashboard(string? value, out Uri endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsLoopback || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/") return false;
        endpoint = uri;
        return true;
    }
}
