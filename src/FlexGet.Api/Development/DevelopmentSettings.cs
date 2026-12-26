namespace FlexGet.Development;

internal static class DevelopmentSettings
{
    internal const string Marker = "FlexGet.NET isolated Aspire development v1\n";
    internal const string SyntheticYaml = "# Aspire development fixture; no feeds, integrations or notification destinations.\ntasks:\n  aspire_fixture: {}\n";

    internal static Dictionary<string, string> Build(string root, string instance, int port)
    {
        DevelopmentConfiguration.ValidateInstance(instance);
        if (port is < 1024 or > 65535) throw new InvalidOperationException("development-api-port-invalid");
        if (!Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root || Path.GetFileName(root) != instance ||
            Path.GetFileName(Path.GetDirectoryName(root)) != "aspire-dev" ||
            Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) != ".artifacts")
            throw new InvalidOperationException("development-storage-root-invalid");
        DevelopmentStorage.ValidateTree(root);
        if (File.ReadAllText(Path.Combine(root, ".development-instance")) != Marker)
            throw new InvalidOperationException("development-storage-marker-invalid");
        if (File.ReadAllText(Path.Combine(root, "sources", "config.yml")) != SyntheticYaml)
            throw new InvalidOperationException("development-yaml-changed");
        var password = File.ReadAllText(Path.Combine(root, "bootstrap-password.txt"));
        if (!System.Text.RegularExpressions.Regex.IsMatch(password, "\\AAspire9![0-9A-F]{48}\\z"))
            throw new InvalidOperationException("development-bootstrap-password-invalid");
        string Data(string file) => Path.Combine(root, "data", file);
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["FLEXGET_ASPIRE_ISOLATED"] = "1",
            ["FLEXGET_ASPIRE_INSTANCE"] = instance,
            ["FLEXGET_ASPIRE_ROOT"] = root,
            ["FLEXGET_ASPIRE_API_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ASPNETCORE_URLS"] = "http://localhost:" + port,
            ["FLEXGET_AUTH_DB"] = Data("auth.sqlite"),
            ["FLEXGET_EXECUTION_DB"] = Data("executions.sqlite"),
            ["FLEXGET_STATE_DB"] = Data("state.sqlite"),
            ["FLEXGET_INSTALLATION_IDENTITY"] = Path.Combine(root, "installation", "installation.json"),
            ["FLEXGET_DATA_PROTECTION_KEYS_DIR"] = Path.Combine(root, "keys"),
            ["FLEXGET_CONFIG_PATH"] = Path.Combine(root, "sources", "config.yml"),
            ["FLEXGET_LEGACY_DB"] = Path.Combine(root, "sources", "db-config.sqlite"),
            ["FLEXGET_SOURCE_UPLOAD_DIR"] = "",
            ["DOTNET_RUNNING_IN_CONTAINER"] = "false",
            ["FLEXGET_TRANSMISSION_ENABLED"] = "false",
            ["FLEXGET_TRANSMISSION_RPC_URL"] = "",
            ["FLEXGET_TMDB_READ_TOKEN"] = "",
            ["FLEXGET_SERIES_MOUNTS"] = "",
            ["FLEXGET_SERIES_IMPORT_OPERATOR_IDS"] = "",
            ["FLEXGET_TRUSTED_PROXY_NETWORK"] = "",
            ["FLEXGET_LEGACY_TIME_ZONE"] = "UTC",
            ["FLEXGET_SCHEDULER_POLL_SECONDS"] = "10",
            ["FLEXGET_BOOTSTRAP_ADMIN_USERNAME"] = "aspire-admin",
            ["FLEXGET_BOOTSTRAP_ADMIN_PASSWORD"] = password,
            ["Serilog:Using:0"] = "Serilog.Sinks.Console",
            ["Serilog:MinimumLevel:Default"] = "Information",
            ["Serilog:MinimumLevel:Override:Microsoft.AspNetCore"] = "Warning",
            ["Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore"] = "Warning",
            ["Serilog:WriteTo:0:Name"] = "Console"
        };
    }
}
