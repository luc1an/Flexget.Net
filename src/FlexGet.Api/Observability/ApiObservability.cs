using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Instrumentation.AspNetCore;
using Serilog;

namespace FlexGet.Api.Observability;

internal static class ApiObservability
{
    internal static void AddApiObservability(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = TelemetrySettings.Read(configuration, environment);
        services.AddSingleton(settings);
        if (!settings.Enabled) return;
        services.AddHttpContextAccessor();
        services.AddSingleton<TelemetryPrivacy>();
        services.AddSingleton<TelemetryLifetime>();
        services.AddOptions<AspNetCoreTraceInstrumentationOptions>().Configure<TelemetryPrivacy>((options, privacy) =>
            options.EnrichWithHttpResponse = privacy.Enrich);
        if (settings.Logs) services.AddSingleton(provider => new TelemetryLogSink(settings, provider.GetRequiredService<TelemetryPrivacy>()));
        var telemetry = services.AddOpenTelemetry().ConfigureResource(resource =>
        {
            // No default resource/environment/host detectors.
            resource.Clear().AddAttributes(settings.ResourceAttributes().Select(pair => new KeyValuePair<string, object>(pair.Key, pair.Value)));
            if (settings.Instance is { } instance) resource.AddAttributes([new("service.instance.id", instance)]);
        });
        if (settings.Traces) telemetry.WithTracing(tracing => tracing
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(settings.Sampling)))
            .AddSource(OperationalTelemetry.Name)
            .AddAspNetCoreInstrumentation(options =>
            {
                options.Filter = context => context.RequestServices.GetService<TelemetrySettings>()?.Enabled == true && context.Request.Path is not { Value: "/healthz" or "/api/health" };
                options.RecordException = false;
            })
            .AddProcessor(provider => new BatchActivityExportProcessor(new PrivateTraceExporter(
                Options(settings, "traces", provider.GetRequiredService<TelemetryLifetime>().Token), provider.GetRequiredService<TelemetryPrivacy>()),
                maxQueueSize: settings.QueueCapacity, scheduledDelayMilliseconds: settings.IntervalMs,
                exporterTimeoutMilliseconds: settings.TimeoutMs, maxExportBatchSize: 16)));
        if (settings.Metrics) telemetry.WithMetrics(metrics => metrics
            .AddMeter("Microsoft.AspNetCore.Hosting", "System.Runtime", OperationalTelemetry.Name)
            .AddView(instrument => instrument.Name == "http.server.request.duration"
                ? new MetricStreamConfiguration { TagKeys = ["http.request.method", "http.route", "http.response.status_code"], CardinalityLimit = 128 }
                : instrument.Meter.Name == OperationalTelemetry.Name
                    ? new MetricStreamConfiguration { TagKeys = [.. OperationalTelemetry.Tags.Keys], CardinalityLimit = 256 }
                : TelemetryPrivacy.RuntimeMetrics.Contains(instrument.Name, StringComparer.Ordinal)
                    ? new MetricStreamConfiguration { TagKeys = [], CardinalityLimit = 1 } : MetricStreamConfiguration.Drop)
            .AddReader(provider => new PeriodicExportingMetricReader(new PrivateMetricExporter(
                Options(settings, "metrics", provider.GetRequiredService<TelemetryLifetime>().Token), provider.GetRequiredService<TelemetryPrivacy>()),
                settings.IntervalMs, settings.TimeoutMs)));
    }

    internal static void AddTelemetrySink(this LoggerConfiguration logger, IServiceProvider services)
    {
        if (services.GetRequiredService<TelemetrySettings>() is { Enabled: true, Logs: true })
            logger.WriteTo.Sink(services.GetRequiredService<TelemetryLogSink>());
    }

    internal static void RegisterTelemetryRoutes(this WebApplication app)
    {
        app.Services.GetService<TelemetryPrivacy>()?.RegisterRoutes(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints));
    }

    private static OtlpExporterOptions Options(TelemetrySettings settings, string signal, CancellationToken stopping) => new()
    {
        Endpoint = new Uri(settings.Endpoint!, "v1/" + signal), Protocol = OtlpExportProtocol.HttpProtobuf,
        Headers = settings.ApiKey is { } key ? "x-otlp-api-key=" + key : "",
        TimeoutMilliseconds = settings.TimeoutMs, Compression = OtlpExportCompression.None,
        MaxRequestSizeBytes = 750000, MaxResponseSizeBytes = 1024,
        HttpClientFactory = () => new HttpClient(new TelemetryTransport(settings, stopping)) { Timeout = TimeSpan.FromMilliseconds(settings.TimeoutMs) }
    };

    private sealed class TelemetryLifetime(IHostApplicationLifetime lifetime)
    {
        internal CancellationToken Token => lifetime.ApplicationStopping;
    }

    private sealed class PrivateTraceExporter(OtlpExporterOptions options, TelemetryPrivacy privacy) : OtlpTraceExporter(options)
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            var safe = new List<Activity>();
            foreach (var activity in batch) if (privacy.Sanitize(activity)) safe.Add(activity);
            if (safe.Count == 0) return ExportResult.Success;
            using var approved = new Batch<Activity>(safe.ToArray(), safe.Count);
            return base.Export(approved);
        }
    }

    private sealed class PrivateMetricExporter(OtlpExporterOptions options, TelemetryPrivacy privacy) : OtlpMetricExporter(options)
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            var safe = new List<Metric>();
            foreach (var metric in batch)
            {
                var operational = metric.MeterName == OperationalTelemetry.Name;
                bool allowed = operational || metric.Name == "http.server.request.duration" || TelemetryPrivacy.RuntimeMetrics.Contains(metric.Name, StringComparer.Ordinal);
                foreach (ref readonly var point in metric.GetMetricPoints())
                    foreach (var tag in point.Tags)
                        allowed &= operational ? OperationalTelemetry.IsBounded(tag.Key, tag.Value) : metric.Name == "http.server.request.duration" && tag.Key switch
                        {
                            "http.request.method" => TelemetryPrivacy.IsMethod(tag.Value),
                            "http.route" => privacy.IsRoute(tag.Value),
                            "http.response.status_code" => TelemetryPrivacy.IsStatus(tag.Value), _ => false
                        };
                if (allowed) safe.Add(metric);
            }
            if (safe.Count == 0) return ExportResult.Success;
            using var approved = new Batch<Metric>(safe.ToArray(), safe.Count);
            return base.Export(approved);
        }
    }
}
