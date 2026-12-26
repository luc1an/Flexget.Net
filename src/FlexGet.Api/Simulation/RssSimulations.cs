using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.ConfigurationPreview;
using FlexGet.DecisionPreview;
using FlexGet.Persistence;
using FlexGet.Quality;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.TemplateCompiler;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Api.State;
using FlexGet.Api.Series;
using FlexGet.StatefulCompatibility;

namespace FlexGet.Api.Simulation
{
    /// <summary>Captured bytes + selected source lease + legacy read transaction + existing pure engine.</summary>
    public sealed partial class RssSimulations(ImportedSources sources, IConfiguration configuration, ILogger<RssSimulations> logger, IConfiguredRssFetcher? fetcher = null, IMovieMetadataLookup? movieLookup = null, IImdbWatchlistSource? imdbWatchlistSource = null, NativeStateStore? state = null, ISeriesParseSource? seriesParser = null, ISeriesArtworkLookup? seriesArtwork = null, TmdbSeriesArtwork? metadataProvider = null, FlexGet.Api.Execution.IExecutionHistoryStore? ledger = null)
    {
        private readonly FlexGet.Api.Execution.IExecutionEvidence? evidence = ledger as FlexGet.Api.Execution.IExecutionEvidence;
        internal const string ContentRejectionRemembered = "content-rejection-remembered";
        private readonly IImdbWatchlistSource watchlists = imdbWatchlistSource ?? new ImdbWatchlistSource(new ConfiguredRssFetcher());
        public const int MaxRequestBytes = 3 * FlexGet.Rss.RssLimits.FeedBytes;
        /// <summary>The largest report, which holds every entry of a full feed with its trace.</summary>
        public const int MaxResultBytes = 4 * 1024 * 1024;
        private readonly SemaphoreSlim running = new(1, 1);
        private readonly SeriesParseCache parses = new();
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        private readonly object historyGate = new();
        private readonly LinkedList<(string Owner, SimulationResult Result, IReadOnlyDictionary<string, (string Url, FlexGet.Api.Execution.ReleaseIdentity? Sequence)> Entries)> history = new();
        public IDisposable? TryRun() => running.Wait(0) ? new RunLease(running) : null;
        private sealed class RunLease(SemaphoreSlim semaphore) : IDisposable { public void Dispose() => semaphore.Release(); }
        public SimulationResult[] List(string owner) { lock (historyGate) return history.Where(h => h.Owner == owner).Select(h => h.Result).Reverse().ToArray(); }
        public SimulationResult? Find(string owner, string id) { lock (historyGate) return history.FirstOrDefault(h => h.Owner == owner && h.Result.SimulationId == id).Result; }
        /// <summary>
        /// The address of a simulated entry. For a release of a sequence series also the identity
        /// it was verified as; without one there is nothing a manual addition could be held to.
        /// </summary>
        internal (string Url, FlexGet.Api.Execution.ReleaseIdentity? Sequence)? FindEntry(string owner, string id, string entryId)
        {
            lock (historyGate)
            {
                var saved = history.FirstOrDefault(h => h.Owner == owner && h.Result.SimulationId == id);
                if (saved.Entries is null || !saved.Entries.TryGetValue(entryId, out var found)) return null;
                if (found.Sequence is null && saved.Result.Entries.Any(entry => entry.Id == entryId && entry.SeriesIdentification == "sequence"))
                    throw new Execution.ExecutionProblem(Execution.AcquisitionIdentity.SequenceUnverified, 409);
                return found;
            }
        }
        public SimulationResult Run(string owner, SimulationInput input, CancellationToken cancellation) => RunCore(owner, input, cancellation);
        internal SimulationResult RunForExecution(string owner, SimulationInput input, CancellationToken cancellation,
            Action<ExecutionCapture> capture, IReadOnlyDictionary<string, string[]>? contentFiles = null, bool deferContent = false, ImportedSources.Lease? sourceLease = null, bool refreshWatchlists = false, string? executionId = null) => RunCore(owner, input, cancellation, capture, contentFiles, deferContent, sourceLease, refreshWatchlists, executionId);
        private SimulationResult RunCore(string owner, SimulationInput input, CancellationToken cancellation,
            Action<ExecutionCapture>? capture = null, IReadOnlyDictionary<string, string[]>? contentFiles = null, bool deferContent = false, ImportedSources.Lease? sourceLease = null, bool refreshWatchlists = false, string? executionId = null)
        {
            var parsing = new CandidateParsing(seriesParser, parses);
            cancellation.ThrowIfCancellationRequested();
            if (input.Task is not { Length: > 0 and <= 256 } || input.RssXml is null || !input.FetchConfiguredRss && input.RssXml.Length == 0) throw new SimulationProblem(400, "task-and-captured-rss-required");
            if (input.FetchConfiguredRss && input.RssXml.Length != 0) throw new SimulationProblem(400, "choose-one-rss-input");
            // The ordering mode is resolved before any evidence is read. An unknown mode is
            // a client error and never falls back to the default silently.
            var ordering = CandidateOrdering.Resolve(input.OrderingMode);
            var bytes = Encoding.UTF8.GetBytes(input.RssXml);
            if (bytes.Length > RssLimits.FeedBytes) throw new SimulationProblem(413, "captured-rss-size-limit");
            if (Uri.TryCreate(input.RssXml.Trim(), UriKind.Absolute, out var suppliedUrl) && suppliedUrl.Scheme is "http" or "https")
                throw new SimulationProblem(400, "captured-rss-url-not-xml");
            var clock = (input.SimulationTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
            clock = new(clock.Ticks - clock.Ticks % 10, TimeSpan.Zero);
            if (clock.Year is < 2000 or > 2100) throw new SimulationProblem(400, "simulation-time-out-of-range");
            using var ownLease = sourceLease is null ? sources.Acquire() : null;
            var lease = sourceLease ?? ownLease!;
            logger.LogInformation("RSS source snapshot acquired (effects disabled)");
            if (lease.ConfigurationPath is null) throw new SimulationProblem(503, "source-pair-not-configured");
            // The installation's recorded authority decides which history is read (S1D); nothing
            // configured does. Native: the native store alone, whatever library is still configured.
            // Legacy: the Python library, which fails closed when it cannot be read and never falls
            // back to native history. An activation in progress or interrupted suspends both.
            var recordedAuthority = (ledger as FlexGet.Api.Execution.ExecutionHistoryStore)?.InstallationAuthority();
            var executionAuthority = recordedAuthority?.Authority ?? FlexGet.Api.Execution.ExecutionHistoryStore.LegacyAuthority;
            if (executionAuthority == FlexGet.Api.Execution.ExecutionHistoryStore.ActivatingAuthority)
                throw new SimulationProblem(503, "execution-authority-suspended");
            bool native = executionAuthority == FlexGet.Api.Execution.ExecutionHistoryStore.NativeAuthority;
            // S1D.1: only the account whose history was imported executes natively; another account's
            // missing history is not a fresh one.
            if (native && recordedAuthority!.Owner != owner) throw new SimulationProblem(403, "native-execution-owner-restricted");
            if (string.IsNullOrWhiteSpace(lease.DatabasePath) && !native || native && (state is null || ledger is not FlexGet.Api.Execution.IReleaseLedger))
                throw new SimulationProblem(503, "source-pair-not-configured");
            var yamlBytes = BoundedFile(lease.ConfigurationPath, 1048576);
            string yaml;
            try { yaml = new UTF8Encoding(false, true).GetString(yamlBytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { throw new SimulationProblem(422, "invalid-active-configuration"); }
            var tasks = ConfiguredTaskReader.ReadSnapshot(yaml);
            int index = tasks.ToList().FindIndex(t => t.Name == input.Task);
            if (index < 0) throw new SimulationProblem(404, "configured-task-not-found");
            string taskId = "T" + (index + 1);
            var request = new DecisionPreviewRequest(taskId, new(feed: bytes), null, clock, "seen-first", preferBestSeriesRelease: true) { IsolateMalformedItems = true };
            var selection = TaskPreviewReader.Select(yaml, taskId, cancellation);
            var blockers = new List<string>();
            using var legacy = native ? null : LegacyDatabaseSnapshot.Capture(lease.DatabasePath!, blockers, cancellation);
            PreviewPlan? plan = selection.Expansion.Configuration is { } config ? ConfigurationAdapter.Build(config, request, cancellation) : null;
            // The identification of a series whose configuration only says "auto" is decided by the
            // imported library, so the verified identities are resolved before the final plan.
            var (identities, identityHash) = native && plan is not null
                ? (NativeIdentities(owner, plan, cancellation), Array.Empty<byte>())
                : legacy is not null && plan is not null && plan.Pipeline.SeriesRules.Count > 0
                ? ReadSeriesIdentities(legacy.Path, plan.Pipeline.SeriesRules.SelectMany(rule => (rule.Options.AlternateNames ?? []).Prepend(rule.Name)).Distinct(StringComparer.Ordinal).ToArray(), blockers, cancellation)
                : (LegacySeriesIdentities.Resolution.Empty, []);
            if (!native && plan is not null) identities = identities.ForRules(plan.Pipeline.SeriesRules);
            IReadOnlyDictionary<string, LegacySeriesIdentity>? resolvedIdentities = null;
            if (identities.Rows.Count > 0)
            {
                resolvedIdentities = identities.Rows.ToDictionary(pair => pair.Key,
                    pair => new LegacySeriesIdentity(pair.Value.SeriesId, pair.Value.CanonicalName, pair.Value.Identification), StringComparer.Ordinal);
                request = new DecisionPreviewRequest(taskId, new(feed: bytes), null, clock, "seen-first", preferBestSeriesRelease: true) { IsolateMalformedItems = true, SeriesIdentities = resolvedIdentities };
                if (selection.Expansion.Configuration is { } expanded) plan = ConfigurationAdapter.Build(expanded, request, cancellation);
            }
            if (selection.Expansion.Status != CompilationStatus.Success) blockers.Add("template-expansion-" + selection.Expansion.Diagnostic);
            bool rssSupported = plan is not null && !plan.Issues.Any(i => i.Plugin == "rss");
            if (input.FetchConfiguredRss)
            {
                if (!rssSupported || selection.Expansion.Status != CompilationStatus.Success || selection.Expansion.Configuration is not { } expanded || !expanded.Mapping.TryGetValue("rss", out var rss))
                    throw new SimulationProblem(422, "configured-rss-unavailable");
                string? url = rss.Kind == ConfigurationValueKind.String ? rss.StringValue : rss.Mapping.GetValueOrDefault("url")?.StringValue;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new SimulationProblem(422, "configured-rss-unavailable");
                string? Secret(string name) => rss.Kind == ConfigurationValueKind.Mapping ? rss.Mapping.GetValueOrDefault(name)?.StringValue : null;
                bytes = (fetcher ?? new ConfiguredRssFetcher()).Fetch(uri, Secret("username"), Secret("password"), cancellation);
                if (bytes.Length > RssLimits.FeedBytes) throw new SimulationProblem(413, "configured-rss-size-limit");
            }
            if (!rssSupported) blockers.Add("rss-configuration-unsupported");
            // Unsupported RSS options can still produce a structural inventory, never a decision.
            var parsed = OfflineRssParser.Parse(bytes, rssSupported ? plan!.Rss : new(), RssLimits.Feed, cancellation);
            var diagnostics = parsed.Diagnostics.Take(16).Select(d => new SimulationDiagnostic(d.Code.ToString(), d.Item)).ToArray();
            if (parsed.Status == RssStatus.Cancelled) throw new OperationCanceledException(cancellation);
            if (parsed.Status == RssStatus.LimitExceeded) throw new SimulationProblem(413, "captured-rss-resource-limit", diagnostics);
            if (parsed.Status != RssStatus.Success) throw new SimulationProblem(400,
                parsed.Status == RssStatus.Unsupported ? "captured-rss-unsupported" : "captured-rss-malformed", diagnostics);
            var movies = plan?.StateRules.Movies == true || plan?.Watchlists is not null || selection.Expansion.Configuration?.Mapping.GetValueOrDefault("imdb_lookup")?.BooleanValue == true
                ? MovieMetadata.Enrich(parsed.Entries, movieLookup ?? new TmdbMovieLookup(configuration), DateOnly.FromDateTime(clock.UtcDateTime), cancellation,
                    lookupEnabled: selection.Expansion.Configuration?.Mapping.GetValueOrDefault("imdb_lookup")?.BooleanValue != false)
                : null;
            if (movies is not null) parsed = parsed with { Entries = movies.Entries };
            // The adapter plan is rebuilt with the evidence that was just acquired, so the adapter
            // and the engine report the same capabilities and issues for this task. The lookup is
            // not repeated and no second metadata acquisition stage is introduced.
            if (movies is not null && selection.Expansion.Configuration is { } enriched)
                plan = ConfigurationAdapter.Build(enriched, new DecisionPreviewRequest(taskId, new(feed: bytes), null, clock, "seen-first", preferBestSeriesRelease: true)
                { IsolateMalformedItems = true, SeriesIdentities = resolvedIdentities, MovieIds = movies.Ids, MovieIdentityConflicts = MovieConflicts() }, cancellation);
            ImdbWatchlistSnapshot? watchlist = null;
            if (plan?.Watchlists is { } watchlistConfigurations)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var combined = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var watchlistConfiguration in watchlistConfigurations)
                    {
                        combined.UnionWith(watchlists.Read(watchlistConfiguration, deadline.Token, refreshWatchlists).Ids);
                        if (combined.Count > 5000) throw new SimulationProblem(422, "imdb-watchlist-size-limit");
                    }
                    watchlist = new(combined);
                }
                catch (SimulationProblem e) { blockers.Add(e.Message); }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { blockers.Add("imdb-watchlist-timeout"); }
            }
            var usable = parsed.Entries.Where(entry => entry.Defect is null).ToArray();
            var (snapshot, databaseHash) = legacy is not null ? ReadHistorySnapshot(legacy.Path, plan, usable,
                input.Task, taskId, clock, blockers, owner, cancellation, identities, identityHash, parsing)
                : native ? (ReadNativeHistory(plan, usable, input.Task, owner, identities, parsing, clock, blockers, cancellation, lease, executionId), Array.Empty<byte>())
                : ((HistorySnapshot?)null, Array.Empty<byte>());
            legacy?.VerifyCurrent(blockers, cancellation);
            // What this application itself did. Neither is part of the fingerprint: both change
            // during an execution, and each evaluation reads them again.
            var taskConfiguration = selection.Expansion.Configuration;
            IReadOnlyList<FlexGet.Api.Execution.ConfirmedHandoff> handoffs = [];
            IReadOnlyList<(string Series, string Episode)> manualEpisodes = [];
            if (snapshot is not null && evidence is not null && taskConfiguration is not null && snapshot.State is { } imported)
                snapshot = snapshot with
                {
                    State = LedgerEvidence.WithHandoffs(imported,
                        // A native history already holds every confirmed handoff (S1B): each
                        // acquisition counts once. Only the manual episode protection is added.
                        (handoffs = LedgerEvidence.Handoffs(evidence, configuration, taskConfiguration, owner)) is var confirmed && native ? [] : confirmed, identities, executionId,
                        manualEpisodes = ledger is null ? [] : [.. LedgerEvidence.ManualEpisodes(ledger.ReplayReceipts(owner)).Concat(!native ? []
                            // Native (S1B): the ledger's manual intents keep protecting an episode after
                            // its receipt is deleted, until a submission is known not to have happened.
                            : ((FlexGet.Api.Execution.IReleaseLedger)ledger).SubmissionIntents(owner)
                                .Where(i => i is { Kind: "manual", Episode: not null } && i.State != FlexGet.Api.Execution.IntentOutcome.NotSubmittedState)
                                .SelectMany(i => new[] { i.ConfiguredSeries, i.CanonicalSeries }.OfType<string>().Select(name => (name, i.Episode!)))).Distinct()])
                };
            // Computed with or without a content filter: any change of the task forgets.
            string? taskDigest = evidence is not null && taskConfiguration is not null
                ? LedgerEvidence.ConfigurationDigest(taskConfiguration) : null;
            var releaseKeys = new Dictionary<string, string>(StringComparer.Ordinal);
            var remembered = new HashSet<string>(StringComparer.Ordinal);
            if (taskDigest is not null && plan?.Pipeline.Content is not null)
            {
                var rejections = evidence!.ContentRejections(owner, input.Task, taskDigest);
                for (int i = 0; i < parsed.Entries.Count; i++)
                {
                    if (parsed.Entries[i].Defect is not null) continue;
                    var releaseKey = releaseKeys["E" + (i + 1)] = LedgerEvidence.ReleaseKey(evidence, parsed.Entries[i]);
                    if (rejections.Contains(releaseKey)) remembered.Add("E" + (i + 1));
                }
            }
            var contentRejected = new HashSet<string>(StringComparer.Ordinal);
            var downloadedEvidence = new Dictionary<string, IReadOnlyList<(string Quality, int ProperCount)>>(StringComparer.Ordinal);
            if (!yamlBytes.SequenceEqual(BoundedFile(lease.ConfigurationPath, 1048576))) blockers.Add("mounted-configuration-changed-during-simulation");
            var (disk, filesystem) = ReadStableFilesystemInventory(plan, selection.Expansion.Configuration, cancellation);
            // Copy/consistency failures are run-wide; semantic evidence remains scoped.
            DecisionPreviewRequest RequestFor(string order) =>
                new(taskId, new(feed: bytes), snapshot?.State, clock, order, preferBestSeriesRelease: true)
                {
                    CandidateParser = parsing.For(SeriesParsePhase.Decision),
                    SeriesIdentities = resolvedIdentities,
                    FilesystemInventorySupplied = disk is not null,
                    AcquiredContentFiles = contentFiles,
                    RememberedEntries = remembered,
                    IsolateMalformedItems = true,
                    DeferContentUntilAcquisition = deferContent,
                    FinalizeCurrentExecutionPass = capture is not null && !deferContent,
                    MovieIds = movies?.Ids,
                    MovieIdentityConflicts = MovieConflicts(),
                    ImdbWatchlistIds = watchlist?.Ids
                };
            DecisionPreviewReport EvaluateOrder(string order) => DecisionPreviewEngine.Preview(yaml, RequestFor(order),
                new(MaxEntries: RssLimits.FeedEntries, MaxInputBytes: RssLimits.FeedBytes, MaxStateRecords: 4096,
                    MaxWork: 10_000_000, MaxTrace: 32768), cancellation);
            IReadOnlySet<string>? MovieConflicts() => movies?.Status.Where(p => p.Value == "id-conflict")
                .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            // A property of the whole task, read from the histories it loaded. No decision uses it.
            bool repeatedDownloads = RepeatedDownloadExecution.InHistory(snapshot?.State) || snapshot?.RepeatedInUnreadable == true;
            var first = EvaluateOrder("seen-first");
            var second = plan?.StateRules is { Seen: true, RetryFailed: true }
                ? EvaluateOrder("retry-first") : first;
            cancellation.ThrowIfCancellationRequested();
            if (first.Status == PreviewStatus.LimitExceeded || second.Status == PreviewStatus.LimitExceeded) throw new SimulationProblem(422, "simulation-work-limit");
            var declaredIssues = (snapshot?.Issues ?? []).Concat(first.Issues.Where(i => i.BlocksDecision).Select(i => i.Plugin + ":" + i.Code)).Distinct().ToArray();
            var canonicalSeries = new Dictionary<string, CapturedSeriesIdentity>(StringComparer.Ordinal);
            var releases = new Dictionary<string, FlexGet.Api.Execution.ReleaseIdentity>(StringComparer.Ordinal);
            var discoveries = new Dictionary<string, CapturedDiscovery>(StringComparer.Ordinal);
            var properEntries = new HashSet<string>(StringComparer.Ordinal);
            var sequenceEvidence = new Dictionary<string, CapturedSequenceEvidence>(StringComparer.Ordinal);
            // Only plugins whose order against the pinned series filter is established.
            bool boundaryKnown = selection.Expansion.Configuration?.Mapping.Keys
                .Where(name => !name.StartsWith('_')).All(DiscoveryPlugins.Contains) == true;
            // The ranking evidence of every candidate, in the source order. It uses the
            // quality and the proper count that the pipeline already parsed.
            var ranks = new CandidateOrdering.Rank[parsed.Entries.Count];
            var entries = parsed.Entries.Select((entry, i) =>
            {
                var a = first.Entries.ElementAtOrDefault(i); var b = second.Entries.ElementAtOrDefault(i);
                if (entry.Defect is { } defect)
                {
                    ranks[i] = new CandidateOrdering.Rank(null, 0);
                    return new SimulationEntry("E" + (i + 1), input.ShowTitles && entry.Title.Length > 0 ? ReleaseTitle(entry.Title) : "Entry " + (i + 1),
                        null, null, null, null, "undecided", defect, ["rss:" + defect], [defect], false, true)
                    { SourceIndex = i + 1 };
                }
                var issues = blockers.Concat(a?.Blockers.Select(p => p.Plugin + ":" + p.Code) ?? (IEnumerable<string>)declaredIssues).Distinct().ToList();
                if (snapshot?.SharedComplete == false) issues.AddRange(snapshot.SharedIssues ?? []);
                // Content rejection is a source negative even when the earlier series
                // selection used preview ranking. Disabled reruns do not undo this rejection.
                bool contentRejection = a?.Provenance.Any(p => p.Plugin == "content_filter" && p.Evaluated && p.Before == PreviewDecision.Accepted && p.After == PreviewDecision.Rejected) == true;
                bool sourceRejection = contentRejection || a?.ObservedDecision == PreviewDecision.Rejected && a.SeriesAssessment?.PreviewRankingPolicy != true;
                string Signature(EntryDecisionPreview? e) => e is null ? "missing" : e.Decision + ":" + e.Provisional + ":" + string.Join('|', e.Provenance.Where(p => p.Evaluated && p.Before != p.After).Select(p => p.Plugin + ":" + p.Code + ":" + p.After).Order());
                if (Signature(a) != Signature(b)) issues.Add("equal-priority-order-affects-decision-or-reason");
                string decision = "undecided";
                // Inventory metadata is independent of whether the configured series filter can make a decision.
                // The no-name parser is the existing bounded native release-title parser, not a second regex heuristic.
                var inventory = parsing.Parse(i + 1, SeriesParsePhase.Inventory, entry.Title, null,
                    new SeriesParseOptions(ReferenceDate: DateOnly.FromDateTime(clock.UtcDateTime)), null, cancellation).Value;
                var identity = plan?.Pipeline.SeriesName is { } name && !plan.MetadataBlocked
                    ? parsing.Parse(i + 1, SeriesParsePhase.Inventory, entry.Title, name, plan.Pipeline.SeriesOptions! with { ReferenceDate = DateOnly.FromDateTime(clock.UtcDateTime) }, null, cancellation).Value : null;
                var quality = inventory?.Quality ?? OfflineQuality.ParseTitle(
                    entry.Fields.TryGetValue("quality", out var q) && q.Text is { } fieldQuality ? fieldQuality : entry.Title,
                    cancellationToken: cancellation).Value;
                var episode = inventory is { IdType: "ep" } ? inventory.PackIdentifier : null;
                var assessment = a?.SeriesAssessment;
                var matchedRule = assessment?.RuleId is { } ruleId && int.TryParse(ruleId.AsSpan(1), out var ruleIndex) && ruleIndex > 0 && ruleIndex <= (plan?.Pipeline.SeriesRules.Count ?? 0) ? plan!.Pipeline.SeriesRules[ruleIndex - 1] : null;
                if (assessment is null && plan is { MetadataBlocked: false } && plan.Pipeline.SeriesRules.Count > 0)
                {
                    for (int r = 0; r < plan.Pipeline.SeriesRules.Count; r++)
                    {
                        var candidate = plan.Pipeline.SeriesRules[r];
                        if (parsing.Parse(i + 1, SeriesParsePhase.Inventory, entry.Title, candidate.Name, candidate.Options with { ReferenceDate = DateOnly.FromDateTime(clock.UtcDateTime) }, null, cancellation).Value is null) continue;
                        matchedRule = candidate; assessment = new("matched", "unknown", "not-ranked", "unknown", "S" + (r + 1)); break;
                    }
                    assessment ??= new("unmatched", "not-subscribed", "not-ranked", "not-required");
                }
                SeriesIdentity? matchedIdentity = null;
                if (matchedRule is not null)
                {
                    matchedIdentity = parsing.Parse(i + 1, SeriesParsePhase.Inventory, entry.Title, matchedRule.Name, matchedRule.Options with { ReferenceDate = DateOnly.FromDateTime(clock.UtcDateTime) }, null, cancellation).Value;
                    // A number is never shown as the episode the title would be without its series.
                    episode = matchedIdentity is { IdType: "ep" } or { IdType: "sequence", Episodes: 1, Special: false } ? matchedIdentity.PackIdentifier
                        : matchedIdentity is { IdType: "sequence" } ? null : episode;
                    quality = matchedIdentity?.Quality ?? quality;
                }
                if (matchedRule is not null)
                {
                    // The season is only known for the identifications that carry one. A special
                    // never has a verified season, so it stays unresolved. A sequence release has
                    // none either: pinned FlexGet calls the current UTC year its season. That is
                    // destination and message metadata, and never part of what the release is.
                    int? season = matchedIdentity switch
                    {
                        { IdType: "ep" or "date" } => matchedIdentity.Season,
                        { IdType: "sequence", Special: false } => clock.Year,
                        _ => null
                    };
                    canonicalSeries["E" + (i + 1)] = new(matchedRule.Name, season,
                        identities.Rows.GetValueOrDefault(matchedRule.Name)?.CanonicalName);
                }
                if ((matchedRule?.Acceptance ?? plan?.Pipeline.EpisodeAcceptance)?.Propers == true)
                    properEntries.Add("E" + (i + 1));
                releases["E" + (i + 1)] = DecidedIdentity(a?.Release, b?.Release, matchedRule is null ? identity : matchedIdentity,
                    matchedRule?.Name ?? plan?.Pipeline.SeriesName, identities);
                var history = matchedRule is not null ? snapshot?.State.SeriesHistories.SingleOrDefault(h => h.SeriesName == matchedRule.Name) : snapshot?.State.EpisodeAcceptance;
                var decidedEpisode = releases["E" + (i + 1)].Episode;
                if (history is { Complete: true } && matchedRule is not null && AcquisitionIdentity.IsSequence(decidedEpisode))
                    sequenceEvidence["E" + (i + 1)] = new(snapshot!.SequenceBasis.GetValueOrDefault(matchedRule.Name) ?? history.BeginIdentifier ?? "",
                        !native && !history.Releases.Any(release => release.Downloaded), native);
                if (history is not null && decidedEpisode is not null)
                    downloadedEvidence["E" + (i + 1)] = history.Releases.Where(r => r.Downloaded && r.Identifier == decidedEpisode)
                        .Select(r => (r.Quality.Name, r.ProperCount)).ToArray();
                if (contentRejection) contentRejected.Add("E" + (i + 1));
                // The facts of the imported database alone: what was handed off here is not among them.
                var sqlite = SqliteEvidence.Inspect(matchedIdentity, matchedRule, history?.With([], []), blockers.Count == 0, cancellation);
                if (assessment?.Subscription == "unmatched") sqlite = new("not-required", "not-required", "not-required", null);
                bool complete = sqlite.Status == "complete";
                if (complete && sqlite.SourceRejected && plan is { MetadataBlocked: false }) sourceRejection = true;
                if (matchedRule is not null && snapshot?.ScopeIssues?.TryGetValue(matchedRule.Name, out var scopeProblems) == true)
                    issues.AddRange(scopeProblems);
                if (sourceRejection && complete && sqlite.SourceRejected)
                    issues.RemoveAll(code => code is "state:complete-synthetic-state-required" or "state:state-context-blocked" or "pipeline:ambiguous-or-missing-state" or "pipeline:offline-subset-unsupported");
                bool filesystemConfigured = plan?.FilesystemConfigured == true;
                bool filesystemValid = plan?.FilesystemOptionsSupported == true;
                if (sourceRejection && complete && filesystemValid)
                    issues.RemoveAll(code => code == "exists_series:filesystem-adapter-unavailable");
                if (assessment?.Subscription == "unmatched" && filesystemValid)
                    issues.RemoveAll(code => code == "exists_series:filesystem-adapter-unavailable");
                bool? diskRejected = null;
                if (disk is not null && a?.ObservedDecision == PreviewDecision.Accepted)
                {
                    diskRejected = matchedIdentity is null ? null : disk.Rejects(matchedIdentity, DateOnly.FromDateTime(clock.UtcDateTime), cancellation);
                    if (diskRejected is null) issues.Add("exists_series:filesystem-adapter-unavailable");
                }
                bool timedOut = parsing.TimedOut(i + 1);
                if (timedOut) issues.Add("series-timeout");
                // A candidate whose own title the parser rejects is reported per candidate.
                // It stays undecided rather than being accepted on unknown evidence.
                bool unidentified = a?.Blockers.Any(b => b.Code == "series-unidentified") == true;
                if (unidentified) issues.Add("series-unidentified");
                string? unsupported = a?.Blockers.FirstOrDefault(blocker => blocker.Dependency == CandidateSupport.Dependency)?.Code;
                if (unsupported is not null) issues.Add(unsupported);
                // The same title and address as an earlier entry. Each stays its own entry with
                // its own decision; at most one of them can be selected.
                int duplicateOf = Enumerable.Range(0, i).Where(j => SameRelease(parsed.Entries[j], entry)).Select(j => j + 1).FirstOrDefault();
                bool provisional = issues.Count > 0 || a is null || (a.Provisional && !(sourceRejection && complete && (sqlite.SourceRejected || a.ObservedDecision == PreviewDecision.Rejected)));
                if (provisional && issues.Count == 0) issues.Add("offline-decision-not-final");
                bool fullAccepted = a?.Decision == PreviewDecision.Accepted && !a.Provisional;
                bool fullRejected = a?.Decision == PreviewDecision.Rejected && !a.Provisional;
                if (fullRejected && issues.Count == 0) decision = "rejected";
                else if (sourceRejection)
                    decision = ReadOnlyEvidenceDecision.Decide(complete || matchedRule?.Acceptance is null, sqlite.SourceRejected || a?.ObservedDecision == PreviewDecision.Rejected, issues.Count > 0, true, false, filesystemConfigured, false) == EntryState.Rejected ? "rejected" : "undecided";
                else if (issues.Count == 0 && !provisional) decision = fullAccepted ? "accepted" : fullRejected ? "rejected" : "undecided";
                string filesystem = !filesystemConfigured ? "not-configured" : !filesystemValid ? "unsupported-configuration" : decision == "rejected" && sourceRejection ? "not-required-rejected" : assessment?.Subscription == "unmatched" ? "not-required-unsubscribed" : "unavailable";
                if (disk is not null && filesystemConfigured && assessment?.Subscription != "unmatched" && !(decision == "rejected" && sourceRejection))
                {
                    filesystem = diskRejected is null && a?.ObservedDecision == PreviewDecision.Accepted ? "unavailable" : "checked";
                    if (decision == "accepted" && diskRejected == true) { decision = "rejected"; sourceRejection = true; }
                }
                if (assessment is not null && complete && assessment.History is "unknown" or "not-evaluated")
                    assessment = assessment with { History = sqlite.DownloadedQuality == "none" ? "no-downloaded-match" : "downloaded" };
                if (!complete && assessment?.Subscription == "matched") assessment = assessment with { History = "unknown" };
                int? downloaded = sqlite.DownloadedCount;
                var traces = new List<string> { input.FetchConfiguredRss ? "rss:explicit-configured-feed-fetch" : "rss:captured-bytes-only", snapshot is null ? "history:unavailable"
                    : !(matchedRule is null ? snapshot.SharedComplete : complete) ? "history:incomplete" : native ? "history:native-store" : "history:read-only-legacy-snapshot" };
                if (movies is not null) traces.Add("movie-metadata:" + movies.Status["E" + (i + 1)]);
                // Membership, nonmembership, an unavailable watchlist, a missing IMDb id and a crossmatch
                // that cannot be evaluated at all are told apart (production maintenance M2).
                bool crossmatchConfigured = selection.Expansion.Configuration?.Mapping.ContainsKey("crossmatch") == true;
                string watchlistAssessment = plan?.Watchlists is null ? crossmatchConfigured ? "crossmatch-unsupported" : "not-configured"
                    : watchlist is null ? "unavailable"
                    : !entry.Fields.TryGetValue("imdb_id", out var movieId) || movieId.Text is null ? "missing-id"
                    : watchlist.Ids.Contains(movieId.Text) ? "matched" : "not-matched";
                if (plan?.Watchlists is not null || crossmatchConfigured) traces.Add("imdb-watchlist:" + watchlistAssessment);
                if (assessment is not null)
                {
                    traces.Add("subscription:" + assessment.Subscription); traces.Add("eligibility:" + assessment.Eligibility);
                    traces.Add("ranking:" + assessment.Ranking); traces.Add((native ? "native-history:" : "legacy-history:") + assessment.History);
                    if (assessment.PreviewRankingPolicy) traces.Add(assessment.QualityRanked ? "selection:quality-first-preview-policy-not-full-runtime-parity" : "selection:first-acceptable-feed-order");
                }
                traces.Add("sqlite-completeness:" + sqlite.Status); traces.Add("filesystem:" + filesystem);
                if (history is not null && decidedEpisode is not null)
                {
                    if (history.Handoffs.Any(r => r.Identifier == decidedEpisode)) traces.Add("history:confirmed-handoff");
                    if (history.Unestablished.Contains(decidedEpisode)) traces.Add("history:confirmed-handoff-unestablished");
                }
                if (remembered.Contains("E" + (i + 1))) traces.Add("content_filter:remembered-rejection");
                if (duplicateOf > 0) traces.Add("feed:duplicate-of:E" + duplicateOf);
                if (repeatedDownloads) traces.Add((native ? "native-history:" : "legacy-history:") + "repeated-downloads-in-task");
                if (history is { Unlisted: true, Complete: true }) traces.Add("history:new-series-empty-baseline");
                if (a is not null) traces.AddRange(a.Provenance.Take(24).Select(p => "seen-first:" + p.Phase + ":" + p.Plugin + ":" + p.Code));
                if (!ReferenceEquals(first, second) && b is not null) traces.AddRange(b.Provenance.Take(24).Select(p => "retry-first:" + p.Phase + ":" + p.Plugin + ":" + p.Code));
                var reason = (decision == "rejected" && diskRejected == true ? "EpisodeExists" : null) ?? (!complete ? issues.FirstOrDefault(code => code.StartsWith("legacy-", StringComparison.Ordinal)) : null) ?? issues.FirstOrDefault() ?? (sourceRejection && sqlite.SourceRejected ? sqlite.RejectionCode : null) ?? a?.Provenance.LastOrDefault(p => p.Evaluated && p.Before is not null && p.After is not null && p.Before != p.After)?.Code ?? a?.Provenance.LastOrDefault(p => p.Plugin == "crossmatch" && p.Evaluated)?.Code ?? (assessment?.Subscription == "unmatched" ? "series-not-subscribed"
                    // An undecided movie says why crossmatch could not decide it, never only that no rule accepted it.
                    : decision == "undecided" && releases["E" + (i + 1)].Episode is { } manualEpisode && matchedRule is not null &&
                        manualEpisodes.Any(m => m.Episode == manualEpisode && (string.Equals(m.Series, matchedRule.Name, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(m.Series, canonicalSeries.GetValueOrDefault("E" + (i + 1))?.CanonicalName, StringComparison.OrdinalIgnoreCase)))
                        ? "episode-manually-submitted"
                    : decision == "undecided" ? watchlistAssessment switch
                    {
                        "unavailable" => "imdb-watchlist-unavailable",
                        "crossmatch-unsupported" => "crossmatch-configuration-unsupported",
                        "missing-id" => "crossmatch-imdb-id-missing",
                        _ => "no-accepting-rule"
                    } : "no-accepting-rule");
                // For recording only, after the decision; nothing above depends on it.
                if (matchedRule is not null && assessment?.Subscription != "unmatched")
                {
                    var reached = a?.ReachedSeriesFilter;
                    if (!ReferenceEquals(first, second) && b?.ReachedSeriesFilter != reached) reached = null;
                    // A rule the pipeline cannot decide still has its releases stored by FlexGet.
                    if (matchedRule.Acceptance is null && reached == false) reached = null;
                    // S1C.1: natively, an evaluation withheld only because required history was not
                    // available decided nothing about this release, so it records no discovery; the
                    // next evaluation with the history observes it. Every other cause still records
                    // an unverified discovery.
                    bool historyOnly = native && boundaryKnown && !timedOut && !unidentified && unsupported is null &&
                        issues.Any(HistoryUnavailable) && issues.All(issue => HistoryUnavailable(issue) || issue.StartsWith("series:", StringComparison.Ordinal) ||
                            issue.StartsWith("state:", StringComparison.Ordinal) || issue == "offline-decision-not-final");
                    if (reached != false && !historyOnly)
                    {
                        discoveries["E" + (i + 1)] = new(i + 1,
                            !boundaryKnown ? "unsupported-discovery-path"
                            : reached is null || provisional || timedOut || unidentified || unsupported is not null ? "discovery-boundary-unverified"
                            : null);
                        // The first cause, recorded for diagnosis only (OV1.9); nothing reads it.
                        var cause = !boundaryKnown ? "unsupported-path" : timedOut ? "parser-timeout" : unidentified ? "unidentified"
                            : unsupported is not null ? "unsupported-rule" : provisional ? "provisional" : reached is null ? "reach-unknown" : null;
                        if (cause is not null)
                            Observability.OperationalTelemetry.DiscoveryBoundary.Add(1, Observability.OperationalTelemetry.Tag("flexget.boundary", cause));
                    }
                }
                if (remembered.Contains("E" + (i + 1)) && decision == "rejected") reason = ContentRejectionRemembered;
                if (timedOut)
                {
                    decision = "rejected";
                    reason = "series-timeout";
                    traces.Add("series:series-timeout");
                }
                else if (unidentified)
                {
                    // The candidate could not be identified. It is not accepted and not
                    // submitted; the run continues for every other candidate.
                    decision = "undecided";
                    reason = "series-unidentified";
                    traces.Add("series:series-unidentified");
                }
                else if (a?.Blockers.Any(blocker => blocker.Code == "series-history-unavailable") == true)
                {
                    // Only this series: the reason says what is wrong with its history.
                    decision = "undecided";
                    traces.Add("series:history-unavailable");
                }
                else if (unsupported is not null)
                {
                    decision = "undecided";
                    reason = unsupported;
                    traces.Add("candidate:" + unsupported);
                }
                SimulationMovie? movie = null;
                bool movieTask = movies is not null && plan?.Pipeline.SeriesName is null && plan?.Pipeline.SeriesRules.Count == 0;
                if (movieTask)
                {
                    var classified = FlexGet.Api.Execution.TorrentClassifier.Name(entry.Title, DateOnly.FromDateTime(clock.UtcDateTime), cancellation);
                    var evaluated = a?.Provenance.LastOrDefault(p => p.Plugin == "seen_movies" && p.Evaluated);
                    string movieHistory = movies!.Ids["E" + (i + 1)].Count == 0 ? "missing-id"
                        : snapshot?.SharedComplete != true ? "unavailable"
                        : evaluated is null ? "not-evaluated"
                        : evaluated.Code == "state-MovieIdMissing" ? "missing-id"
                        : evaluated.Code == "state-PreviouslySeen" ? "previously-seen"
                        : evaluated.Code == "state-DuplicateMovie" ? "duplicate-in-feed"
                        : "checked-no-match";
                    movie = new(input.ShowTitles && movies!.Ids["E" + (i + 1)].Count > 0 && classified.Kind == "Movie" ? classified.Title : null,
                        classified.Year, movies!.Status["E" + (i + 1)], movieHistory, watchlistAssessment);
                }
                // The proper count of the candidate. A candidate of a matched series uses
                // the count of its matched identity. A candidate of an unmatched series has
                // no matched identity, so the count of the parsed inventory identity is
                // used, exactly like its quality. Nothing else about the ranking changes.
                ranks[i] = new CandidateOrdering.Rank(quality, matchedIdentity?.ProperCount ?? inventory?.ProperCount ?? 0);
                return new SimulationEntry("E" + (i + 1), input.ShowTitles ? ReleaseTitle(entry.Title) : "Entry " + (i + 1), !movieTask && input.ShowTitles ? inventory?.Name : null, movieTask ? null : episode, quality?.Name, downloaded,
                    decision, reason, traces.ToArray(), issues.Distinct().Take(32).ToArray(), (decision == "rejected" && sourceRejection || decision != "undecided" && assessment?.PreviewRankingPolicy != true), provisional, assessment?.Subscription ?? "not-evaluated", assessment?.Eligibility ?? "not-evaluated", assessment?.Ranking ?? "not-ranked", assessment?.Subscription == "unmatched" ? "not-required" : issues.Count > 0 && history is null ? "unknown" : assessment?.History ?? "not-evaluated", sqlite.Status, sqlite.DownloadedQuality, sqlite.Upgrade, filesystem)
                { TaskHasRepeatedDownloads = repeatedDownloads, Movie = movie, SeriesIdentification = matchedIdentity?.IdType == "sequence" || identity?.IdType == "sequence"
                    ? "sequence" : IdentificationOf(matchedRule, identities), SourceIndex = i + 1, ParserStatus = timedOut ? SeriesParseStatus.OperationLimit : null };
            }).ToArray();
            // Artwork is a presentation projection, after every engine decision. Never acquire it for execution.
            if (input.ShowTitles && capture is null)
            {
                using var artworkBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                artworkBudget.CancelAfter(TimeSpan.FromSeconds(6));
                var seriesPosters = new Dictionary<string, string?>();
                var seriesMetadata = new Dictionary<long, SeriesArtworkResolution>();
                var managedMovies = new Dictionary<string, MetadataAssociation?>();
                IReadOnlyDictionary<long, SeriesArtworkIdentity> artworkIdentities;
                // Series artwork identities come from the Python library; a native run has none (S1).
                if (native) artworkIdentities = new Dictionary<long, SeriesArtworkIdentity>();
                else try { artworkIdentities = SeriesReader.ArtworkIdentities(lease.DatabasePath!, canonicalSeries.Values.Select(series => identities.Rows.GetValueOrDefault(series.Name)).Where(row => row?.SeriesId is not null).Select(row => (row!.SeriesId!.Value, row.CanonicalName)).DistinctBy(row => row.Value).ToArray(), SeriesArtworkIdentity.PersistentScope(lease.DatabasePath!, configuration)); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { artworkIdentities = new Dictionary<long, SeriesArtworkIdentity>(); }
                entries = entries.Select(entry =>
                {
                    string? poster = null;
                    string? artworkStatus = null;
                    MetadataAssociation? association = null;
                    if (entry.Movie is not null && movies is not null)
                    {
                        poster = movies.Posters.GetValueOrDefault(entry.Id);
                        if (metadataProvider is not null)
                        {
                            var raw = parsed.Entries[entry.SourceIndex - 1];
                            var classified = FlexGet.Api.Execution.TorrentClassifier.Name(raw.Title, DateOnly.FromDateTime(clock.UtcDateTime), cancellation);
                            var target = MetadataTarget.Movie(classified.Kind == "Movie" ? classified.Title : "Movie", classified.Year, movies.Ids[entry.Id]);
                            if (target is not null)
                            {
                                if (!managedMovies.TryGetValue(target.Key, out association))
                                {
                                    bool allowNetwork = !artworkBudget.IsCancellationRequested && managedMovies.Count < 20;
                                    association = metadataProvider.PresentMetadata(owner, target, allowNetwork ? artworkBudget.Token : cancellation, allowNetwork);
                                    managedMovies[target.Key] = association;
                                }
                            }
                            if (association is not null && (association.TmdbId is not null || association.Selection == "cleared")) poster = null;
                            if (association?.Information?.PosterUrl is { } savedPoster && savedPoster.StartsWith("https://image.tmdb.org/t/p/w185", StringComparison.Ordinal))
                                poster = MediaArtwork.Path(savedPoster["https://image.tmdb.org/t/p/w185".Length..]);
                        }
                        if (poster is null && (association is null || association.TmdbId is null && association.Selection != "cleared") && entry.Movie.Metadata == "feed-id" && movies.Ids[entry.Id].TryGetValue("tmdb_id", out var tmdbId) && !artworkBudget.IsCancellationRequested)
                        {
                            var key = "movie:" + tmdbId;
                            if (!seriesPosters.TryGetValue(key, out poster) && seriesPosters.Count < 20)
                            {
                                try { poster = seriesArtwork?.Movie(tmdbId, artworkBudget.Token); }
                                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
                                seriesPosters[key] = poster;
                            }
                        }
                    }
                    else if (entry.Subscription == "matched" && canonicalSeries.TryGetValue(entry.Id, out var seriesIdentity) &&
                        identities.Rows.TryGetValue(seriesIdentity.Name, out var legacySeries) && legacySeries.SeriesId is { } legacySeriesId &&
                        artworkIdentities.TryGetValue(legacySeriesId, out var metadataIdentity) &&
                        entry.SeriesIdentification is "ep" or "date" or "sequence" or "id" or "auto")
                    {
                        if (!seriesMetadata.TryGetValue(legacySeriesId, out var resolved))
                        {
                            resolved = new("timeout");
                            bool allowNetwork = seriesMetadata.Count < 20 && !artworkBudget.IsCancellationRequested;
                            try { resolved = seriesArtwork?.ResolveManaged(owner, metadataIdentity, allowNetwork ? artworkBudget.Token : cancellation, allowNetwork) ?? new("missing_credentials"); }
                            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
                            seriesMetadata[legacySeriesId] = resolved;
                        }
                        poster = resolved.PosterPath;
                        artworkStatus = resolved.Status;
                        association = resolved.Association;
                    }
                    return entry with { ArtworkUrl = MediaArtwork.Url(poster), ArtworkStatus = artworkStatus, Metadata = MetadataReference.From(association) };
                }).ToArray();
            }
            // The report is ordered by the requested mode. The candidate identities, the
            // decisions, the reasons and the provenance trails are unchanged.
            entries = CandidateOrdering.Order(entries, ranks, ordering);
            if (capture is null)
                entries = entries.Select(entry =>
                {
                    var url = parsed.Entries[entry.SourceIndex - 1].Url;
                    bool downloadAvailable = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri != null && (uri.Scheme is "http" or "https" or "magnet");
                    // A sequence release is handed to a manual addition as the number it was verified as.
                    return entry with { DownloadAvailable = downloadAvailable && (entry.SeriesIdentification != "sequence" ||
                        sequenceEvidence.GetValueOrDefault(entry.Id) is { Native: true }) };
                }).ToArray();
            using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            foreach (var value in new[] { Encoding.UTF8.GetBytes(owner), Encoding.UTF8.GetBytes(input.ShowTitles ? "titles-visible:quality-first" : "titles-hidden:quality-first"), Encoding.UTF8.GetBytes(input.FetchConfiguredRss ? "configured" : "captured"), Encoding.UTF8.GetBytes(ordering), yamlBytes, databaseHash, disk?.Fingerprint ?? [], Encoding.UTF8.GetBytes(taskId), bytes, Encoding.UTF8.GetBytes(clock.ToString("O", CultureInfo.InvariantCulture)) }) { hash.AppendData(BitConverter.GetBytes(value.Length)); hash.AppendData(value); }
            var movieBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { movies = movies?.Ids, watchlist = watchlist?.Ids.Order(StringComparer.Ordinal).ToArray() });
            hash.AppendData(movieBytes);
            var id = "sim-" + Convert.ToHexStringLower(hash.GetHashAndReset()).Substring(0, 32);
            using var sourceHash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key); sourceHash.AppendData(yamlBytes); sourceHash.AppendData(databaseHash);
            var generation = "src-" + Convert.ToHexStringLower(sourceHash.GetHashAndReset()).Substring(0, 16);
            var result = new SimulationResult(id, taskId, "simulation", false, clock, generation,
                entries.Any(e => e.Provisional) || blockers.Count > 0 ? "partial" : "completed",
                new(entries.Count(e => e.Decision == "accepted"), entries.Count(e => e.Decision == "rejected"), entries.Count(e => e.Decision == "undecided")), entries, blockers.Concat(entries.SelectMany(e => e.UnsupportedRules)).Distinct().Take(32).ToArray(), Privacy: input.ShowTitles ? "explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld" : "titles-urls-config-values-and-legacy-identifiers-withheld");
            result = result with { InputSource = input.FetchConfiguredRss ? "configured" : "captured", OrderingMode = ordering };
            cancellation.ThrowIfCancellationRequested();
            if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result).Length > MaxResultBytes) throw new SimulationProblem(422, "simulation-result-size-limit");
            if (capture is null) lock (historyGate)
            {
                var old = history.First;
                while (old is not null) { var next = old.Next; if (old.Value.Result.SimulationId == id) history.Remove(old); old = next; }
                var urls = parsed.Entries.Select((entry, index) => (Id: "E" + (index + 1), entry.Url)).ToDictionary(entry => entry.Id,
                    entry => (entry.Url, sequenceEvidence.GetValueOrDefault(entry.Id) is { Native: true } ? releases.GetValueOrDefault(entry.Id) : null), StringComparer.Ordinal);
                history.AddLast((owner, result, urls)); while (history.Count > 10) history.RemoveFirst();
            }
            logger.LogInformation("RSS simulation completed (effects disabled)");
            capture?.Invoke(new(input.Task, new(input.Task, Encoding.UTF8.GetString(bytes), input.SimulationTime, true, OrderingMode: ordering),
                // The authority epoch is part of the evidence a plan binds to. Without any
                // authority record the fingerprint is what it always was.
                Convert.ToHexStringLower(SHA256.HashData(yamlBytes.Concat(databaseHash).Concat(movieBytes)
                    .ToArray())), selection.Expansion.Configuration!, parsed.Entries, result, canonicalSeries, releases)
                { Discoveries = discoveries, ProperEntries = properEntries, ContentRejected = contentRejected, Remembered = remembered, ReleaseKeys = releaseKeys, TaskDigest = taskDigest, Downloaded = downloadedEvidence, UnestablishedSeries = UnestablishedSeries(selection.Expansion.Configuration, plan),
                    Filesystem = filesystem, SequenceEvidence = sequenceEvidence });
            return result;
        }
        /// <summary>The title and original address, by which releases are told apart throughout.</summary>
        private static bool SameRelease(RssEntry first, RssEntry second)
        {
            if (first.Defect is not null || second.Defect is not null) return false;
            static (string?, string?) Identity(RssEntry entry) => (
                entry.Fields.TryGetValue("original_title", out var title) ? title.Text : entry.Title,
                entry.Fields.TryGetValue("original_url", out var url) ? url.Text : entry.Url);
            return Identity(first) == Identity(second);
        }

        /// <summary>
        /// The configured series of a task whose entries could not be matched to a series at
        /// all, so nothing says which releases pinned FlexGet would have stored for them.
        /// </summary>
        /// <returns>
        /// Null when matching happened or the task has no series; an empty list when the task
        /// has series whose names cannot be told.
        /// </returns>
        private static IReadOnlyList<string>? UnestablishedSeries(ConfigurationValue? configuration, PreviewPlan? plan)
        {
            if (configuration is null || !configuration.Mapping.TryGetValue("series", out var series)) return null;
            if (plan is { MetadataBlocked: false } && (plan.Pipeline.SeriesRules.Count > 0 || plan.Pipeline.SeriesName is not null))
                return null;
            var names = new List<string>();
            if (series.Kind != ConfigurationValueKind.Sequence) return names;
            foreach (var item in series.Items)
                if (item.Kind == ConfigurationValueKind.String) names.Add(item.StringValue!);
                else if (item.Kind == ConfigurationValueKind.Mapping && item.Mapping.Count == 1) names.Add(item.Mapping.Keys.Single());
                else return [];
            return names;
        }

        /// <summary>
        /// The plugins whose effect on what reaches the pinned series filter is established:
        /// they run before it and the pipeline applies them before series acceptance, or they
        /// run after it. Any other plugin leaves discoveries of the task unverified.
        /// </summary>
        internal static readonly HashSet<string> DiscoveryPlugins = new(["template", "rss", "quality", "series",
            "content_filter", "seen", "retry_failed", "exists_series", "metainfo_quality", "transmission", "notify", "email"],
            StringComparer.Ordinal);

        /// <summary>
        /// What a submission intent may record about a candidate. The episode, quality and proper
        /// count are those the pipeline decided about. They are left out altogether when the two
        /// filter orders or the report's own reading of the title say something else: no one
        /// representation is picked over another. No decision depends on this.
        /// </summary>
        internal static FlexGet.Api.Execution.ReleaseIdentity DecidedIdentity(DecidedRelease? decided, DecidedRelease? otherOrder,
            SeriesIdentity? reported, string? configuredName, LegacySeriesIdentities.Resolution identities)
        {
            if (decided is null || configuredName is null) return new();
            var identity = new FlexGet.Api.Execution.ReleaseIdentity(configuredName,
                identities.Rows.GetValueOrDefault(configuredName)?.CanonicalName);
            var consistent = (otherOrder is null || otherOrder == decided) && reported is not null &&
                reported.PackIdentifier == decided.Identifier && reported.ProperCount == decided.ProperCount &&
                reported.Quality.Name == decided.Quality;
            if (!consistent) return identity;
            var episode = decided is { IdType: "ep", Episodes: 1, SeasonPack: false, Special: false, Season: { } season, Episode: { } number }
                ? LegacyHistory.CanonicalEpisodeIdentifier(decided.Identifier, season, number)
                // A sequence number only of a series whose library, not its configuration, says it is one.
                : decided is { IdType: "sequence", Episodes: 1, SeasonPack: false, Special: false } && reported!.IdType == "sequence" &&
                    identities.Rows.GetValueOrDefault(configuredName) is { Identification: "sequence" } && !identities.Ambiguous.Contains(configuredName) &&
                    FlexGet.Api.Execution.AcquisitionIdentity.IsSequence(decided.Identifier) ? decided.Identifier : null;
            return identity with
            {
                Episode = episode == decided.Identifier ? episode : null,
                Quality = decided.Quality,
                ProperCount = decided.ProperCount is >= 0 and <= 100 ? decided.ProperCount : null
            };
        }

        /// <summary>
        /// Resolves the configured series names against the imported library. The library is read
        /// only. An unreadable library leaves the identities unresolved, and the task then fails
        /// closed exactly like a series without any legacy evidence.
        /// </summary>
        private (LegacySeriesIdentities.Resolution Identities, byte[] Hash) ReadSeriesIdentities(string databasePath, IReadOnlyList<string> names, List<string> blockers, CancellationToken cancellation)
        {
            try
            {
                // The identity and the history must describe the same file version.
                byte[] hash;
                using (var held = File.OpenRead(databasePath))
                {
                    if (held.Length is < 100 or > ImportedSources.MaxDatabaseBytes) throw new SimulationProblem(422, "standalone-history-snapshot-required");
                    held.Position = 0; hash = SHA256.HashData(held);
                }
                using var db = ReadOnlyDatabase.Open(databasePath);
                using var interrupt = cancellation.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
                using var transaction = db.BeginTransaction(deferred: true);
                using (var command = db.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF";
                    command.ExecuteNonQuery();
                }
                return (LegacySeriesIdentities.Read(db, transaction, names), hash);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidCastException or FormatException or OverflowException or Microsoft.Data.Sqlite.SqliteException or SimulationProblem)
            {
                cancellation.ThrowIfCancellationRequested();
                blockers.Add("legacy-series-identity-unavailable");
                return (LegacySeriesIdentities.Resolution.Empty, []);
            }
        }

        /// <summary>
        /// How the matched series was identified. An implicit identification is the verified one of
        /// the imported library; an explicit configuration is reported as it was configured.
        /// </summary>
        private static string IdentificationOf(CompiledSeriesRule? rule, LegacySeriesIdentities.Resolution identities)
        {
            if (rule is null) return "not-evaluated";
            if (identities.Ambiguous.Contains(rule.Name)) return "ambiguous";
            if (!rule.RequiresStoredEpisodeType) return rule.Options.IdentifiedBy switch
            {
                SeriesIdentification.Episode => "ep",
                SeriesIdentification.Date => "date",
                SeriesIdentification.Sequence => "sequence",
                SeriesIdentification.CustomId => "id",
                _ => "auto"
            };
            return identities.Rows.TryGetValue(rule.Name, out var row) ? row.Identification : "unverified";
        }

        internal static string ReleaseTitle(string title)
        {
            var safe = System.Text.RegularExpressions.Regex.Replace(title, @"(?i)(?:https?|ftp)://[^\s<>]+", "[URL withheld]", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)\b(passkey|token|password|api_key|apikey|authorization)=([^\s&]+)", "$1=[withheld]", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }

        private (HistorySnapshot? Snapshot, byte[] Hash) ReadHistorySnapshot(string databasePath,
            PreviewPlan? plan, IReadOnlyList<RssEntry> entries, string task, string taskId,
            DateTimeOffset clock, List<string> blockers, string owner, CancellationToken cancellation,
            LegacySeriesIdentities.Resolution? identities = null, byte[]? identityHash = null, CandidateParsing? parsing = null)
        {
            HistorySnapshot? snapshot = null;
            byte[] databaseHash;
            try
            {
                using var held = File.OpenRead(databasePath);
                if (held.Length is < 100 or > ImportedSources.MaxDatabaseBytes) throw new SimulationProblem(422, "standalone-history-snapshot-required");
                var header = new byte[100]; held.ReadExactly(header);
                if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1) throw new SimulationProblem(422, "standalone-history-snapshot-required");
                held.Position = 0; databaseHash = SHA256.HashData(held); cancellation.ThrowIfCancellationRequested();
                // The identities and the history must describe the same file version.
                if (identityHash is { Length: > 0 } && !identityHash.SequenceEqual(databaseHash)) blockers.Add("mounted-history-changed-during-simulation");
                using var db = ReadOnlyDatabase.Open(databasePath);
                using var interrupt = cancellation.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
                using var transaction = db.BeginTransaction(deferred: true);
                using (var command = db.CreateCommand()) { command.Transaction = transaction; command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF"; command.ExecuteNonQuery(); }
                if (plan is not null)
                {
                    var history = LegacyHistory.Read(db, transaction, plan, entries, task, taskId, configuration["FLEXGET_LEGACY_TIME_ZONE"], DateOnly.FromDateTime(clock.UtcDateTime), cancellation, identities, parsing);
                    snapshot = history with { State = MergeNative(history.State, owner, entries, plan, task, blockers) };
                }
                cancellation.ThrowIfCancellationRequested();
                held.Position = 0;
                if (!databaseHash.SequenceEqual(SHA256.HashData(held))) blockers.Add("mounted-history-changed-during-simulation");
                using var current = File.OpenRead(databasePath);
                if (!databaseHash.SequenceEqual(SHA256.HashData(current))) blockers.Add("mounted-history-changed-during-simulation");
            }
            catch (SimulationProblem e) { blockers.Add(e.Message); databaseHash = []; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { cancellation.ThrowIfCancellationRequested(); blockers.Add("legacy-history-unavailable"); databaseHash = []; }
            return (snapshot, databaseHash);
        }


        /// <summary>
        /// The installation's recorded execution authority (S1D): <c>legacy</c> until an operator's
        /// activation records otherwise. Neither configuration nor a missing library changes it.
        /// </summary>
        internal static string Authority(FlexGet.Api.Execution.IExecutionHistoryStore? ledger) =>
            (ledger as FlexGet.Api.Execution.ExecutionHistoryStore)?.InstallationAuthority()?.Authority
                ?? FlexGet.Api.Execution.ExecutionHistoryStore.LegacyAuthority;

        /// <summary>
        /// The configured series names resolved against the native store (S1). A rule whose names
        /// resolve to more than one native series is ambiguous; no Python identifier is invented.
        /// </summary>
        private LegacySeriesIdentities.Resolution NativeIdentities(string owner, PreviewPlan plan, CancellationToken cancellation)
        {
            var rows = new Dictionary<string, LegacySeriesIdentities.Row>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in plan.Pipeline.SeriesRules)
            {
                var found = (rule.Options.AlternateNames ?? []).Prepend(rule.Name)
                    .Select(name => state!.ResolveSeries(owner, name, cancellation)).OfType<NativeSeriesRecord>()
                    .DistinctBy(series => series.Id).ToArray();
                if (found.Length > 1) ambiguous.Add(rule.Name);
                else if (found.Length == 1)
                    rows[rule.Name] = new(null, found[0].CanonicalName, found[0].Identification, found[0].Identification, null,
                        state!.ResolveSeries(owner, rule.Name, cancellation) is null, found[0].Id);
            }
            return new(rows, ambiguous) { Listed = true };
        }

        /// <summary>
        /// The history of a task from the native store alone (S1): the ordered native history of
        /// each matched series (imported evidence and native events, <see cref="UnifiedHistory.Snapshot"/>),
        /// with the native seen and failure state. A series whose identity, history or ordering is
        /// missing, incomplete or contradictory has an issue that withholds its entries; it is
        /// never read as empty. Python history is never read.
        /// </summary>
        private HistorySnapshot? ReadNativeHistory(PreviewPlan? plan, IReadOnlyList<RssEntry> entries, string task, string owner,
            LegacySeriesIdentities.Resolution identities, CandidateParsing parsing, DateTimeOffset clock, List<string> blockers,
            CancellationToken cancellation, ImportedSources.Lease sourceLease, string? executionId = null, bool assessment = false, UnifiedInputs? assessmentInputs = null)
        {
            if (plan is null) return null;
            try
            {
                var referenceDate = DateOnly.FromDateTime(clock.UtcDateTime);
                // The same scopes as the legacy reader: the series a candidate of this feed belongs to.
                var scopes = new List<CompiledSeriesRule>();
                foreach (var entry in entries)
                    foreach (var rule in plan.Pipeline.SeriesRules)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var parsed = parsing.Parse(entry.Id, SeriesParsePhase.History, entry.Title, rule.Name,
                            rule.Options with { ReferenceDate = referenceDate }, null, cancellation);
                        if (parsed.Status == SeriesParseStatus.OperationLimit) break;
                        if (parsed.Value is null) continue;
                        if (rule.Acceptance is not null && scopes.All(s => s.Name != rule.Name)) scopes.Add(rule);
                        break;
                    }
                if (assessment) scopes.AddRange(plan.Pipeline.SeriesRules.Where(rule => rule.Acceptance is not null));
                bool multi = plan.Pipeline.SeriesRules.Count > 0;
                if (!multi && plan.Pipeline.EpisodeAcceptance is { } options && plan.Pipeline.SeriesName is { } single)
                {
                    scopes.Add(new(single, plan.Pipeline.SeriesOptions!, options));
                    if (state!.ResolveSeries(owner, single, cancellation) is { } found)
                        identities = identities with { Rows = new Dictionary<string, LegacySeriesIdentities.Row>(identities.Rows, StringComparer.Ordinal)
                            { [single] = new(null, found.CanonicalName, found.Identification, found.Identification, null, false, found.Id) } };
                }
                // Native execution context (S1B): the execution, or none yet for a plan, and the
                // manual submissions recorded as movies: by their intent (S1C), which outlives the
                // receipt, or by the receipt of one made before intents recorded it.
                // S1D: an operator's recovery decisions count for native execution as they do everywhere else.
                var inputs = scopes.Count > 0 ? assessmentInputs ?? NativeInputs(state!, (FlexGet.Api.Execution.ExecutionHistoryStore)ledger!, owner,
                    (ledger as FlexGet.Api.Execution.ExecutionHistoryStore)?.InstallationAuthority() is
                        { Authority: FlexGet.Api.Execution.ExecutionHistoryStore.NativeAuthority } activation ? activation.Boundary : null,
                    executionId, cancellation, sourceLease) : null;
                var histories = new List<EpisodeAcceptanceSnapshot>();
                var scopeIssues = new Dictionary<string, string[]>(StringComparer.Ordinal);
                var bases = new Dictionary<string, string>(StringComparer.Ordinal);
                // The seen, movie and retry history imported with the library (S1C), as the legacy
                // reader would read it, with the native rows added the same way.
                var shared = new List<string>();
                var (seen, failures) = ReadSharedHistory(plan, entries, task, owner, shared, cancellation);
                // The legacy reader's one bound on the rows an evaluation holds (S1C.1): the imported
                // shared rows first, then each series in turn; a series beyond it withholds the task.
                int rows = seen.Count + failures.Count;
                if (rows > LegacyHistoryRowLimit) shared.Add("native-shared-history-over-limit");
                foreach (var rule in scopes)
                {
                    EpisodeAcceptanceSnapshot? history = null;
                    string[] problems;
                    if (identities.Ambiguous.Contains(rule.Name)) problems = ["native-series-identity-ambiguous"];
                    else if (identities.Rows.GetValueOrDefault(rule.Name)?.NativeSeriesId is not { } id || state!.GetSeries(owner, id, cancellation) is not { } series)
                        problems = ["native-series-identity-missing"];
                    else
                    {
                        // Baseline applicability can require source continuity checks. Static management
                        // leaves that to execution, without touching a retired mounted Python library.
                        if (assessment && series.HistoryState == NativeHistoryState.InitializedEmpty)
                        {
                            histories.Add(new(rule.Name, false, true, true, []));
                            scopeIssues[rule.Name] = ["native-history-baseline-not-assessed"];
                            continue;
                        }
                        var unified = UnifiedReleaseHistory.Read(state, inputs!, owner, id, cancellation);
                        history = unified.Snapshot(series, rule.Name);
                        bool sequence = series.Identification == NativeIdentification.Sequence;
                        if (sequence != (rule.Options.IdentifiedBy == SeriesIdentification.Sequence) ||
                            // What was only seen here since is no history that a begin could be left behind by.
                            sequence && history is { BeginIdentifier: not null } && !unified.Releases.Any(release => release.Imported || release.Held) &&
                            rule.Begin is not null && rule.Begin != history.BeginIdentifier)
                            history = null;
                        if (sequence && history is not null)
                        {
                            var source = state.SourceEvidence(owner, id, cancellation);
                            bases[rule.Name] = string.Join('|', id, series.BeginIdentifier, series.HistoryState, source.DigestFormat, source.Digest, source.SourceFingerprint);
                        }
                        problems = history is not null ? []
                            : ["native-history-" + (series.HistoryState is NativeHistoryState.None ? "not-established"
                                : unified.Refusals.FirstOrDefault()?.Code ?? "unsupported")];
                    }
                    if (history is not null && history.Releases.Count > LegacyHistoryRowLimit - rows)
                    {
                        (history, problems) = (null, ["native-history-combined-row-limit"]);
                        if (!shared.Contains(problems[0])) shared.Add(problems[0]);
                    }
                    rows += history?.Releases.Count ?? 0;
                    histories.Add(history ?? new(rule.Name, false, true, true, []));
                    scopeIssues[rule.Name] = problems;
                }
                var remembered = state!.Read(owner);
                bool complete = shared.Count == 0 && (multi || histories.All(h => h.Complete));
                var merged = NativeStateStore.Merge(new SyntheticState("native-state", complete, seen, failures,
                    episodeAcceptance: multi ? null : histories.SingleOrDefault(), seriesHistories: multi ? histories : []),
                    remembered, entries, plan.StateRules, task);
                return new(merged, [.. scopeIssues.Values.SelectMany(p => p).Concat(shared).Distinct()], remembered.Seen.Length + seen.Count,
                    remembered.Failures.Length + failures.Count, histories.Sum(h => h.Releases.Count), shared.Count == 0, scopeIssues, [.. shared]) { SequenceBasis = bases };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                or Microsoft.Data.Sqlite.SqliteException or NativeHistoryOverflowException)
            {
                cancellation.ThrowIfCancellationRequested();
                blockers.Add("native-history-unavailable");
                return null;
            }
        }

        /// <summary>
        /// What native execution reads a series history with (S1B, S1D, S2A): an operator's recovery
        /// decisions, the native execution context, the manual submissions recorded as movies (by
        /// intent, or by the receipt of one made before intents recorded it) and the acquisition
        /// boundary of native authority. The transition reports from the same inputs.
        /// </summary>
        internal static UnifiedInputs NativeInputs(NativeStateStore state, FlexGet.Api.Execution.ExecutionHistoryStore ledger, string owner,
            long? boundary, string? executionId, CancellationToken cancellation, ImportedSources.Lease? sourceLease = null)
        {
            var inputs = UnifiedInputs.Load(state, ledger, owner, cancellation: cancellation);
            var intents = inputs.Evidence.Intents;
            return inputs with
            {
                Resolved = Recovery.ConflictInventory.ApplicableDecisions(ledger, ledger, owner, intents, inputs.Events, cancellation),
                SourceLease = sourceLease,
                ActivationBoundary = boundary,
                Execution = executionId ?? "",
                ManualMovies = ledger.ReplayReceipts(owner).Where(r => r.Origin == "manual")
                    .SelectMany(r => r.Entries.Where(e => e.Manual is { SelectedKind: "Movie", DetectedKind: "Movie" }).Select(e => r.Id + ":" + e.Id))
                    .Concat(intents.Where(i => i is { Kind: "manual", Classification: "movie" }).Select(i => i.ExecutionId + ":" + i.EntryId))
                    .ToHashSet(StringComparer.Ordinal)
            };
        }

        /// <summary>The bound on the history rows one evaluation reads, as the legacy reader has it.</summary>
        private const int LegacyHistoryRowLimit = 4096;

        /// <summary>
        /// Native history issues that only say the history an evaluation needs is not usable now
        /// (S1C.1, S1D): shared history missing or incomplete, and a series whose identity or native
        /// history is unestablished or refused (whatever refused it stays recorded where it is).
        /// </summary>
        private static bool HistoryUnavailable(string issue) =>
            issue is "native-shared-history-over-limit" || issue.StartsWith("native-history-", StringComparison.Ordinal) ||
            issue.StartsWith("native-series-identity-", StringComparison.Ordinal) ||
            issue.StartsWith("native-seen-history-", StringComparison.Ordinal) || issue.StartsWith("native-movie-history-", StringComparison.Ordinal) ||
            issue.StartsWith("native-retry-history-", StringComparison.Ordinal);

        /// <summary>
        /// The imported seen, movie and retry rows that concern these entries (S1C), read as
        /// <see cref="LegacyHistory"/> reads them from the library: the same values, the same record
        /// grouping, scope and order. A fresh installation, which never imported anything, has
        /// none. An installation that imported has them only when that import completed and read
        /// the part a rule needs; otherwise, or when a matched row could not be read, the rule's
        /// family has an issue. Missing history is never read as empty.
        /// </summary>
        private (List<SeenRecord> Seen, List<FailureRecord> Failures) ReadSharedHistory(PreviewPlan plan, IReadOnlyList<RssEntry> entries,
            string task, string owner, List<string> issues, CancellationToken cancellation)
        {
            var rules = plan.StateRules;
            List<SeenRecord> seen = []; List<FailureRecord> failures = [];
            var families = new[] { (rules.Seen, "seen"), (rules.Movies, "movie"), (rules.RetryFailed, "retry") }.Where(f => f.Item1).Select(f => f.Item2).ToArray();
            if (families.Length == 0) return (seen, failures);
            var history = state!.SharedHistory(owner);
            if (history is null)
            {
                // S1D.1: whose ever import it was, an installation that imported is not fresh.
                if (state.AnyImportEvidence())
                    issues.AddRange(families.Select(family => $"native-{family}-history-not-imported"));
                return (seen, failures);
            }
            // S1C.1: published by an import that completed, of the current source; nothing else.
            if (!history.Complete || !history.RunCompleted) { issues.AddRange(families.Select(family => $"native-{family}-history-incomplete")); return (seen, failures); }
            if (!history.Applicable) { issues.AddRange(families.Select(family => $"native-{family}-history-not-applicable")); return (seen, failures); }
            issues.AddRange(families.Where(family => (family == "retry" ? history.FailureState : history.SeenState) != FlexGet.Api.Import.LegacySharedHistory.Imported)
                .Select(family => $"native-{family}-history-unsupported"));
            if (issues.Count > 0) return (seen, failures);
            if (rules.Seen || rules.Movies)
            {
                var looked = (rules.Seen ? rules.SeenFields : []).Concat(rules.Movies ? MovieMetadata.Fields : []).ToHashSet(StringComparer.Ordinal);
                var values = entries.SelectMany(e => e.Fields.Where(p => looked.Contains(p.Key)).Select(p => p.Value))
                    .Where(v => v.Kind is RssValueKind.String or RssValueKind.Integer)
                    .Select(v => v.Text ?? v.Integer!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Where(v => v.Length is > 0 and <= 1024).Distinct().ToArray();
                var byHash = values.GroupBy(NativeStateStore.UrlHash).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                var rows = values.Length > 4096 ? null : state.SharedSeen(owner, byHash.Keys);
                var family = rules.Seen ? "seen" : "movie";
                if (rows is null || rows.Count > NativeStateStore.MaximumSharedMatches) { issues.Add($"native-{family}-history-over-limit"); return (seen, failures); }
                if (rows.Any(row => row.Refusal is not null)) { issues.Add($"native-{family}-history-unsupported"); return (seen, failures); }
                var owners = new Dictionary<long, string>();
                foreach (var row in rows)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!owners.TryGetValue(row.Record!.Value, out var group)) owners[row.Record.Value] = group = "O" + (owners.Count + 1);
                    seen.Add(new("H" + (seen.Count + 1), group, row.Feed is null ? null : row.Feed == task ? rules.Task : "T998", row.Local,
                        row.Field!, byHash[row.ValueHash], NativeStateStore.SharedStamp(row.Added!)));
                }
            }
            if (rules.RetryFailed)
            {
                var keys = entries.Select(e => (e.Title, Url: e.Fields.TryGetValue("original_url", out var u) ? u.Text! : e.Url)).Distinct().ToArray();
                var urls = keys.GroupBy(key => (key.Title, NativeStateStore.UrlHash(key.Url))).ToDictionary(group => group.Key, group => group.First().Url);
                var rows = state.SharedFailures(owner, urls.Keys);
                if (rows.Count > NativeStateStore.MaximumSharedMatches) { issues.Add("native-retry-history-over-limit"); return (seen, failures); }
                if (rows.Any(row => row.Refusal is not null)) { issues.Add("native-retry-history-unsupported"); return (seen, failures); }
                foreach (var row in rows)
                    failures.Add(new("F" + (failures.Count + 1), row.Title, urls[(row.Title, row.UrlHash)], row.Count!.Value,
                        row.RetryAt is { } retry ? NativeStateStore.SharedStamp(retry) : null));
            }
            return (seen, failures);
        }

        /// <summary>
        /// Adds the native state to the legacy history. A native row never replaces a legacy match
        /// and never creates a second match for the same field and value.
        /// </summary>
        private SyntheticState MergeNative(SyntheticState legacy, string owner, IReadOnlyList<RssEntry> entries, PreviewPlan plan,
            string task, List<string> blockers)
        {
            if (state is null) return legacy;
            try { return NativeStateStore.Merge(legacy, state.Read(owner), entries, plan.StateRules, task); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // The legacy history stays authoritative; the native evidence is simply missing.
                blockers.Add("native-state-unavailable");
                return legacy;
            }
        }

        private (MountedSeriesInventory? Inventory, string Provenance) ReadStableFilesystemInventory(PreviewPlan? plan,
            ConfigurationValue? expanded, CancellationToken cancellation)
        {
            if (expanded is null || !expanded.Mapping.ContainsKey("exists_series")) return (null, FilesystemProvenance.NotApplicable);
            if (plan?.FilesystemOptionsSupported != true) return (null, FilesystemProvenance.Unavailable);
            var (disk, provenance) = MountedSeriesInventory.Probe(expanded, configuration, cancellation);
            if (disk is not null)
            {
                var verified = MountedSeriesInventory.Read(expanded, configuration, cancellation);
                // A listing that changed between two readings establishes nothing.
                if (verified is null || !disk.Fingerprint.SequenceEqual(verified.Fingerprint))
                    (disk, provenance) = (null, FilesystemProvenance.Unavailable);
            }
            return (disk, provenance);
        }

        internal static byte[] BoundedFile(string path, int limit)
        {
            using var file = File.OpenRead(path); if (file.Length > limit) throw new SimulationProblem(413, "configuration-size-limit");
            var buffer = new byte[limit + 1]; int total = 0, read;
            while (total <= limit && (read = file.Read(buffer, total, buffer.Length - total)) != 0) total += read;
            if (total > limit) throw new SimulationProblem(413, "configuration-size-limit"); return buffer[..total];
        }
    }

    internal sealed record ExecutionCapture(string Task, SimulationInput CapturedInput, string Fingerprint,
        FlexGet.TemplateCompiler.ConfigurationValue Configuration, IReadOnlyList<FlexGet.Rss.RssEntry> RawEntries, SimulationResult Report, IReadOnlyDictionary<string, CapturedSeriesIdentity> CanonicalSeries,
        IReadOnlyDictionary<string, FlexGet.Api.Execution.ReleaseIdentity> Releases)
    {
        /// <summary>The entries this evaluation's content filter rejected after accepting them.</summary>
        public IReadOnlySet<string> ContentRejected { get; init; } = new HashSet<string>();
        /// <summary>The entries a remembered content rejection set aside.</summary>
        public IReadOnlySet<string> Remembered { get; init; } = new HashSet<string>();
        /// <summary>What each entry is remembered by; empty when the task has no content filter.</summary>
        public IReadOnlyDictionary<string, string> ReleaseKeys { get; init; } = new Dictionary<string, string>();
        public string? TaskDigest { get; init; }
        /// <summary>What the imported history holds as downloaded of each entry's episode.</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<(string Quality, int ProperCount)>> Downloaded { get; init; } =
            new Dictionary<string, IReadOnlyList<(string, int)>>();
        /// <summary>The entries whose series rule takes propers.</summary>
        public IReadOnlySet<string> ProperEntries { get; init; } = new HashSet<string>();
        /// <summary>The series releases that reached, or may have reached, the series stage.</summary>
        public IReadOnlyDictionary<string, CapturedDiscovery> Discoveries { get; init; } = new Dictionary<string, CapturedDiscovery>();
        /// <summary>Configured series nothing was matched against; see RssSimulations.</summary>
        public IReadOnlyList<string>? UnestablishedSeries { get; init; }
        /// <summary>What verifies the number of each release of a sequence series.</summary>
        public IReadOnlyDictionary<string, CapturedSequenceEvidence> SequenceEvidence { get; init; } = new Dictionary<string, CapturedSequenceEvidence>();
        public override string ToString() => "ExecutionCapture";
        /// <summary>Where the filesystem this evaluation read came from (§45.3).</summary>
        public string Filesystem { get; init; } = FilesystemProvenance.Unknown;
    }
    /// <param name="Basis">The series, begin and imported source it was read from; equal while none of them changed.</param>
    /// <param name="BeginOnly">A Python library downloaded nothing of it: at most a begin says where it starts, which no native history verifies.</param>
    /// <param name="Native">Read from native history, which nothing outside this application changes.</param>
    internal sealed record CapturedSequenceEvidence(string Basis, bool BeginOnly, bool Native)
    {
        public override string ToString() => nameof(CapturedSequenceEvidence);
    }

    /// <param name="Unverified">Why the discovery cannot be claimed, or null when it can.</param>
    internal sealed record CapturedDiscovery(int SourceIndex, string? Unverified);
}
