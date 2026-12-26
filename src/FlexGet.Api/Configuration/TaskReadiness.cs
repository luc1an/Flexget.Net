using System.Net;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using FlexGet.Notifications;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Configuration
{
    /// <summary>One safe readiness condition. Never carries credentials, URLs, paths or exception text.</summary>
    public sealed record ReadinessDiagnostic(string Code, string Severity, string Impact, string Explanation,
        string? Context = null, string? Action = null, bool RequiresConnectivity = false);

    /// <summary>Readiness of one operation for one task.</summary>
    public sealed record TaskReadinessState(string State, ReadinessDiagnostic[] Diagnostics);

    public sealed record TaskReadiness(string Name, TaskReadinessState Simulation, TaskReadinessState Execution)
    {
        /// <summary>What the states do not say. Scheduled runs gate on the states alone.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ReadinessAssessment? Assessment { get; init; }
    }

    /// <summary>
    /// What a static look establishes, kept apart. <see cref="Overall"/> is never "ready":
    /// no static assessment says that a feed will evaluate or a submission succeed.
    /// </summary>
    /// <param name="Overall">blocked, limited or runtime-validation-required.</param>
    /// <param name="Configuration">supported or unsupported.</param>
    /// <param name="Dependencies">configured or missing; nothing is contacted.</param>
    /// <param name="Execution">enabled or disabled.</param>
    /// <param name="History">available, partial, unavailable, not-required or not-assessed.</param>
    /// <param name="Limitations">What this runtime does not do for this task.</param>
    public sealed record ReadinessAssessment(string Overall, string Configuration, string Dependencies, string Execution,
        string History, string[] Limitations, ReadinessSeries? Series = null);

    /// <summary>Counts only; no series is named.</summary>
    public sealed record ReadinessSeries(int Configured, int Usable, int New, int Withheld,
        IReadOnlyDictionary<string, int> Reasons, bool RepeatedDownloads);

    public sealed record ServerReadiness(string State, ReadinessDiagnostic[] Diagnostics);

    public sealed record ReadinessReport(TaskReadiness[] Tasks, ServerReadiness Server);

    /// <summary>
    /// Static, offline readiness diagnostics. It never contacts a daemon, never fetches a feed
    /// and never scans media; external reachability is reported as requiring live verification.
    /// </summary>
    internal sealed class TaskReadinessEvaluator(ImportedSources? sources,
        IConfiguration configuration, Trackers.PrivateTrackerStore? trackers,
        IExecutionHistoryStore? historyStore = null, RssSimulations? simulations = null)
    {
        private const int MaximumTasks = 50;
        private const int MaximumFeeds = 8;

        private static readonly Dictionary<string, (string Explanation, string Action)> Transmission = new()
        {
            ["transmission-not-configured"] = ("The Transmission RPC endpoint is not configured on the server.", "Set the Transmission RPC endpoint in the server configuration."),
            ["transmission-task-not-configured"] = ("The task does not define Transmission options.", "Add Transmission options to the task or its template."),
            ["transmission-task-disabled"] = ("The task disables Transmission submission.", "Enable the Transmission options in the task."),
            ["transmission-options-unsupported"] = ("The task uses Transmission options that are not supported yet.", "Reduce the Transmission options to the supported subset."),
            ["transmission-connection-invalid"] = ("The configured Transmission connection is invalid.", "Check the configured Transmission endpoint."),
            ["transmission-origin-not-approved"] = ("The task connects to a different Transmission origin than the server approves.", "Use the approved Transmission origin in the task options."),
            ["transmission-directory-unsupported"] = ("The task uses a download directory that this runtime does not support.", "Use an absolute download directory, optionally with the {{series_name}} and {{series_season}} placeholders."),
            ["transmission-labels-unsupported"] = ("The task uses label values that are not supported.", "Use simple label values without templates."),
            ["transmission-timeout-invalid"] = ("The configured Transmission timeout is invalid.", "Set a timeout between 1 and 120 seconds."),
            ["transmission-credentials-invalid"] = ("The configured Transmission credentials are invalid.", "Check the configured username and password.")
        };

        /// <param name="assess">Also report offline historical evidence under the recorded authority.</param>
        public ReadinessReport Evaluate(CancellationToken cancellation, string? configurationPath = null, bool assess = false, string? owner = null)
        {
            var server = new List<ReadinessDiagnostic>();
            string yaml;
            IReadOnlyList<ConfiguredTask> tasks;
            try
            {
                using var lease = configurationPath is null ? sources?.Acquire() : null;
                var path = configurationPath ?? lease?.ConfigurationPath ?? configuration["FLEXGET_CONFIG_PATH"];
                if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException();
                if (new FileInfo(path).Length > TaskYamlMetadata.MaximumBytes) throw new InvalidDataException();
                yaml = File.ReadAllText(path);
                tasks = ConfiguredTaskReader.ReadSnapshot(yaml);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                server.Add(new("configuration-unavailable", "error", "unavailable",
                    "The task configuration could not be read.", null, "Check the configured YAML file on the server."));
                return new([], new ServerReadiness("unavailable", server.ToArray()));
            }

            if (tasks.Count > MaximumTasks)
                server.Add(new("task-list-truncated", "warning", "none",
                    "Only the first 50 configured tasks are evaluated.", null, null));
            if (trackers is not null && !trackers.SecretsReadable())
                server.Add(new("private-tracker-credentials-unavailable", "error", "unavailable",
                    "A stored private tracker passkey cannot be decrypted.", "private trackers",
                    "Replace the stored passkey in Settings."));

            var nativeAssessment = assess && owner is not null ? simulations?.NativeHistoryAssessment(owner, cancellation) : null;
            var results = new List<TaskReadiness>();
            foreach (var (task, index) in tasks.Take(MaximumTasks).Select((t, i) => (t, i)))
            {
                cancellation.ThrowIfCancellationRequested();
                var simulation = new List<ReadinessDiagnostic>();
                var execution = new List<ReadinessDiagnostic>();
                ConfigurationValue? expanded = null;
                try { expanded = ConfiguredTaskReader.Expand(yaml, "T" + (index + 1), cancellation); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException)
                {
                    simulation.Add(new("template-expansion-failed", "error", "blocked",
                        "The task configuration could not be expanded with its templates.", task.Name,
                        "Fix the template reference or the task options in the configuration."));
                }

                if (expanded is not null)
                {
                    CheckPlugins(expanded, simulation);
                    CheckFeed(expanded, simulation);
                    CheckFilesystem(expanded, simulation);
                    CheckQualityUpgrades(expanded, simulation);
                    CheckExecution(expanded, execution);
                }

                var simulationState = State(simulation);
                // A task that cannot be simulated cannot produce a final submission decision either.
                execution.InsertRange(0, simulation.Where(d => d.Impact is "blocked" or "unavailable"));
                results.Add(new(task.Name, simulationState, State(execution))
                { Assessment = assess ? Assess(expanded, simulationState, execution, cancellation, nativeAssessment) : null });
            }

            return new(results.ToArray(), new ServerReadiness(State(server).State, server.ToArray()));
        }

        private static readonly string[] ConfigurationCodes = ["template-expansion-failed", "unsupported-plugin", "crossmatch-options-unsupported",
            "exists-series-options-unsupported", "transmission-options-unsupported", "transmission-directory-unsupported",
            "transmission-labels-unsupported", "transmission-task-not-configured", "transmission-task-disabled", "rss-source-invalid"];

        private ReadinessAssessment Assess(ConfigurationValue? expanded, TaskReadinessState simulation,
            List<ReadinessDiagnostic> execution, CancellationToken cancellation, Func<ConfigurationValue, (string, ReadinessSeries?)>? nativeAssessment)
        {
            var all = simulation.Diagnostics.Concat(execution).Where(d => d.Impact is "blocked" or "unavailable").ToArray();
            var supported = expanded is not null && !all.Any(d => ConfigurationCodes.Contains(d.Code));
            var limitations = new List<string>();
            string history = "not-required"; ReadinessSeries? series = null;
            if (expanded is not null)
            {
                limitations.Add("feed-entry-and-size-bounds");
                if (expanded.Mapping.ContainsKey("series")) limitations.Add("specials-multi-episode-and-date-releases-not-downloaded");
                if (expanded.Mapping.ContainsKey("content_filter")) limitations.Add("torrent-contents-checked-only-during-execution");
                if (RssSimulations.Authority(historyStore) != ExecutionHistoryStore.LegacyAuthority || expanded.Mapping.ContainsKey("series") || expanded.Mapping.ContainsKey("seen") || expanded.Mapping.ContainsKey("seen_movies") || expanded.Mapping.ContainsKey("retry_failed"))
                    (history, series) = History(expanded, cancellation, nativeAssessment);
            }
            if (history == "not-assessed" && RssSimulations.Authority(historyStore) == ExecutionHistoryStore.NativeAuthority) limitations.Add("native-history-requires-entry-or-baseline-validation");
            if (series is { Withheld: > 0 }) limitations.Add("series-with-unusable-history-are-withheld");
            var beginOnly = series?.Reasons.ContainsKey(AcquisitionIdentity.BeginOnlyUnverified) == true;
            if (beginOnly) limitations.Add(AcquisitionIdentity.BeginOnlyUnverified);
            var guarded = series is { RepeatedDownloads: true } && !RepeatedDownloadExecution.Enabled(configuration);
            if (guarded) limitations.Add("repeated-download-history-may-withhold-every-submission");
            var overall = !supported || all.Length > 0 || history == "unavailable" ? "blocked"
                : beginOnly || guarded || history is "partial" or "not-assessed" ? "limited" : "runtime-validation-required";
            return new(overall, supported ? "supported" : "unsupported",
                all.Any(d => !ConfigurationCodes.Contains(d.Code) && d.Code != "execution-disabled") ? "missing" : "configured",
                TransmissionSettings.Enabled(configuration) ? "enabled" : "disabled", history, [.. limitations], series);
        }

        /// <summary>The library evidence of a task, from a private copy. Nothing is written.</summary>
        private (string, ReadinessSeries?) History(ConfigurationValue expanded, CancellationToken cancellation, Func<ConfigurationValue, (string, ReadinessSeries?)>? nativeAssessment)
        {
            var authority = RssSimulations.Authority(historyStore);
            if (authority != ExecutionHistoryStore.LegacyAuthority)
                return authority == ExecutionHistoryStore.NativeAuthority && nativeAssessment is not null
                    ? nativeAssessment(expanded) : ("unavailable", null);
            if (sources is null) return ("not-assessed", null);
            try
            {
                using var lease = sources.Acquire();
                if (lease.DatabasePath is null) return ("unavailable", null);
                var blockers = new List<string>();
                using var copy = LegacyDatabaseSnapshot.Capture(lease.DatabasePath, blockers, cancellation);
                if (copy is null) return ("unavailable", null);
                var clock = DateTimeOffset.UtcNow; clock = new(clock.Ticks - clock.Ticks % 10, TimeSpan.Zero);
                var request = new DecisionPreviewRequest("T1", new(feed: Array.Empty<byte>()), null, clock, "seen-first", preferBestSeriesRelease: true);
                var plan = ConfigurationAdapter.Build(expanded, request, cancellation);
                using var db = FlexGet.Persistence.ReadOnlyDatabase.Open(copy.Path);
                using var transaction = db.BeginTransaction(deferred: true);
                var identities = LegacySeriesIdentities.Read(db, transaction, [.. plan.Pipeline.SeriesRules
                    .SelectMany(rule => (rule.Options.AlternateNames ?? []).Prepend(rule.Name)).Distinct(StringComparer.Ordinal)]).ForRules(plan.Pipeline.SeriesRules);
                if (identities.Rows.Count > 0)
                    plan = ConfigurationAdapter.Build(expanded, new DecisionPreviewRequest("T1", request.Input, null, clock, "seen-first", preferBestSeriesRelease: true)
                    {
                        SeriesIdentities = identities.Rows.ToDictionary(pair => pair.Key,
                            pair => new LegacySeriesIdentity(pair.Value.SeriesId, pair.Value.CanonicalName, pair.Value.Identification), StringComparer.Ordinal)
                    }, cancellation);
                var evidence = LegacyHistory.Assess(db, transaction, plan, identities, DateOnly.FromDateTime(clock.UtcDateTime), cancellation);
                if (evidence.SharedIssues.Length > 0 || blockers.Count > 0) return ("unavailable", null);
                if (plan.Pipeline.SeriesRules.Count == 0) return ("available", null);
                var reasons = evidence.Series.SelectMany(s => s.Issues.Distinct()).GroupBy(code => code, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                // Their history is usable, and is no permission to acquire before native authority.
                if (evidence.Series.Count(s => s.BeginOnly) is > 0 and var beginOnly) reasons[AcquisitionIdentity.BeginOnlyUnverified] = beginOnly;
                var withheld = evidence.Series.Count(s => s.Issues.Length > 0);
                var added = evidence.Series.Count(s => s.Unlisted);
                var summary = new ReadinessSeries(evidence.Series.Count, evidence.Series.Count - withheld - added, added, withheld, reasons, evidence.Repeated);
                return (withheld == 0 ? "available" : "partial", summary);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or
                ArgumentException or Microsoft.Data.Sqlite.SqliteException or SimulationProblem)
            { return ("unavailable", null); }
        }

        private static void CheckPlugins(ConfigurationValue expanded, List<ReadinessDiagnostic> diagnostics)
        {
            foreach (string plugin in expanded.Mapping.Keys.Where(key => !key.StartsWith('_')).Order(StringComparer.Ordinal))
            {
                if (plugin == "template") continue;
                if (!ConfigurationAdapter.SupportedPlugins.Contains(plugin))
                    diagnostics.Add(new("unsupported-plugin", "error", "blocked",
                        "The task uses a plugin that this runtime does not support.", plugin,
                        "Remove the plugin or replace it with a supported configuration."));
            }
            // Only series and crossmatch accept an entry. A task with neither accepts nothing: every
            // candidate stays undecided ("no-accepting-rule"), as the scheduled movie runs of
            // production maintenance M2 showed. It is said here, before any run.
            if (!expanded.Mapping.ContainsKey("series") && !expanded.Mapping.ContainsKey("crossmatch"))
                diagnostics.Add(new("acceptance-rule-missing", "warning", "none",
                    "No rule of this task can accept an entry: it has neither series nor crossmatch, so every candidate stays undecided and nothing is submitted.",
                    "crossmatch", "For movies, add crossmatch with an imdb_watchlist source; for series, add series."));
            // A supported plugin name with options outside the supported subset is not a supported
            // task: the adapter drops such a crossmatch, so no movie could ever be accepted and every
            // candidate would stay undecided (production maintenance M2). The adapter's own validation
            // decides; an empty watchlist snapshot only satisfies its snapshot precondition and is
            // never used for a decision here.
            if (expanded.Mapping.ContainsKey("crossmatch"))
            {
                var probe = ConfigurationAdapter.Build(expanded, new DecisionPreviewRequest("T1", new(feed: Array.Empty<byte>()), null,
                    DateTimeOffset.UnixEpoch, "seen-first", preferBestSeriesRelease: true) { ImdbWatchlistIds = new HashSet<string>(StringComparer.Ordinal) },
                    CancellationToken.None);
                if (probe.Issues.Any(i => i.Plugin == "crossmatch" && i.Code == "unsupported-plugin-configuration"))
                    diagnostics.Add(new("crossmatch-options-unsupported", "error", "blocked",
                        "The crossmatch options are outside the supported subset, so no movie can be accepted. Only imdb_watchlist sources " +
                        "(a public watchlist by user_id, or a public ls list), fields [imdb_id] and exact, case-sensitive matching are supported. " +
                        "The FlexGet imdb_list source needs an IMDb login and is not supported.", "crossmatch",
                        "Use crossmatch.from with imdb_watchlist (user_id and list), fields [imdb_id] and action accept or reject."));
            }
        }

        /// <summary>
        /// Names a task whose configuration lets an episode already acquired be downloaded again in
        /// another quality (production maintenance M3): series <c>upgrade: yes</c>, or
        /// <c>exists_series.allow_different_qualities</c>. Both stay explicit configuration and keep
        /// working; without them an acquired episode is never downloaded again, except a proper of
        /// the same quality where propers are enabled.
        /// </summary>
        private static void CheckQualityUpgrades(ConfigurationValue expanded, List<ReadinessDiagnostic> diagnostics)
        {
            var plan = ConfigurationAdapter.Build(expanded, new DecisionPreviewRequest("T1", new(feed: Array.Empty<byte>()), null,
                DateTimeOffset.UnixEpoch, "seen-first", preferBestSeriesRelease: true), CancellationToken.None);
            bool upgrade = plan.Pipeline.EpisodeAcceptance?.Upgrade == true || plan.Pipeline.SeriesRules.Any(r => r.Acceptance?.Upgrade == true);
            bool different = expanded.Mapping.TryGetValue("exists_series", out var exists) && exists.Kind == ConfigurationValueKind.Mapping &&
                exists.Mapping.TryGetValue("allow_different_qualities", out var quality) &&
                (quality.StringValue == "better" || quality.BooleanValue == true);
            if (upgrade || different)
                diagnostics.Add(new("series-quality-upgrade-enabled", "warning", "none",
                    "The task lets an episode that was already acquired be downloaded again in another quality" +
                    (upgrade ? " (series upgrade)" : "") + (different ? " (exists_series allow_different_qualities)" : "") + ".",
                    upgrade ? "series" : "exists_series",
                    "Remove upgrade and allow_different_qualities to download each episode once."));
        }

        private static void CheckFeed(ConfigurationValue expanded, List<ReadinessDiagnostic> diagnostics)
        {
            if (!expanded.Mapping.TryGetValue("rss", out var feed))
            {
                diagnostics.Add(new("rss-source-missing", "warning", "none",
                    "The task does not declare an RSS source, so only captured feeds can be simulated.", "rss",
                    "Add an RSS option to fetch the configured feed."));
                return;
            }

            bool unverified = false;
            foreach (string url in Feeds(feed))
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                    uri.Port is not (80 or 443) || uri.UserInfo.Length != 0 || uri.AbsoluteUri.Length > 8192)
                {
                    diagnostics.Add(new("rss-source-invalid", "error", "blocked",
                        "The configured feed address is not a supported public HTTP(S) address.", "rss",
                        "Use a public http or https feed address without credentials."));
                    continue;
                }
                if (IPAddress.TryParse(uri.IdnHost, out var address) && !ConfiguredRssFetcher.IsPublicAddress(address))
                {
                    diagnostics.Add(new("rss-source-not-allowed", "error", "blocked",
                        "The configured feed address is a private or reserved address that the transport refuses.", "rss",
                        "Point the feed at a public address or simulate a captured feed."));
                    continue;
                }
                unverified = true;
            }
            if (unverified)
                diagnostics.Add(new("rss-source-unverified", "info", "none",
                    "Feed reachability is only verified when a simulation fetches it.", "rss", null, true));
        }

        private void CheckFilesystem(ConfigurationValue expanded, List<ReadinessDiagnostic> diagnostics)
        {
            if (!expanded.Mapping.TryGetValue("exists_series", out var filesystem)) return;
            if (!ConfigurationAdapter.ValidFilesystemOptions(filesystem))
            {
                diagnostics.Add(new("exists-series-options-unsupported", "error", "blocked",
                    "The exists_series options are not supported.", "exists_series",
                    "Use a literal path with the supported recursive and quality options."));
                return;
            }
            var mounts = Mounts();
            bool missing = false;
            foreach (string path in FilesystemPaths(filesystem))
                if (!mounts.Contains(path))
                {
                    missing = true;
                    diagnostics.Add(new("filesystem-mount-missing", "error", "unavailable",
                        "A configured series path has no read-only mount mapping, so filesystem evidence cannot be evaluated.",
                        "exists_series.path", "Map the configured path in the deployment settings and mount it read-only."));
                }
            if (!missing)
                diagnostics.Add(new("filesystem-mount-unverified", "info", "none",
                    "Media mount readability is only verified when a simulation scans it.", "exists_series", null, true));
        }

        private void CheckExecution(ConfigurationValue expanded, List<ReadinessDiagnostic> diagnostics)
        {
            if (!TransmissionSettings.Enabled(configuration))
                diagnostics.Add(new("execution-disabled", "error", "blocked",
                    "Transmission submission is disabled on this server.", "transmission",
                    "Enable Transmission submission on the server before executing this task."));
            try
            {
                var settings = TransmissionSettings.Read(configuration, expanded);
                // A syntactically valid template is not a resolved destination. The concrete
                // directory of a candidate is only known when it is planned.
                if (settings.DirectoryTemplate is not null)
                    diagnostics.Add(new("transmission-directory-template", "info", "none",
                        "The task uses a templated download directory. The concrete directory of a candidate is resolved during planning.",
                        "transmission", null));
            }
            catch (ExecutionProblem problem)
            {
                var known = Transmission.TryGetValue(problem.Message, out var detail)
                    ? detail
                    : (Explanation: "The task cannot use the configured Transmission connection.",
                       Action: "Review the Transmission options of the task.");
                diagnostics.Add(new(problem.Message, "error", "blocked", known.Explanation, "transmission", known.Action));
            }
            catch (IOException)
            {
                diagnostics.Add(new("transmission-credentials-unavailable", "error", "unavailable",
                    "The configured Transmission credentials could not be read.", "transmission",
                    "Check the credential file or environment variable on the server."));
            }
            CheckNotifications(expanded, diagnostics);
        }

        /// <summary>
        /// A notification is a secondary effect of an execution: it never blocks an execution and
        /// its delivery failure never changes the outcome of an execution. The diagnostics below
        /// are therefore never blocking. They report a notification that cannot be delivered, so
        /// an operator learns about it before a run instead of after it.
        /// </summary>
        private static void CheckNotifications(ConfigurationValue expanded, List<ReadinessDiagnostic> diagnostics)
        {
            if (!NotificationRequirements.Required(expanded)) return;
            NotificationConfiguration? configuration = NotificationRequirements.Read(expanded);
            if (configuration is null) return;
            if (configuration.Code is not null)
            {
                diagnostics.Add(new("notification-configuration-invalid", "warning", "none",
                    "The notification configuration of the task cannot be used, so no notification is delivered.",
                    "notify", "Fix the notification options of the task."));
                return;
            }
            if (configuration.AbortRequested)
                diagnostics.Add(new("notification-abort-unsupported", "warning", "none",
                    "The task requests an abort notification, which a controlled execution never fires.",
                    "notify", "Remove the abort section of the notification configuration."));
            foreach (NotificationSectionSpec section in configuration.Sections)
            {
                if (section.UsesTemplateFile)
                    diagnostics.Add(new("notification-template-file-unsupported", "warning", "none",
                        "The task requests a notification template file, which this runtime does not read.",
                        "notify", "Use an inline notification title and message."));
                if (section.Via.Any(via => !NotificationTransportFactory.IsSupported(via.Mechanism)))
                    diagnostics.Add(new("notification-mechanism-unsupported", "warning", "none",
                        "The task requests a notification mechanism that this runtime does not deliver, so that message is not delivered.",
                        "notify", "Use the email or the flexget_webhook notification mechanism."));
            }
        }

        private static IEnumerable<string> Feeds(ConfigurationValue feed)
        {
            if (feed.Kind == ConfigurationValueKind.String) return feed.StringValue is { Length: > 0 } text ? [text] : [];
            if (feed.Kind != ConfigurationValueKind.Sequence) return [];
            return feed.Items.Where(item => item.Kind == ConfigurationValueKind.String && item.StringValue is { Length: > 0 })
                .Select(item => item.StringValue!).Take(MaximumFeeds);
        }

        private static IEnumerable<string> FilesystemPaths(ConfigurationValue filesystem)
        {
            ConfigurationValue paths = filesystem.Kind == ConfigurationValueKind.Mapping && filesystem.Mapping.TryGetValue("path", out var path)
                ? path
                : filesystem;
            if (paths.Kind == ConfigurationValueKind.String) return paths.StringValue is { Length: > 0 } text ? [text] : [];
            if (paths.Kind != ConfigurationValueKind.Sequence) return [];
            return paths.Items.Where(item => item.Kind == ConfigurationValueKind.String && item.StringValue is { Length: > 0 })
                .Select(item => item.StringValue!);
        }

        private HashSet<string> Mounts()
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var json = configuration["FLEXGET_SERIES_MOUNTS"];
            if (json is null || json.Length > 16384) return result;
            try
            {
                var mappings = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (mappings is null) return result;
                foreach (string key in mappings.Keys) result.Add(key);
            }
            catch (JsonException) { }
            return result;
        }

        private static TaskReadinessState State(List<ReadinessDiagnostic> diagnostics) =>
            new(diagnostics.Any(d => d.Impact == "blocked") ? "blocked"
                : diagnostics.Any(d => d.Impact == "unavailable") ? "unavailable" : "ready",
                diagnostics.ToArray());
    }
}
