using System.Diagnostics;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Observability;
using FlexGet.Api.Simulation;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Operations;

/// <summary>One configured path of a task that needs filesystem evidence, as found now.</summary>
/// <param name="Path">The configured source path, sanitized.</param>
/// <param name="Mount">The authorized mount it maps to, sanitized; null when there is no mapping.</param>
/// <param name="Status">available, unavailable or unknown.</param>
/// <param name="Reason">A <see cref="FilesystemReasons"/> code.</param>
internal sealed record FilesystemPath(string Path, string? Mount, bool Mapped, bool? Exists, bool? Readable, string Status, string Reason);

internal sealed record FilesystemDependency(string Task, string Status, string Reason, FilesystemPath[] Paths);

/// <param name="State">checked, configuration-unavailable or not-run.</param>
internal sealed record FilesystemDependencyReport(DateTimeOffset At, string State, string Origin, long DurationMs, FilesystemDependency[] Tasks)
{
    /// <summary>What this report can establish, and what it cannot.</summary>
    public string Establishes { get; } =
        "Whether each configured mount is mapped, present and readable at the time of the check. It does not show that a later " +
        "execution could read it, and it is never used as filesystem verification of an execution.";
}

/// <summary>
/// A bounded, observational check of the filesystem dependencies the configured tasks need: is
/// each configured path mapped to an authorized mount, is that mount there, can it be read. It
/// reads one directory entry at most per path, never scans, never mounts, never blocks the
/// application, and changes nothing that decides: a task whose mount is missing keeps having its
/// candidates withheld by the execution itself.
/// </summary>
internal sealed class FilesystemDependencies(ImportedSources sources, IConfiguration configuration, TimeProvider clock,
    ILogger<FilesystemDependencies> logger)
{
    /// <summary>How long one directory may take to answer whether it can be read.</summary>
    internal static readonly TimeSpan PathTimeout = TimeSpan.FromSeconds(3);
    /// <summary>How long a whole check may take.</summary>
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);
    private const int MaximumTasks = 500, MaximumPaths = 16;

    /// <summary>The check made when the application started; null until it finished.</summary>
    internal FilesystemDependencyReport? Startup { get; private set; }

    /// <summary>Lets a test answer for a directory instead of the disk. Unused by the application.</summary>
    internal Func<string, (bool Exists, bool? Readable, string Reason)?>? Probe { get; set; }

    internal FilesystemDependencyReport Check(string origin, CancellationToken cancellation)
    {
        var watch = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(CheckTimeout);
        var tasks = new List<FilesystemDependency>();
        string state = "checked";
        try
        {
            using var lease = sources.Acquire();
            if (lease.ConfigurationPath is not { } path || new FileInfo(path).Length > TaskYamlMetadata.MaximumBytes)
                state = "configuration-unavailable";
            else
            {
                var yaml = File.ReadAllText(path);
                var declared = ConfiguredTaskReader.ReadSnapshot(yaml);
                for (var i = 0; i < declared.Count && i < MaximumTasks; i++)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    var task = ConfiguredTaskReader.Expand(yaml, "T" + (i + 1), limit.Token);
                    if (!task.Mapping.TryGetValue("exists_series", out var options)) continue;
                    tasks.Add(One(declared[i].Name, options, limit.Token));
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { state = "time-limit"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or ArgumentException or KeyNotFoundException)
        { state = "configuration-unavailable"; }
        var report = new FilesystemDependencyReport(clock.GetUtcNow(), state, origin, watch.ElapsedMilliseconds, [.. tasks]);
        if (state != "checked") logger.LogWarning("Filesystem dependency check did not complete: {ReasonCode}.", state);
        foreach (var task in report.Tasks)
            logger.Write(task.Status == "available" ? OperationalEvents.FilesystemDependency : OperationalEvents.FilesystemDependencyUnavailable,
                ("Task", task.Task), ("Status", task.Status), ("ReasonCode", task.Reason));
        if (origin == "startup") Startup = report;
        return report;
    }

    private FilesystemDependency One(string name, ConfigurationValue options, CancellationToken cancellation)
    {
        var paths = options;
        if (options.Kind == ConfigurationValueKind.Mapping && !options.Mapping.TryGetValue("path", out paths))
            return new(name, "unavailable", FilesystemReasons.UnsupportedConfiguration, []);
        var roots = paths!.Kind == ConfigurationValueKind.String ? [paths.StringValue ?? ""]
            : paths.Kind == ConfigurationValueKind.Sequence ? paths.Items.Select(p => p.StringValue ?? "").ToArray() : [];
        if (roots.Length is 0 or > MaximumPaths) return new(name, "unavailable", FilesystemReasons.UnsupportedConfiguration, []);
        Dictionary<string, string>? mappings = null;
        string? mappingProblem = null;
        var json = configuration["FLEXGET_SERIES_MOUNTS"];
        if (json is null) mappingProblem = FilesystemReasons.MappingMissing;
        else if (json.Length > 16384) mappingProblem = FilesystemReasons.MappingInvalid;
        else
            try
            {
                mappings = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (mappings is null || mappings.Count > 16) mappingProblem = FilesystemReasons.MappingInvalid;
            }
            catch (JsonException) { mappingProblem = FilesystemReasons.MappingInvalid; }
        var checkedPaths = roots.Distinct(StringComparer.Ordinal).Select(root =>
        {
            var shown = LogSafety.Value(root, 200);
            if (root.Contains("{{", StringComparison.Ordinal) || root.Contains("{%", StringComparison.Ordinal))
                return new FilesystemPath(shown, null, false, null, null, "unavailable", FilesystemReasons.UnsupportedConfiguration);
            if (mappingProblem is not null) return new FilesystemPath(shown, null, false, null, null, "unavailable", mappingProblem);
            if (!mappings!.TryGetValue(root, out var mount))
                return new FilesystemPath(shown, null, false, null, null, "unavailable", FilesystemReasons.MappingMissing);
            var mounted = LogSafety.Value(mount, 200);
            if (!Path.IsPathFullyQualified(mount))
                return new FilesystemPath(shown, mounted, true, null, null, "unavailable", FilesystemReasons.MappingInvalid);
            var (exists, readable, reason) = Probe?.Invoke(mount) ?? Inspect(mount, cancellation);
            return new FilesystemPath(shown, mounted, true, exists, readable,
                reason == FilesystemReasons.Available ? "available" : reason is FilesystemReasons.InventoryTimeout or FilesystemReasons.Unknown
                    ? "unknown" : "unavailable", reason);
        }).ToArray();
        var worst = checkedPaths.FirstOrDefault(p => p.Status == "unavailable") ?? checkedPaths.FirstOrDefault(p => p.Status == "unknown");
        return new(name, worst?.Status ?? "available", worst?.Reason ?? FilesystemReasons.Available, checkedPaths);
    }

    /// <summary>Exists, no link on the way, and one entry can be read within the time limit. Nothing more.</summary>
    private static (bool Exists, bool? Readable, string Reason) Inspect(string mount, CancellationToken cancellation)
    {
        var watch = Stopwatch.StartNew();
        (bool, bool?, string) Done((bool, bool?, string) result)
        {
            OperationalTelemetry.InventoryDuration.Record(watch.Elapsed.TotalSeconds, OperationalTelemetry.Tag("flexget.filesystem.reason", result.Item3));
            OperationalTelemetry.Inventories.Add(1, OperationalTelemetry.Tag("flexget.filesystem.reason", result.Item3));
            return result;
        }
        // An unresponsive network share may hold a thread; it is never waited for beyond the limit.
        var probe = Task.Run<(bool, bool?, string)>(() =>
        {
            try
            {
                var directory = new DirectoryInfo(mount);
                if (!directory.Exists) return (false, null, FilesystemReasons.DirectoryMissing);
                for (var ancestor = directory; ancestor is not null; ancestor = ancestor.Parent)
                    if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0) return (true, null, FilesystemReasons.UnsupportedLink);
                using var entries = directory.EnumerateFileSystemInfos().GetEnumerator();
                entries.MoveNext();
                return (true, true, FilesystemReasons.Available);
            }
            catch (UnauthorizedAccessException) { return (true, false, FilesystemReasons.AccessDenied); }
            catch (DirectoryNotFoundException) { return (false, null, FilesystemReasons.DirectoryMissing); }
            catch (IOException) { return (true, false, FilesystemReasons.IoError); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Security.SecurityException)
            { return (false, null, FilesystemReasons.Unknown); }
        }, CancellationToken.None);
        try
        {
            return Done(probe.Wait(PathTimeout, cancellation) ? probe.Result : (true, null, FilesystemReasons.InventoryTimeout));
        }
        catch (OperationCanceledException) { return Done((true, null, FilesystemReasons.InventoryTimeout)); }
    }
}

/// <summary>Runs the dependency check once after the application started, in the background.</summary>
internal sealed class FilesystemDependencyStartup(FilesystemDependencies dependencies, ILogger<FilesystemDependencyStartup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Never on the start path: a missing NAS must not delay or stop the application.
        await Task.Yield();
        try { await Task.Run(() => dependencies.Check("startup", stoppingToken), stoppingToken); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        { logger.LogWarning("Filesystem dependency startup check failed: {ErrorType}.", e.GetType().Name); }
    }
}

public static class FilesystemDependencyEndpoints
{
    public static void MapFilesystemDependencies(this RouteGroupBuilder api)
    {
        api.MapGet("/management/filesystem-dependencies", (HttpContext context, FilesystemDependencies dependencies) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(dependencies.Check("request", context.RequestAborted));
        }).RequireAuthorization(FlexGet.Api.Auth.RecoveryOperators.Policy);
    }
}
