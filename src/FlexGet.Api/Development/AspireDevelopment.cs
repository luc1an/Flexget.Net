using System.Collections;

namespace FlexGet.Development;

internal static class AspireDevelopment
{
    internal static WebApplicationBuilder CreateBuilder(string[] args)
    {
        var marker = Environment.GetEnvironmentVariable("FLEXGET_ASPIRE_ISOLATED");
        if (string.IsNullOrEmpty(marker))
            return WebApplication.CreateBuilder(args);
        if (marker != "1") throw new InvalidOperationException("development-isolation-marker-invalid");

        // Match WebApplication's hosting precedence without constructing an app
        // builder (which would load JSON). Reject conflicting declarations as
        // well, so a higher-priority Development value cannot hide Production.
        using var hosting = new ConfigurationManager();
        hosting.AddEnvironmentVariables("ASPNETCORE_")
            .AddEnvironmentVariables("DOTNET_")
            .AddCommandLine(args);
        var environment = hosting[HostDefaults.EnvironmentKey] ?? Environments.Production;
        var declarations = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Where(entry => string.Equals((string)entry.Key, "ASPNETCORE_ENVIRONMENT", StringComparison.OrdinalIgnoreCase) ||
                string.Equals((string)entry.Key, "DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value?.ToString());
        if (!string.Equals(environment, Environments.Development, StringComparison.OrdinalIgnoreCase) ||
            declarations.Any(value => !string.IsNullOrEmpty(value) && !string.Equals(value, Environments.Development, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("development-isolation-requires-development");

        // Before host creation: prevent startup assemblies, root redirects and
        // runtime configuration from being interpreted by the framework.
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            DevelopmentConfiguration.RejectInherited((string)entry.Key, entry.Value?.ToString(), allowAspireConsole: true);
        if (args.Length != 0) throw new InvalidOperationException("development-api-arguments-rejected");
        var root = Environment.GetEnvironmentVariable("FLEXGET_ASPIRE_ROOT") ?? "";
        var instance = Environment.GetEnvironmentVariable("FLEXGET_ASPIRE_INSTANCE") ?? "";
        if (!int.TryParse(Environment.GetEnvironmentVariable("FLEXGET_ASPIRE_API_PORT"), out var port))
            throw new InvalidOperationException("development-api-port-invalid");
        var settings = DevelopmentSettings.Build(root, instance, port);
        DevelopmentTelemetry.Apply(settings, root, Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => entry.Value?.ToString(), StringComparer.OrdinalIgnoreCase));
        DevelopmentStorage.RestrictProcessFileCreation();
        // CreateEmptyBuilder never installs JSON, user secrets, environment or
        // command-line application providers. Keep its in-memory host settings.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [], EnvironmentName = environment,
            ContentRootPath = root, ApplicationName = typeof(Program).Assembly.GetName().Name
        });
        builder.Configuration.AddInMemoryCollection(settings.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));
        builder.WebHost.UseKestrel();
        builder.Services.AddRouting();
        builder.Host.UseDefaultServiceProvider(options => { options.ValidateScopes = true; options.ValidateOnBuild = true; });
        return builder;
    }
}
