using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Core.Execution;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Simulation
{
    /// <summary>Documented bounds for one read-only inventory scan.</summary>
    internal sealed record InventoryLimits(int MaximumEntries = 4096, int MaximumNameBytes = 262144,
        int MaximumDepth = 3, int MaximumNameLength = 512, TimeSpan? Timeout = null)
    {
        /// <summary>Immediate children only, as the original adapter scanned.</summary>
        internal static readonly InventoryLimits Default = new();

        /// <summary>A recursive scan necessarily observes more entries.</summary>
        internal static readonly InventoryLimits Recursive = new(16384, 1024 * 1024, 3);

        internal TimeSpan EffectiveTimeout => Timeout ?? TimeSpan.FromSeconds(3);
    }

    /// <summary>
    /// Where the filesystem an evaluation read came from (architecture §45.3). Only the two
    /// verified values say anything about the disk.
    /// </summary>
    internal static class FilesystemProvenance
    {
        internal const string VerifiedInventory = "verified-inventory", VerifiedEmpty = "verified-empty",
            SyntheticEmpty = "synthetic-empty", Unavailable = "unavailable", Unreadable = "unreadable",
            MissingMount = "missing-mount", ResourceLimit = "resource-limit", NotApplicable = "not-applicable", Unknown = "unknown";

        internal static bool Verified(string value) => value is VerifiedInventory or VerifiedEmpty;
    }

    /// <summary>
    /// Why there is, or is not, a filesystem inventory: stable codes for diagnostics only. The
    /// provenance above stays what decisions read; a reason never changes a decision.
    /// </summary>
    internal static class FilesystemReasons
    {
        internal const string Available = "available", NotConfigured = "not-configured", UnsupportedConfiguration = "unsupported-configuration",
            MappingMissing = "mapping-missing", MappingInvalid = "mapping-invalid", DirectoryMissing = "directory-missing",
            AccessDenied = "access-denied", InventoryTimeout = "inventory-timeout", EntryLimit = "entry-limit", NameSizeLimit = "name-size-limit",
            UnsupportedLink = "unsupported-link", ParseFailure = "inventory-parse-failure", ParseTimeout = "inventory-parse-timeout",
            IoError = "io-error", Unknown = "unknown";

        internal static readonly string[] All = [Available, NotConfigured, UnsupportedConfiguration, MappingMissing, MappingInvalid,
            DirectoryMissing, AccessDenied, InventoryTimeout, EntryLimit, NameSizeLimit, UnsupportedLink, ParseFailure, ParseTimeout, IoError, Unknown];
    }

    // Private, bounded filename evidence. Never opens media contents or returns paths.
    internal sealed record MountedSeriesInventory(string[] Names, string Policy, byte[] Fingerprint)
    {
        // Additional metadata for explicit evidence capture; acceptance continues to use Names.
        internal IReadOnlySet<string> MediaFiles { get; init; } = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
            { ".avi", ".mkv", ".mp4", ".mpg", ".m4v", ".ts", ".wmv", ".webm" };
        private static readonly Regex Runs = new("[a-z0-9]{4,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal static MountedSeriesInventory? Read(ConfigurationValue? expanded, IConfiguration configuration,
            CancellationToken cancellation, InventoryLimits? limits = null) =>
            Probe(expanded, configuration, cancellation, limits).Inventory;

        /// <summary>The inventory with why there is none, where there is none.</summary>
        internal static (MountedSeriesInventory? Inventory, string Provenance) Probe(ConfigurationValue? expanded,
            IConfiguration configuration, CancellationToken cancellation, InventoryLimits? limits = null)
        {
            var (inventory, provenance, _) = Inspect(expanded, configuration, cancellation, limits);
            return (inventory, provenance);
        }

        /// <summary>
        /// The inventory, its provenance, and a stable reason (<see cref="FilesystemReasons"/>)
        /// for diagnostics. The provenance is what decisions read and is unchanged by the
        /// reason: the reason only says more precisely why there is no inventory.
        /// </summary>
        internal static (MountedSeriesInventory? Inventory, string Provenance, string Reason) Inspect(ConfigurationValue? expanded,
            IConfiguration configuration, CancellationToken cancellation, InventoryLimits? limits = null)
        {
            if (expanded is null || !expanded.Mapping.TryGetValue("exists_series", out var options))
                return (null, FilesystemProvenance.NotApplicable, FilesystemReasons.NotConfigured);
            var timer = Stopwatch.StartNew();
            var result = InspectCore(options, configuration, cancellation, limits, timer);
            Observability.OperationalTelemetry.InventoryDuration.Record(timer.Elapsed.TotalSeconds,
                Observability.OperationalTelemetry.Tag("flexget.filesystem.reason", result.Reason));
            Observability.OperationalTelemetry.Inventories.Add(1, Observability.OperationalTelemetry.Tag("flexget.filesystem.reason", result.Reason));
            return result;
        }

        private static (MountedSeriesInventory? Inventory, string Provenance, string Reason) InspectCore(ConfigurationValue options,
            IConfiguration configuration, CancellationToken cancellation, InventoryLimits? limits, Stopwatch timer)
        {
            var why = FilesystemProvenance.Unavailable;
            var because = FilesystemReasons.Unknown;
            (MountedSeriesInventory?, string, string) None(string provenance, string reason) => (null, provenance, reason);
            InvalidDataException Stopped(string provenance, string reason)
            {
                why = provenance;
                because = reason;
                return new InvalidDataException();
            }
            var names = new List<string>();
            var mediaFiles = new HashSet<string>(StringComparer.Ordinal);
            int count = 0, nameBytes = 0;
            void Check()
            {
                cancellation.ThrowIfCancellationRequested();
                if (timer.Elapsed > (limits?.EffectiveTimeout ?? TimeSpan.FromSeconds(3)))
                    throw Stopped(FilesystemProvenance.ResourceLimit, FilesystemReasons.InventoryTimeout);
            }
            string? Exceeded(InventoryLimits effective, FileSystemInfo child) =>
                ++count > effective.MaximumEntries ? FilesystemReasons.EntryLimit
                : (nameBytes += Encoding.UTF8.GetByteCount(child.Name)) > effective.MaximumNameBytes || child.Name.Length > effective.MaximumNameLength
                    ? FilesystemReasons.NameSizeLimit : null;
            try
            {
                var paths = options;
                string policy = "any";
                bool recursive = false;
                if (options.Kind == ConfigurationValueKind.Mapping)
                {
                    if (!options.Mapping.TryGetValue("path", out paths)) return None(FilesystemProvenance.Unavailable, FilesystemReasons.UnsupportedConfiguration);
                    if (options.Mapping.TryGetValue("recursive", out var recursiveOption)) recursive = recursiveOption.BooleanValue == true;
                    if (options.Mapping.TryGetValue("allow_different_qualities", out var quality))
                        policy = quality.StringValue == "better" ? "better" : quality.BooleanValue == true ? "different" : "any";
                }
                var roots = paths.Kind == ConfigurationValueKind.String ? new[] { paths.StringValue! } : paths.Items.Select(p => p.StringValue!).ToArray();
                var json = configuration["FLEXGET_SERIES_MOUNTS"];
                if (json is null) return None(FilesystemProvenance.MissingMount, FilesystemReasons.MappingMissing);
                if (roots.Length is 0 or > 16) return None(FilesystemProvenance.Unavailable, FilesystemReasons.UnsupportedConfiguration);
                if (json.Length > 16384) return None(FilesystemProvenance.Unavailable, FilesystemReasons.MappingInvalid);
                because = FilesystemReasons.MappingInvalid;
                var mappings = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                because = FilesystemReasons.Unknown;
                if (mappings is null || mappings.Count > 16) return None(FilesystemProvenance.Unavailable, FilesystemReasons.MappingInvalid);
                var effective = limits ?? (recursive ? InventoryLimits.Recursive : InventoryLimits.Default);
                // Bounded traversal beneath one authorized mount. Symlinks and junctions are never followed.
                void Collect(DirectoryInfo directory, string root, int depth)
                {
                    foreach (var child in directory.EnumerateFileSystemInfos())
                    {
                        Check();
                        if (Exceeded(effective, child) is { } limit) throw Stopped(FilesystemProvenance.ResourceLimit, limit);
                        if ((child.Attributes & FileAttributes.ReparsePoint) != 0) throw Stopped(FilesystemProvenance.Unreadable, FilesystemReasons.UnsupportedLink);
                        bool isDirectory = (child.Attributes & FileAttributes.Directory) != 0;
                        if (isDirectory || Video.Contains(child.Extension)) names.Add(child.Name);
                        if (!isDirectory && Video.Contains(child.Extension)) mediaFiles.Add(child.Name);
                        if (isDirectory && depth < effective.MaximumDepth && child is DirectoryInfo subdirectory)
                        {
                            // The traversal never leaves the authorized mount.
                            if (!Inside(subdirectory.FullName, root)) throw Stopped(FilesystemProvenance.Unreadable, FilesystemReasons.UnsupportedLink);
                            Collect(subdirectory, root, depth + 1);
                        }
                    }
                }
                foreach (var root in roots.Distinct(StringComparer.Ordinal))
                {
                    Check();
                    // Exact mappings only. Rendering, traversal and implicit path rewriting are unsupported.
                    if (root is null || root.Contains("{{") || root.Contains("{%")) return None(FilesystemProvenance.Unavailable, FilesystemReasons.UnsupportedConfiguration);
                    if (!mappings.TryGetValue(root, out var mount)) return None(FilesystemProvenance.MissingMount, FilesystemReasons.MappingMissing);
                    if (!Path.IsPathFullyQualified(mount)) return None(FilesystemProvenance.MissingMount, FilesystemReasons.MappingInvalid);
                    var directory = new DirectoryInfo(mount);
                    // A mount that is not there reads as every attribute set, a link among them.
                    if (!directory.Exists) return None(FilesystemProvenance.MissingMount, FilesystemReasons.DirectoryMissing);
                    for (var ancestor = directory; ancestor is not null; ancestor = ancestor.Parent)
                        if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0) return None(FilesystemProvenance.Unreadable, FilesystemReasons.UnsupportedLink);
                    if (recursive) Collect(directory, mount, 1);
                    else
                        foreach (var child in directory.EnumerateFileSystemInfos())
                        {
                            Check();
                            if (Exceeded(effective, child) is { } limit) return None(FilesystemProvenance.ResourceLimit, limit);
                            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) return None(FilesystemProvenance.Unreadable, FilesystemReasons.UnsupportedLink);
                            if ((child.Attributes & FileAttributes.Directory) != 0 || Video.Contains(child.Extension)) names.Add(child.Name);
                            if ((child.Attributes & FileAttributes.Directory) == 0 && Video.Contains(child.Extension)) mediaFiles.Add(child.Name);
                        }
                }
                names.Sort(StringComparer.Ordinal);
                return (new(names.ToArray(), policy, SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { names, policy })))) { MediaFiles = mediaFiles },
                    names.Count == 0 ? FilesystemProvenance.VerifiedEmpty : FilesystemProvenance.VerifiedInventory, FilesystemReasons.Available);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException or NotSupportedException)
            {
                return e switch
                {
                    UnauthorizedAccessException => None(FilesystemProvenance.Unreadable, FilesystemReasons.AccessDenied),
                    DirectoryNotFoundException => None(FilesystemProvenance.Unreadable, FilesystemReasons.DirectoryMissing),
                    IOException => None(FilesystemProvenance.Unreadable, FilesystemReasons.IoError),
                    JsonException => None(why, FilesystemReasons.MappingInvalid),
                    _ => None(why, because)
                };
            }
        }

        private static bool Inside(string path, string root)
        {
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        internal bool? Rejects(SeriesIdentity candidate, DateOnly referenceDate, CancellationToken cancellation)
        {
            var records = new List<ExistingSeriesRecord>();
            string discriminator = Discriminator(candidate.Name);
            foreach (var name in Names)
            {
                cancellation.ThrowIfCancellationRequested();
                // The parser needs the configured series name literally; skip names that cannot contain it.
                if (discriminator.Length > 0 && !name.Contains(discriminator, StringComparison.OrdinalIgnoreCase)) continue;
                // Upstream parses disk names with the canonical name and default parser options.
                var parsed = OfflineSeriesParser.Parse(name, candidate.Name, new(ReferenceDate: referenceDate), cancellation: cancellation);
                if (parsed.Status is not (SeriesParseStatus.Success or SeriesParseStatus.NoMatch))
                {
                    // Recorded only; the unknown answer below is what the decision reads, as before.
                    Observability.OperationalTelemetry.Inventories.Add(1, Observability.OperationalTelemetry.Tag("flexget.filesystem.reason",
                        parsed.Status == SeriesParseStatus.OperationLimit ? FilesystemReasons.ParseTimeout : FilesystemReasons.ParseFailure));
                    return null;
                }
                if (parsed.Value is { } identity)
                {
                    if (candidate.IdType == "sequence" && identity.IdType != "sequence") return null;
                    records.Add(new("F" + (records.Count + 1), "series", identity));
                }
                // A name with no digit but those of the series has no number, as Python reads it: the folder
                // of the series itself, or of another that shares a word. Any other may be one it misreads.
                else if (candidate.IdType == "sequence" &&
                    name.Replace(candidate.Name, "", StringComparison.OrdinalIgnoreCase).Any(char.IsDigit)) return null;
            }
            var rules = StateRuleCompiler.Compile(JsonSerializer.Serialize(new { profile = "synthetic-state-v1", task = "T1", early_order = "seen-first", exists_policy = Policy })).Rules!;
            var state = new SyntheticState("mounted-inventory", true, existing: records);
            var result = SyntheticStateEvaluator.Evaluate(StatePlugin.ExistsSeries, rules, state,
                [new StateEntry("candidate", new Dictionary<string, StateAtom> { ["title"] = StateAtom.From("candidate"), ["url"] = StateAtom.From("fixture"), ["original_url"] = StateAtom.From("fixture") }, EntryState.Accepted, seriesKey: "series", parsed: candidate)],
                DateTimeOffset.UnixEpoch, new(MaxRecords: 4096), cancellation);
            cancellation.ThrowIfCancellationRequested();
            return result.Status == StateStatus.Completed ? result.Decisions.Single().After == EntryState.Rejected : null;
        }

        /// <summary>Longest distinctive run of the series name; empty when it cannot narrow safely.</summary>
        private static string Discriminator(string name)
        {
            string longest = "";
            foreach (Match run in Runs.Matches(name.ToLowerInvariant()))
                if (run.Length > longest.Length) longest = run.Value;
            return longest;
        }
    }
}
