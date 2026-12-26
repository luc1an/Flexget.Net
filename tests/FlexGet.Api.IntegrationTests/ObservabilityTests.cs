using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Observability;
using FlexGet.Development;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

[CollectionDefinition("Process-wide telemetry", DisableParallelization = true)]
public sealed class ProcessWideTelemetryCollection;

// ActivitySource and Meter subscriptions observe the whole process. Keep the real
// exporter/privacy assertions isolated from other classes' application hosts.
[Collection("Process-wide telemetry")]
public sealed class ObservabilityTests
{
    private static WebApplicationFactory<Program> Enabled(ApiFixture fixture, Uri endpoint, bool poison = false) =>
        fixture.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("FlexGet:Telemetry:Enabled", "true");
            builder.UseSetting("FlexGet:Telemetry:Endpoint", endpoint.AbsoluteUri);
            builder.UseSetting("FlexGet:Telemetry:ApprovedEndpoint", endpoint.AbsoluteUri);
            builder.UseSetting("FlexGet:Telemetry:IntervalMs", "200");
            builder.UseSetting("FlexGet:Telemetry:TimeoutMs", "100");
            builder.UseSetting("FlexGet:Telemetry:QueueCapacity", "16");
            if (poison) builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, PoisonTelemetry>());
        });

    private sealed class PoisonTelemetry : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                Activity.Current?.SetTag("url.full", "SPAN_SECRET");
                Activity.Current?.SetTag("http.route", "ROUTE_SECRET");
                Activity.Current?.SetTag("authorization", "AUTH_SECRET");
                Activity.Current?.SetTag("exception.message", "TRACE_EXCEPTION_SECRET");
                Activity.Current?.SetStatus(ActivityStatusCode.Error, "STATUS_SECRET");
                Activity.Current?.SetBaggage("secret", "BAGGAGE_SECRET");
                if (Activity.Current is { } current) current.TraceStateString = "vendor=TRACESTATE_SECRET";
                await proceed();
                context.RequestServices.GetRequiredService<Serilog.ILogger>()
                    .ForContext("Password", "PROPERTY_SECRET").ForContext("Configuration", "YAML_SECRET")
                    .ForContext("WebhookUrl", "WEBHOOK_SECRET").ForContext("SourceContext", "SOURCE_SECRET")
                    .ForContext("TrackerPasskey", "TRACKER_SECRET").ForContext("TransmissionPassword", "TRANSMISSION_SECRET")
                    .ForContext("SmtpPassword", "SMTP_SECRET").ForContext("ApiKey", "KEY_SECRET").ForContext("NotificationBody", "NOTIFICATION_SECRET")
                    .Error(new Exception("EXCEPTION_SECRET"), "TEMPLATE_SECRET {Body}", "BODY_SECRET");
            });
            next(app);
        };
    }

    private static async Task<HttpResponseMessage> Login(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf?token=QUERY_SECRET");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        return await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15), "OTLP payload did not arrive.");
            await Task.Delay(30);
        }
    }

    [Fact]
    public async Task DisabledByDefaultAndGenericOtelSettingsDoNotEnableExport()
    {
        using var fixture = new ApiFixture();
        await using var factory = fixture.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "https://external.invalid/");
            builder.UseSetting("OTEL_SERVICE_NAME", "SECRET_SERVICE");
        });
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Null(factory.Services.GetService<TracerProvider>());
        Assert.Null(factory.Services.GetService<MeterProvider>());
        Assert.Null(factory.Services.GetService<TelemetryLogSink>());
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task RealPayloadsContainTracesMeasurementsCorrelationAndOnlyApprovedMetadata()
    {
        await using var collector = await OtlpTestCollector.Start();
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, collector.Endpoint, poison: true);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("traceparent", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");
        client.DefaultRequestHeaders.Add("Authorization", "Bearer HEADER_SECRET");
        client.DefaultRequestHeaders.Add("Cookie", "synthetic=COOKIE_SECRET");
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var authCookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-FlexGet.Auth=", StringComparison.Ordinal)).Split(';')[0].Split('=', 2)[1];
        using var route = await client.GetAsync("/api/tasks/PATH_SECRET?token=QUERY_SECRET");
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        using var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        factory.Services.GetRequiredService<TracerProvider>().ForceFlush(3000);
        factory.Services.GetRequiredService<MeterProvider>().ForceFlush(3000);
        try { await WaitUntil(() => new[] { "traces", "metrics", "logs" }.All(signal => collector.Payloads.Any(item => item.Signal == signal))); }
        catch { throw new InvalidOperationException("Received: " + string.Join(",", collector.Payloads.Select(item => item.Signal)) + "; log failures=" + factory.Services.GetRequiredService<TelemetryLogSink>().Failures); }
        var spans = OtlpWire.Records(collector.Payloads, "traces").Select(OtlpWire.Fields).ToArray();
        Assert.NotEmpty(spans);
        Assert.All(spans, span => Assert.Equal("0123456789abcdef0123456789abcdef", Convert.ToHexStringLower(span.Single(field => field.Number == 1).Data)));
        Assert.Contains(spans, span => span.Single(field => field.Number == 5).Text == "POST /api/auth/login");
        Assert.DoesNotContain(spans, span => span.Single(field => field.Number == 5).Text.Contains("/api/health", StringComparison.Ordinal));
        Assert.All(spans, span => Assert.True(span.Single(field => field.Number == 8).NumberValue >= span.Single(field => field.Number == 7).NumberValue));
        var spanIds = spans.Select(span => Convert.ToHexString(span.Single(field => field.Number == 2).Data)).ToHashSet();
        var logs = OtlpWire.Records(collector.Payloads, "logs").Select(OtlpWire.Fields).ToArray();
        Assert.Contains(logs, log => log.Any(field => field.Number == 10 && spanIds.Contains(Convert.ToHexString(field.Data))) &&
            log.Any(field => field.Number == 9 && Convert.ToHexStringLower(field.Data) == "0123456789abcdef0123456789abcdef"));
        await WaitUntil(() => OtlpWire.Records(collector.Payloads, "metrics").Select(OtlpWire.Fields).Any(metric =>
            metric.Any(field => field.Number == 1 && field.Text == "http.server.request.duration") &&
            metric.Any(field => field.Number == 9 && OtlpWire.Children(field.Data, 1).Any())));
        var metrics = OtlpWire.Records(collector.Payloads, "metrics").Select(OtlpWire.Fields).ToArray();
        Assert.Contains(metrics, metric => metric.Any(field => field.Number == 1 && field.Text == "http.server.request.duration") &&
            metric.Any(field => field.Number == 9 && OtlpWire.Children(field.Data, 1).Any()));
        Assert.Contains(metrics, metric => metric.Any(field => field.Number == 1 && field.Text.StartsWith("dotnet.", StringComparison.Ordinal)));
        foreach (var payload in collector.Payloads)
        {
            foreach (var resource in OtlpWire.Children(payload.Body, 1))
            {
                var attributes = OtlpWire.Attributes(OtlpWire.Children(resource, 1).Single(), 1);
                Assert.Equal(new[] { "deployment.environment.name", "service.name", "service.version" }, attributes.Keys.Order().ToArray());
                Assert.Equal("api", attributes["service.name"]);
                Assert.Equal(FlexGet.Api.BuildInformation.Current.ApplicationVersion, attributes["service.version"]);
                Assert.Equal("production", attributes["deployment.environment.name"]);
            }
        }
        var wireText = string.Join("\n", collector.Payloads.Select(item => Encoding.UTF8.GetString(item.Body)));
        foreach (var secret in new[] { "SPAN_SECRET", "ROUTE_SECRET", "AUTH_SECRET", "BAGGAGE_SECRET", "TRACESTATE_SECRET", "PROPERTY_SECRET",
            "YAML_SECRET", "WEBHOOK_SECRET", "SOURCE_SECRET", "EXCEPTION_SECRET", "TEMPLATE_SECRET", "BODY_SECRET", "PATH_SECRET", "QUERY_SECRET", "HEADER_SECRET", "COOKIE_SECRET",
            "TRACKER_SECRET", "TRANSMISSION_SECRET", "SMTP_SECRET", "KEY_SECRET", "NOTIFICATION_SECRET", "TRACE_EXCEPTION_SECRET", "STATUS_SECRET", authCookie, ApiFixture.Password,
            csrf.GetProperty("token").GetString()! }) Assert.DoesNotContain(secret, wireText);
        Assert.All(collector.PropagationHeaders, propagated => Assert.False(propagated));
        Assert.True(AppContext.TryGetSwitch("System.Net.Http.EnableActivityPropagation", out var propagation) && !propagation);
    }

    [Theory]
    [InlineData("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY")]
    [InlineData("OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_DIRECTORY_PATH")]
    [InlineData("OTEL_EXPORTER_OTLP_CERTIFICATE")]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT")]
    [InlineData("OTEL_INSTRUMENTATION_HTTP_KNOWN_METHODS")]
    public void HiddenSdkRetryStorageAndSignalOverridesAreNotPermitted(string name) =>
        Assert.False(TelemetrySettings.SafeSdkEnvironment([name]));

    [Fact]
    public async Task NativeJsonBooleanConfigurationCanApproveExport()
    {
        await using var collector = await OtlpTestCollector.Start();
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, collector.Endpoint).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("FlexGet:Telemetry:Enabled", "True");
            builder.UseSetting("FlexGet:Telemetry:Traces", "False");
        });
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True(factory.Services.GetRequiredService<TelemetrySettings>().Enabled);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FlexGet:Telemetry:Endpoint"] = collector.Endpoint.AbsoluteUri,
            ["FlexGet:Telemetry:ApprovedEndpoint"] = collector.Endpoint.AbsoluteUri
        }).AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes("{\"FlexGet\":{\"Telemetry\":{\"Enabled\":true,\"Traces\":false,\"Metrics\":true,\"Logs\":true}}}"))).Build();
        var parsed = TelemetrySettings.Read(configuration, factory.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>());
        Assert.True(parsed.Enabled);
        Assert.False(parsed.Traces);
        Assert.True(parsed.Metrics && parsed.Logs);
        Assert.False(factory.Services.GetRequiredService<TelemetrySettings>().Traces);
        await WaitUntil(() => collector.Payloads.Any(item => item.Signal == "logs"));
        Assert.DoesNotContain(collector.Payloads, item => item.Signal == "traces");
        var shutdown = Stopwatch.StartNew();
        await factory.DisposeAsync();
        await OwnershipReleased(fixture, shutdown);
    }

    [Fact]
    public async Task SignalsCanBeDisabledIndependentlyWithoutLosingOtherSignals()
    {
        await using var collector = await OtlpTestCollector.Start();
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, collector.Endpoint).WithWebHostBuilder(builder => builder.UseSetting("FlexGet:Telemetry:Logs", "false"));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        factory.Services.GetRequiredService<TracerProvider>().ForceFlush(2000);
        factory.Services.GetRequiredService<MeterProvider>().ForceFlush(2000);
        await WaitUntil(() => collector.Payloads.Any(item => item.Signal == "traces") && collector.Payloads.Any(item => item.Signal == "metrics"));
        Assert.DoesNotContain(collector.Payloads, item => item.Signal == "logs");
        Assert.Null(factory.Services.GetService<TelemetryLogSink>());
    }

    [Fact]
    public async Task ZeroRootSamplingStillExportsLogsAndMetrics()
    {
        await using var collector = await OtlpTestCollector.Start();
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, collector.Endpoint).WithWebHostBuilder(builder => builder.UseSetting("FlexGet:Telemetry:Sampling", "0"));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        factory.Services.GetRequiredService<TracerProvider>().ForceFlush(2000);
        factory.Services.GetRequiredService<MeterProvider>().ForceFlush(2000);
        await WaitUntil(() => collector.Payloads.Any(item => item.Signal == "logs") && collector.Payloads.Any(item => item.Signal == "metrics"));
        Assert.DoesNotContain(collector.Payloads, item => item.Signal == "traces");
    }

    [Theory]
    [InlineData("FlexGet:Telemetry:ApprovedEndpoint", "https://unapproved.invalid/")]
    [InlineData("FlexGet:Telemetry:Sampling", "bad")]
    [InlineData("FlexGet:Telemetry:Sampling", "NaN")]
    [InlineData("FlexGet:Telemetry:TimeoutMs", "999999")]
    [InlineData("FlexGet:Telemetry:QueueCapacity", "999999")]
    public async Task InvalidTelemetryConfigurationDisablesOnlyTelemetry(string key, string value)
    {
        await using var collector = await OtlpTestCollector.Start();
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, collector.Endpoint).WithWebHostBuilder(builder => builder.UseSetting(key, value));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False(factory.Services.GetRequiredService<TelemetrySettings>().Enabled);
        Assert.Empty(collector.Payloads);
    }

    [Fact]
    public async Task BoundedLogQueueDropsOnSaturationAndSlowResponsesCannotHoldDisposal()
    {
        await using var collector = await OtlpTestCollector.Start();
        collector.Slow = true;
        var settings = new TelemetrySettings(collector.Endpoint, true, true, true, 1, 100, 200, 16, "development", null, null);
        var sink = new TelemetryLogSink(settings, new TelemetryPrivacy(new Microsoft.AspNetCore.Http.HttpContextAccessor()));
        var entry = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Error, new Exception("QUEUE_SECRET"),
            new MessageTemplateParser().Parse("BODY_SECRET"), [new("Password", new ScalarValue("PASSWORD_SECRET"))]);
        var elapsed = Stopwatch.StartNew();
        for (int i = 0; i < 10000; i++) sink.Emit(entry);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(sink.Dropped > 0); Assert.InRange(sink.Buffered, 0, 16);
        await WaitUntil(() => collector.Requests > 0);
        elapsed.Restart(); sink.Dispose();
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2));
        Assert.DoesNotContain("SECRET", string.Join("", collector.Payloads.Select(item => Encoding.UTF8.GetString(item.Body))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowResponseBodiesCannotDelayRequestsOrHostShutdown(bool sampled)
    {
        await using var collector = await OtlpTestCollector.Start();
        collector.Slow = true;
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, collector.Endpoint).WithWebHostBuilder(builder => builder.UseSetting("FlexGet:Telemetry:Sampling", sampled ? "1" : "0"));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var elapsed = Stopwatch.StartNew();
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
        await WaitUntil(() => collector.Requests > 0);
        elapsed.Restart();
        await factory.DisposeAsync();
        await OwnershipReleased(fixture, elapsed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableOrDisconnectedCollectorDoesNotChangeAuthenticationOrExecutionState(bool disconnect)
    {
        var collector = await OtlpTestCollector.Start();
        var endpoint = collector.Endpoint;
        if (!disconnect) await collector.DisposeAsync();
        using var fixture = new ApiFixture();
        await using var factory = Enabled(fixture, endpoint);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        if (disconnect)
        {
            using var ready = await client.GetAsync("/healthz");
            await collector.DisposeAsync();
        }
        var elapsed = Stopwatch.StartNew();
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var me = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
        Assert.NotEmpty(factory.Services.GetRequiredService<FlexGet.Api.Management.ManagementLogs>().Snapshot().Items);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(fixture.DirectoryPath, "executions.sqlite")};Mode=ReadOnly;Pooling=False");
        db.Open(); using var command = db.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM executions";
        Assert.Equal(0L, command.ExecuteScalar());
        elapsed.Restart();
        await factory.DisposeAsync();
        await OwnershipReleased(fixture, elapsed);
    }

    private static async Task OwnershipReleased(ApiFixture fixture, Stopwatch elapsed)
    {
        // Program.RunAsync's final disposal and WebApplicationFactory's disposal
        // can overlap. Verify actual ownership release, not just StopAsync return.
        var ownershipPath = Path.Combine(fixture.DirectoryPath, "executions.sqlite.owner.lock");
        while (true)
        {
            try { using var ownership = File.Open(ownershipPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
            catch (IOException) { Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2)); await Task.Delay(20); }
        }
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2));
    }
}
