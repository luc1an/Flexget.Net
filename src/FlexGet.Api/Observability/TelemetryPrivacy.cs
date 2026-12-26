using System.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Serilog.Events;
using Serilog.Parsing;

namespace FlexGet.Api.Observability;

internal sealed class TelemetryPrivacy(IHttpContextAccessor accessor)
{
    private readonly HashSet<string> routes = new(StringComparer.Ordinal);
    internal static readonly string[] RuntimeMetrics = ["dotnet.process.cpu.time", "dotnet.process.memory.working_set", "dotnet.gc.collections",
        "dotnet.gc.heap.total_allocated", "dotnet.gc.last_collection.heap.size", "dotnet.gc.pause.time", "dotnet.thread_pool.thread.count",
        "dotnet.thread_pool.queue.length", "dotnet.exceptions", "dotnet.assembly.count", "dotnet.jit.compilation.time"];
    private static readonly MessageTemplate SafeMessage = new MessageTemplateParser().Parse("{Operation} event");

    internal void RegisterRoutes(IEnumerable<Endpoint> endpoints)
    {
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
            if (endpoint.RoutePattern.RawText is { Length: <= 256 } route) routes.Add(route);
    }
    internal string Route(HttpContext? context) => context?.GetEndpoint() is RouteEndpoint endpoint &&
        endpoint.RoutePattern.RawText is { } route && routes.Contains(route) ? route : "unmatched";
    internal bool IsRoute(object? value) => value is string route && (route == "unmatched" || routes.Contains(route));
    internal static string Method(object? value) => value is string method && method is "GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "PATCH" or "OPTIONS" or "CONNECT" or "TRACE" ? method : "OTHER";
    internal static bool IsMethod(object? value) => value is string method && Method(method) == method;
    internal static bool IsStatus(object? value) => value is int code && code is >= 100 and <= 599 || value is long number && number is >= 100 and <= 599;

    internal void Enrich(Activity activity, HttpResponse response)
    {
        activity.SetCustomProperty("FlexGet.SafeRequest", new SafeRequest(Method(response.HttpContext.Request.Method), Route(response.HttpContext), response.StatusCode));
    }

    internal bool Sanitize(Activity activity)
    {
        // An operational activity keeps only its fixed name and bounded tags.
        if (activity.Source.Name == OperationalTelemetry.Name)
        {
            if (activity.Events.Any() || activity.Links.Any()) return false;
            foreach (var tag in activity.TagObjects.ToArray())
                if (!OperationalTelemetry.IsBounded(tag.Key, tag.Value)) activity.SetTag(tag.Key, null);
            foreach (var item in activity.Baggage.ToArray()) activity.SetBaggage(item.Key, null);
            activity.TraceStateString = null;
            activity.SetStatus(activity.Status, null);
            activity.DisplayName = activity.OperationName;
            return true;
        }
        // Events and links are immutable via Activity's public API. An unexpected
        // event/link fails closed instead of exporting exception bodies or tags.
        if (activity.Events.Any() || activity.Links.Any() || activity.GetCustomProperty("FlexGet.SafeRequest") is not SafeRequest request) return false;
        foreach (var tag in activity.TagObjects.ToArray()) activity.SetTag(tag.Key, null);
        foreach (var item in activity.Baggage.ToArray()) activity.SetBaggage(item.Key, null);
        activity.TraceStateString = null;
        activity.SetStatus(activity.Status, null);
        activity.DisplayName = request.Method + " " + request.Route;
        activity.SetTag("http.request.method", request.Method);
        activity.SetTag("http.route", request.Route);
        activity.SetTag("http.response.status_code", Math.Clamp(request.Status, 100, 599));
        return true;
    }

    internal LogEvent Project(LogEvent original)
    {
        var context = accessor.HttpContext;
        var source = original.Properties.GetValueOrDefault("SourceContext") is ScalarValue { Value: string name } ? name : "";
        var category = source switch
        {
            "Serilog.AspNetCore.RequestLoggingMiddleware" => "http",
            "Microsoft.Hosting.Lifetime" => "hosting",
            _ when source.StartsWith("FlexGet.Api.Execution.", StringComparison.Ordinal) => "execution",
            _ when source.StartsWith("FlexGet.Api.Simulation.", StringComparison.Ordinal) => "simulation",
            _ => "application"
        };
        var properties = new List<LogEventProperty>
        {
            new("Operation", new ScalarValue(category)), new("operation.category", new ScalarValue(category)),
            new("SourceContext", new ScalarValue("FlexGet.Api." + category))
        };
        if (context is not null)
        {
            properties.Add(new("http.request.method", new ScalarValue(Method(context.Request.Method))));
            properties.Add(new("http.route", new ScalarValue(Route(context))));
        }
        if (original.Properties.GetValueOrDefault("StatusCode") is ScalarValue status && IsStatus(status.Value))
            properties.Add(new("http.response.status_code", status));
        if (original.Properties.GetValueOrDefault("Elapsed") is ScalarValue { Value: double elapsed } && double.IsFinite(elapsed) && elapsed is >= 0 and <= 300000)
            properties.Add(new("request.duration_ms", new ScalarValue(elapsed)));
        if (original.Properties.GetValueOrDefault("PollSeconds") is ScalarValue { Value: int poll } && poll is >= 1 and <= 30)
            properties.Add(new("poll.seconds", new ScalarValue(poll)));
        if (original.Exception is not null)
            properties.Add(new("error.category", new ScalarValue(original.Exception switch
            {
                OperationCanceledException => "cancelled", HttpRequestException => "http", IOException => "io",
                UnauthorizedAccessException => "access", _ => "internal"
            })));
        // Never render the original message/template, exception or arbitrary
        // property. Snapshot correlation before handing the event to a worker.
        return new LogEvent(original.Timestamp, original.Level, null, SafeMessage, properties,
            original.TraceId ?? Activity.Current?.TraceId ?? default, original.SpanId ?? Activity.Current?.SpanId ?? default);
    }
    private sealed record SafeRequest(string Method, string Route, int Status);
}
