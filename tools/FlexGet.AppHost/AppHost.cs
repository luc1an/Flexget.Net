using FlexGet.AppHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
    FlexGet.Development.DevelopmentConfiguration.RejectInherited((string)entry.Key, entry.Value?.ToString());
var builder = DistributedApplication.CreateBuilder(args);
if (builder.ExecutionContext.IsPublishMode)
    throw new InvalidOperationException("This AppHost is development-only. Use the existing Docker Compose deployment.");

var development = DevelopmentEnvironment.Create(builder.AppHostDirectory);
FlexGet.Development.DevelopmentStorage.RestrictProcessFileCreation();
builder.Services.AddLogging(logging => logging.ClearProviders().AddConsole());
IResourceBuilder<ProjectResource> Api(string name)
{
    var project = builder.AddProject<Projects.FlexGet_Api>(name, options =>
        {
            options.ExcludeLaunchProfile = true;
            options.ExcludeKestrelEndpoints = true;
        })
        .WithEnvironment("ASPNETCORE_URLS", "http://localhost:" + development.ApiPort)
        .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
        .WithEnvironment("DOTNET_ENVIRONMENT", "Development");
    foreach (var (key, value) in development.ApiEnvironment)
        project.WithEnvironment(key, value);
    return project;
}

var api = Api("api")
    .WithHttpEndpoint(port: development.ApiPort, targetPort: development.ApiPort, isProxied: false)
    .WithHttpHealthCheck("/healthz");
// The same explicit operation a deployment runs by hand, only for a new disposable instance.
if (development.IsNew)
    api.WaitForCompletion(Api("api-provision").WithArgs("--provision-installation"));

var telemetrySetting = Environment.GetEnvironmentVariable("FLEXGET_ASPIRE_TELEMETRY_ENABLED");
var telemetryEnabled = telemetrySetting is null || bool.TryParse(telemetrySetting, out var enabled) && enabled;
var dashboardEndpoint = builder.Configuration["ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL"];
FlexGet.Development.DevelopmentTelemetry.Approve(development.Root, telemetryEnabled ? dashboardEndpoint : null);
if (telemetryEnabled && !string.IsNullOrEmpty(dashboardEndpoint))
    api.WithOtlpExporter(OtlpProtocol.HttpProtobuf);
// Aspire's broad development defaults include retries, unredacted queries and
// AI content capture. Stage 3 uses none of these. Explicit empty overrides also
// prevent the process from inheriting a parent value after removal.
foreach (var name in new[] { "OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY", "OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_DISABLE_URL_QUERY_REDACTION",
    "OTEL_DOTNET_EXPERIMENTAL_HTTPCLIENT_DISABLE_URL_QUERY_REDACTION", "OTEL_TRACES_SAMPLER", "OTEL_METRICS_EXEMPLAR_FILTER",
    "OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT" }) api.WithEnvironment(name, "");

// AddViteApp owns its http endpoint. Keep npm run dev, HTTP and the existing /api proxy.
#pragma warning disable ASPIREJAVASCRIPT001
var web = builder.AddViteApp("web", "../../web", "dev")
    .WithNpm(installCommand: "ci")
    .WithEndpoint("http", endpoint =>
    {
        endpoint.Port = development.WebPort;
        endpoint.TargetPort = development.WebPort;
        endpoint.IsProxied = false;
    })
    .WithArgs("--host", "localhost", "--port", development.WebPort.ToString(), "--strictPort")
    .WithHttpHealthCheck("/")
    .WaitFor(api);
#pragma warning restore ASPIREJAVASCRIPT001

foreach (var key in development.ClearedEnvironment)
    web.WithEnvironment(key, "");
web.WithEnvironment("FLEXGET_API_URL", api.GetEndpoint("http"));

Console.WriteLine($"Development instance: {development.Instance}; storage: {development.Root}");
Console.WriteLine($"Local-only sign-in: aspire-admin; password file: {development.PasswordFile}");
Console.WriteLine("Execution is disabled. Native source uploads are unavailable. Dashboard telemetry is optional and sanitized.");
builder.Build().Run();
