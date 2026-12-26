using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.ConfigurationPreview;

namespace FlexGet.Api.Import
{
    /// <summary>
    /// The explicit command line entry of <see cref="LegacyImportAssessment"/>. The
    /// application never runs it. Its only output is the console and the report file the
    /// caller names, which must not exist yet.
    /// </summary>
    internal static class LegacyAssessmentCommand
    {
        internal const int Ready = 0, ReviewNeeded = 1, Blocked = 2, Failed = 3, Cancelled = 4;
        private const int MaximumPreviousReportBytes = 64 * 1024 * 1024;
        private const string Usage =
            "Usage: --database <legacy.sqlite> [--report <new.json> | --report -] [--state <state.sqlite> --owner <id>] [--compare <earlier.json>]";

        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            NewLine = "\n",
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };

        /// <summary>The report as JSON. Property order and array order are stable.</summary>
        internal static string Serialize(LegacyAssessmentReport report) => JsonSerializer.Serialize(report, Json);

        internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation = default)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2)
                if (args[i] is not ("--database" or "--report" or "--state" or "--owner" or "--compare")
                    || i + 1 >= args.Length || !values.TryAdd(args[i], args[i + 1]))
                {
                    stderr.WriteLine(Usage);
                    return Failed;
                }
            if (!values.ContainsKey("--database") || values.ContainsKey("--state") != values.ContainsKey("--owner"))
            {
                stderr.WriteLine(Usage);
                return Failed;
            }

            try
            {
                var previous = values.TryGetValue("--compare", out var earlier) ? PreviousFingerprint(earlier) : null;
                var report = LegacyImportAssessment.Assess(new(values["--database"], values.GetValueOrDefault("--state"),
                    values.GetValueOrDefault("--owner"), previous), cancellation);
                cancellation.ThrowIfCancellationRequested();
                var target = values.GetValueOrDefault("--report");
                // With the report on standard output the summary moves aside, to keep it parsable.
                if (target == "-")
                {
                    stdout.WriteLine(Serialize(report));
                    Summarize(report, stderr);
                }
                else
                {
                    Summarize(report, stdout);
                    if (target is not null)
                    {
                        // The writer refuses a path with "..", which a relative path may well
                        // have, so it is given the resolved ones.
                        try
                        {
                            LocalPreviewFiles.WriteReport(Path.GetFullPath(target), Serialize(report),
                                new[] { values["--database"], values.GetValueOrDefault("--state") }
                                    .OfType<string>().Select(Path.GetFullPath).ToArray());
                        }
                        catch (InvalidDataException)
                        {
                            stderr.WriteLine("The report was not written. --report must name a new file in an existing folder "
                                + "on a local drive, outside a git repository or under its .artifacts folder.");
                            return Failed;
                        }
                        stdout.WriteLine("Report written.");
                    }
                }
                return report.Readiness.Verdict switch
                {
                    LegacyAssessmentVerdict.Blocked => Blocked,
                    LegacyAssessmentVerdict.Ready when report.Identity.ImportedSeriesAbsentFromSource is null or 0 => Ready,
                    _ => ReviewNeeded
                };
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Assessment cancelled.");
                return Cancelled;
            }
            // Messages and paths of failures may be private, so none of them is repeated.
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                stderr.WriteLine("Assessment failed. Check the arguments and that --compare is an earlier report.");
                return Failed;
            }
        }

        /// <summary>The fingerprint of an earlier report. Nothing else of it is used.</summary>
        private static string? PreviousFingerprint(string path)
        {
            using var file = File.OpenRead(path);
            if (file.Length > MaximumPreviousReportBytes) throw new InvalidDataException();
            using var document = JsonDocument.Parse(file);
            var fingerprint = document.RootElement.GetProperty("source").GetProperty("fingerprint").GetString();
            return fingerprint is null || fingerprint.StartsWith("sha256:", StringComparison.Ordinal)
                ? fingerprint
                : throw new InvalidDataException();
        }

        private static void Summarize(LegacyAssessmentReport report, TextWriter output)
        {
            var source = report.Source;
            var readiness = report.Readiness;
            output.WriteLine("Legacy import assessment (read only; nothing was imported)");
            output.WriteLine($"Source: {source.Snapshot}, {source.Consistency}, integrity {source.Integrity}, schema {source.Schema}");
            output.WriteLine($"Fingerprint: {source.Fingerprint ?? "not available"}; size: {source.SizeBytes?.ToString() ?? "unknown"} bytes");
            if (report.Library is { } library)
                output.WriteLine($"Library: {library.Series} series, {library.Episodes} episodes, {library.EpisodeReleases} releases "
                    + $"({library.DownloadedReleases} downloaded), {library.Seasons} seasons ({library.DownloadedSeasonPacks} downloaded packs), "
                    + $"{library.Aliases} aliases, {library.TaskAssociations} task associations");
            output.WriteLine($"Verdict: {readiness.Verdict}");
            output.WriteLine($"Series: {readiness.Importable} importable now, {readiness.Blocked} blocked, of {readiness.TotalSeries}");
            output.WriteLine($"On their own evidence: {readiness.Ready} ready, {readiness.Incomplete} incomplete, "
                + $"{readiness.Conflicted} conflicted, {readiness.Unsupported} unsupported, {readiness.Unknown} not evaluated, "
                + $"{readiness.ExceedingLimits} over a limit");
            foreach (var blocker in readiness.GlobalBlockers) output.WriteLine("Blocks the whole source: " + blocker);
            foreach (var orphan in report.Orphans)
                output.WriteLine($"Orphans: {orphan.Category}: {orphan.Rows} ({orphan.BlockingRows} blocking, {orphan.HarmlessRows} harmless)");
            foreach (var group in report.Diagnostics.Where(item => item.Impact == LegacyDiagnosticImpact.Series)
                         .GroupBy(item => item.Code).OrderBy(group => group.Key, StringComparer.Ordinal))
                output.WriteLine($"Blocks single series: {group.Key}: {group.Count()} series");
            foreach (var group in report.Diagnostics.Where(item => item.Impact == LegacyDiagnosticImpact.None)
                         .GroupBy(item => item.Code).OrderBy(group => group.Key, StringComparer.Ordinal))
                output.WriteLine($"Noted, blocks nothing: {group.Key}: {group.Sum(item => item.Occurrences)} occurrences"
                    + (group.Any(item => item.LegacySeriesId is not null) ? $" in {group.Count()} series" : ""));
            foreach (var change in report.RequiredChanges) output.WriteLine($"Needed for {change.Code}: {change.Action}");
            var identity = report.Identity;
            output.WriteLine($"Source identity: not verified; import records {identity.ImportHistory}; {identity.Status}"
                + (identity.ImportedSeriesAbsentFromSource is { } absent ? $"; {absent} of {identity.ImportedSeries} imported series absent" : "")
                + (identity.SameAsPreviousAssessment is { } same ? $"; {(same ? "same" : "different")} snapshot as the earlier assessment" : ""));
            output.WriteLine("To confirm before any import: " + string.Join(", ", report.Review));
            output.WriteLine($"Duration: {report.Execution.DurationMilliseconds} ms");
        }
    }
}
