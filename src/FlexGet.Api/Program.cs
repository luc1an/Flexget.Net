using FlexGet.Api;
using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.Configuration;
using FlexGet.Api.Auth;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using FlexGet.Api.Operations;
using FlexGet.Api.Management;
using FlexGet.Api.Import;
using FlexGet.Api.Authority;
using FlexGet.Api.Recovery;
using Microsoft.AspNetCore.Http.Features;
using FlexGet.Api.Simulation;
using FlexGet.Api.Observability;

public partial class Program
{
    public static async Task Main(string[] args)
    {
        try { await Start(args); }
        // An expected refusal of the installation's storage ends the process like the offline operations do:
        // its one-line message, which begins with the refusal code, on standard error, and exit code 1 (S4D).
        // Nothing was created or changed. Every other exception keeps its normal diagnostics. Only the process
        // that FlexGet.Api itself started ends here: a host that runs Program inside another entry assembly,
        // such as WebApplicationFactory or a test harness, still receives the exception.
        catch (Exception refusal) when (refusal is InstallationStorageException or SourceStorageException
                                        && System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly)
        {
            Console.Error.WriteLine(refusal.Message);
            Environment.ExitCode = 1;
        }
    }

    private static async Task Start(string[] args)
    {
        // An offline diagnostic that starts nothing of the application.
        if (args.Length > 0 && args[0] == "--compare-logs")
        {
            Environment.ExitCode = LogComparison.Run(args[1..], Console.Out, Console.Error);
            return;
        }
        // The offline storage operations share the configuration of the application and start nothing of it.
        var operation = args.Length > 0 && args[0] is InstallationStorage.ProvisionCommand or InstallationStorage.AdoptCommand ? args[0] : null;
        var builder = FlexGet.Development.AspireDevelopment.CreateBuilder(operation is null ? args : args[1..]);
        if (operation is not null)
        {
            // Recovery is an explicit offline selection, never an environment/configuration bypass.
            string? generation = operation == InstallationStorage.AdoptCommand && args.Length == 3 && args[1] == "--recover-source-generation" ? args[2] : null;
            Environment.ExitCode = InstallationStorage.Run(operation, builder.Configuration, builder.Environment.ContentRootPath, Console.Out, Console.Error, generation);
            return;
        }
        // Before any service exists that could create or change storage (S4B.2). A refusal ends the start.
        builder.Services.AddSingleton(InstallationStorage.RequireEstablished(builder.Configuration, builder.Environment.ContentRootPath));
        builder.Services.AddApiObservability(builder.Configuration, builder.Environment);
        builder.Services.AddSourceAndSimulationServices();
        builder.Services.AddTorrentExecutionServices();
        builder.Services.Configure<FormOptions>(options =>
        {
            options.MultipartBodyLengthLimit = ImportedSources.MaxRequestBytes;
            options.ValueCountLimit = 4; options.ValueLengthLimit = 32;
        });
        builder.Services.AddSingleton(services => new FlexGet.Api.Observability.OperationalLogOutputs(
            FlexGet.Api.Observability.OperationalLoggingSettings.Read(builder.Configuration), services.GetRequiredService<TimeProvider>(),
            configured: FlexGet.Api.Observability.OperationalLogging.ConfiguredDestinations(builder.Configuration)));
        builder.Services.AddSerilog((services, logger) =>
        {
            // Levels and enrichment come from configuration. Destinations do not: every one of
            // them is built here, behind redaction (docs/operational-logging.md).
            logger.ReadFrom.Configuration(FlexGet.Api.Observability.OperationalLogging.WithoutDestinations(builder.Configuration))
                .ReadFrom.Services(services)
                .Enrich.FromLogContext()
                .Filter.ByExcluding(ManagementLogs.IsRoutineRequest)
                .WriteTo.Sink(services.GetRequiredService<FlexGet.Api.Observability.OperationalLogOutputs>())
                .WriteTo.Sink(services.GetRequiredService<ManagementLogs>());
            logger.AddTelemetrySink(services);
        }, preserveStaticLogger: true);
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            options.ForwardLimit = 1;
            var proxyNetwork = builder.Configuration["FLEXGET_TRUSTED_PROXY_NETWORK"];
            if (!string.IsNullOrWhiteSpace(proxyNetwork))
            {
                var network = System.Net.IPNetwork.Parse(proxyNetwork);
                if (network.PrefixLength == 0) throw new InvalidOperationException("The trusted proxy network must not include every address.");
                options.KnownIPNetworks.Add(network);
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            }
        });
        builder.WebHost.UseUrls(builder.Configuration["ASPNETCORE_URLS"] ?? "http://localhost:5080");
        builder.Services.AddApplicationAuthentication(builder.Configuration, builder.Environment);

        // Disposed also when the rest of the start fails, so the ledger is never left owned.
        await using var app = builder.Build();
        // The ledger first: it takes the ownership lock and, like the state store after it, compares its
        // identity again on the connection it writes with. The managed sources open with the state store,
        // accounts after both.
        app.Services.GetRequiredService<IExecutionHistoryStore>();
        app.Services.GetRequiredService<FlexGet.Api.State.NativeStateStore>();
        var diagnostics = app.Services.GetRequiredService<FlexGet.Api.Operations.OperationalRecorder>();
        app.Lifetime.ApplicationStarted.Register(() => diagnostics.Instance("started"));
        app.Lifetime.ApplicationStopping.Register(() => diagnostics.Instance("stopping"));
        OperationalTelemetry.Gauges(() =>
        {
            try
            {
                var ledger = app.Services.GetRequiredService<FlexGet.Api.Execution.IExecutionHistoryStore>();
                return ledger is FlexGet.Api.Execution.IOperationalLedger operational ? new(operational.OpenIntents()) : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        });
        // Inside the activation's write lock, before anything changes: a failure stops the activation.
        app.Services.GetRequiredService<ImportedSources>().BeforeActivation = () =>
            app.Services.GetRequiredService<FlexGet.Api.State.NativeStateStore>().FenceBaselines(null, "sources-review-required");
        await BootstrapAdmin.InitializeAsync(app.Services, app.Configuration);
        app.Services.GetRequiredService<FlexGet.Api.State.NativeStateStore>().HistoricalCoverage = app.Services.GetRequiredService<IHistoricalTechnicalCoverage>();
        // A new or verifiably used pair of stores is bound before anything writes to either. A
        // pair that cannot be bound stops submissions, not the application.
        try { app.Services.GetRequiredService<FlexGet.Api.Authority.StorePairing>().Verify(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
            or Microsoft.Data.Sqlite.SqliteException)
        { app.Logger.LogWarning("Store pairing could not be verified at start: {ErrorType}.", e.GetType().Name); }
        app.UseForwardedHeaders();
        app.UseSerilogRequestLogging(options => options.Logger = app.Services.GetRequiredService<Serilog.ILogger>());
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.EndpointNameMetadata>()?.EndpointName is "ValidateRawConfiguration" or "SaveRawConfiguration")
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = 1024 * 1024;
                if (context.Request.ContentLength > 1024 * 1024) { context.Response.StatusCode = 413; return; }
                if (string.IsNullOrEmpty(context.Request.Headers["X-CSRF-TOKEN"])) { context.Response.StatusCode = 400; return; }
            }
            if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.EndpointNameMetadata>()?.EndpointName == "CapturedRssSimulation")
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = RssSimulations.MaxRequestBytes;
                if (context.Request.ContentLength > RssSimulations.MaxRequestBytes) { context.Response.StatusCode = 413; return; }
                if (string.IsNullOrEmpty(context.Request.Headers["X-CSRF-TOKEN"])) { context.Response.StatusCode = 400; return; }
            }
            if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.EndpointNameMetadata>()?.EndpointName == "InspectManualTorrentFile")
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = ManualTorrentCoordinator.MaximumUploadBytes;
                if (context.Request.ContentLength > ManualTorrentCoordinator.MaximumUploadBytes)
                {
                    context.Response.StatusCode = 413;
                    await context.Response.WriteAsJsonAsync(new { error = "manual-file-size-limit" });
                    return;
                }
                if (string.IsNullOrEmpty(context.Request.Headers["X-CSRF-TOKEN"])) { context.Response.StatusCode = 400; return; }
            }
            if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.EndpointNameMetadata>()?.EndpointName == "UploadCopiedSources")
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = ImportedSources.MaxRequestBytes;
                if (context.Request.ContentLength > ImportedSources.MaxRequestBytes) { context.Response.StatusCode = 413; return; }
                // Header-only CSRF for uploads prevents parsing a multipart body before validation.
                if (string.IsNullOrEmpty(context.Request.Headers["X-CSRF-TOKEN"])) { context.Response.StatusCode = 400; return; }
            }
            await next(context);
        });
        // Liveness: the process answers, and its storage was the installation's when it started. Whether
        // submissions are admitted is told by /api/management/pairing and /api/management/installation.
        app.MapGet("/healthz", () => Results.Ok(new { status = "ready" })).AllowAnonymous();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") &&
                !HttpMethods.IsGet(context.Request.Method) &&
                !HttpMethods.IsHead(context.Request.Method) &&
                !HttpMethods.IsOptions(context.Request.Method))
            {
                var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
                try { await antiforgery.ValidateRequestAsync(context); }
                catch (AntiforgeryValidationException) { context.Response.StatusCode = 400; return; }
            }
            await next(context);
        });
        app.MapAuthentication();

        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapManagement();
        api.MapSeriesImport();
        api.MapRecovery();
        api.MapNativeSeriesRegistration();
        api.MapHistoricalBaselines();
        api.MapHistoricalFacts();
        api.MapExternalEpisodeEvidence();
        api.MapHistoricalReconciliation();
        api.MapHistoricalReferences();
        api.MapNativeSeriesManagement();
        api.MapAuthority();
        api.MapFilesystemDependencies();
        api.MapConfigurationEditor();
        api.MapRssSimulation();
        api.MapMetadata();
        api.MapControlledExecution();
        api.MapScheduleManagement();
        api.MapGet("/version", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(FlexGet.Api.BuildInformation.Current);
        });
        api.MapGet("/health", () => Results.Ok(new
        {
            status = "healthy",
            version = FlexGet.Api.BuildInformation.Current.ApplicationVersion
        }));
        api.MapTaskReads();
        api.MapSeriesReads();
        app.RegisterTelemetryRoutes();
        await app.RunAsync();
    }
}



