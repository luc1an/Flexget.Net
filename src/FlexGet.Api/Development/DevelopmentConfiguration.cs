using System.Text.RegularExpressions;

namespace FlexGet.Development;

internal static class DevelopmentConfiguration
{
    internal static string ValidateInstance(string instance)
    {
        if (!Regex.IsMatch(instance, "\\A[a-z0-9][a-z0-9-]{0,31}\\z") || instance is "con" or "prn" or "aux" or "nul" ||
            Regex.IsMatch(instance, "\\A(com|lpt)[0-9]\\z"))
            throw new InvalidOperationException("development-instance-invalid");
        return instance;
    }

    internal static void RejectInherited(string name, string? value, bool allowAspireConsole = false)
    {
        if (string.IsNullOrEmpty(value)) return;
        var normalized = name.Replace("__", ":", StringComparison.Ordinal).ToUpperInvariant();
        foreach (var prefix in new[] { "ASPNETCORE_", "DOTNET_" })
            if (normalized.StartsWith(prefix, StringComparison.Ordinal)) normalized = normalized[prefix.Length..];
        // Aspire itself supplies these console-only settings after the launcher
        // has checked its inherited environment. The child discards them along
        // with every other default configuration source before service startup.
        if (allowAspireConsole &&
            ((normalized == "LOGGING:CONSOLE:FORMATTERNAME" && value is "simple" or "json") ||
             (normalized == "LOGGING:CONSOLE:FORMATTEROPTIONS:INCLUDESCOPES" && value == "true"))) return;
        var section = normalized.Split(':')[0];
        if (section is "KESTREL" or "SERILOG" or "CONNECTIONSTRINGS" or "LOGGING" or "CONTENTROOT" or "WEBROOT" or
            "APPLICATIONNAME" or "HOSTINGSTARTUPASSEMBLIES" or "HOSTINGSTARTUPEXCLUDEASSEMBLIES" or
            "STARTUP_HOOKS" or "ADDITIONAL_DEPS" or "SHARED_STORE" or "STARTUPASSEMBLY" or "CONFIG" or "CONFIGFILE" or
            "FORWARDEDHEADERS_ENABLED" or "HTTP_PORTS" or "HTTPS_PORTS" or "PREFERHOSTINGURLS" ||
            normalized.StartsWith("CORECLR_", StringComparison.Ordinal) || normalized.StartsWith("COR_", StringComparison.Ordinal) ||
            normalized == "NODE_OPTIONS")
            throw new InvalidOperationException($"development-inherited-setting-rejected: {name}");
    }
}
