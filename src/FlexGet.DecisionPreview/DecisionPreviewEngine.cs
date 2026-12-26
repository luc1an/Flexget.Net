using System.Text;
using System.Text.RegularExpressions;
using FlexGet.ConfigurationPreview;
using FlexGet.Core.Execution;
using FlexGet.OfflinePipeline;
using FlexGet.Rss;
using FlexGet.StatefulCompatibility;
using FlexGet.TemplateCompiler;
using FlexGet.SeriesParsing;

namespace FlexGet.DecisionPreview
{
    /// <summary>Pure captured-input analysis. No hosts, transports, databases, task runners or effects.</summary>
    public static class DecisionPreviewEngine
    {
        public static DecisionPreviewReport Preview(string yaml, DecisionPreviewRequest request,
            DecisionPreviewLimits? limits = null, CancellationToken cancellation = default)
        {
            limits ??= new(); string taskId = "T0"; bool expansionVerified = false;
            bool configurationAnalyzed = false, inputParsed = false, stateValidated = false, pipelineEvaluated = false;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                // The upper bounds hold one task feed (RssLimits.Feed); the defaults are smaller.
                if (limits.MaxEntries is < 1 or > RssLimits.FeedEntries || limits.MaxInputBytes is < 1 or > RssLimits.FeedBytes ||
                    limits.MaxStateRecords is < 0 or > 4096 || limits.MaxWork is < 1 or > 10_000_000 || limits.MaxTrace is < 1 or > 32768)
                    return Failed(PreviewStatus.InvalidInput, "invalid-limits");
                if (request is null || request.Input is null || request.TaskId is null || !Regex.IsMatch(request.TaskId, "^T[1-9][0-9]{0,2}$") ||
                    request.EvaluationTime.Ticks % 10 != 0 || request.EvaluationTime == default ||
                    request.EarlyFilterOrder is not (null or "seen-first" or "retry-first"))
                    return Failed(PreviewStatus.InvalidInput, "invalid-context");
                var selected = TaskPreviewReader.Select(yaml, request.TaskId, cancellation);
                taskId = request.TaskId; configurationAnalyzed = true;
                if (selected.Expansion.Status != CompilationStatus.Success)
                    return Failed(selected.Expansion.Status == CompilationStatus.LimitExceeded ? PreviewStatus.LimitExceeded : PreviewStatus.Partial,
                        selected.Expansion.Diagnostic switch
                        {
                            CompilationDiagnostic.MissingTemplate => "missing-template-reference",
                            CompilationDiagnostic.MergeConflict => "template-merge-conflict",
                            _ => "template-expansion-failed"
                        });
                expansionVerified = true;
                var template = selected.Report.Tasks.Single(t => t.Id == taskId);
                var plan = ConfigurationAdapter.Build(selected.Expansion.Configuration!, request, cancellation);
                var issues = plan.Issues.ToList();
                if (selected.Report.Diagnostics.Length > 0 && !(request.PreferBestSeriesRelease && TaskPreviewReader.HasOnlyTaskIndependentRootSections(yaml, cancellation)))
                    issues.Add(new("configuration", "root-sections-not-evaluated", "configuration-completeness", true));
                var inputDiagnostics = new List<string>();
                var seeds = new List<PipelineSeed>(); var invalidEntries = new List<EntryDecisionPreview>();
                var movieConflicts = new HashSet<string>(StringComparer.Ordinal);
                if ((request.Input.Entries is null) == (request.Input.Feed is null)) return Failed(PreviewStatus.InvalidInput, "exactly-one-input-required");
                if (request.Input.Feed is { } bytes)
                {
                    if (plan.Issues.Any(issue => issue.Plugin == "rss"))
                        return Tagged(new(2, "FlexGet 3.22.6", taskId, PreviewStatus.Partial, true, false, false,
                            plan.Capabilities, [], plan.Issues, ["rss-configuration-not-applied"]));
                    if (bytes.Length == 0) return Failed(PreviewStatus.InvalidInput, "empty-captured-feed");
                    if (bytes.Length > limits.MaxInputBytes) return Failed(PreviewStatus.LimitExceeded, "captured-input-limit");
                    var parsed = OfflineRssParser.Parse(bytes, plan.Rss, request.IsolateMalformedItems
                        ? RssLimits.Feed with { MaxBytes = limits.MaxInputBytes, MaxEntries = limits.MaxEntries, MaxItems = limits.MaxEntries }
                        : new(MaxBytes: Math.Min(limits.MaxInputBytes, 1_048_576), MaxEntries: limits.MaxEntries, MaxItems: limits.MaxEntries, MaxTextLength: 1024), cancellation);
                    inputDiagnostics.AddRange(parsed.Diagnostics.Select(d => d.Code.ToString()));
                    if (parsed.Status != RssStatus.Success) return Failed(parsed.Status == RssStatus.Cancelled ? PreviewStatus.Cancelled :
                        parsed.Status == RssStatus.LimitExceeded ? PreviewStatus.LimitExceeded : PreviewStatus.InvalidInput, "captured-feed-unsupported");
                    foreach (var rss in parsed.Entries)
                    {
                        // The position in the feed, which an unusable item holds too.
                        var id = "E" + rss.Id;
                        if (rss.Defect is { } defect)
                        {
                            invalidEntries.Add(new(id, PreviewDecision.Unsupported, PreviewDecision.Undecided, true, null,
                                [new("captured-input", "Input", 128, defect, null, null, false, false, true, [])], [],
                                [new("captured-input", defect, "captured-metadata", true)]));
                            continue;
                        }
                        // Long descriptive text takes no part in any decision and is left out of
                        // the evaluation whole; it is never cut.
                        var fields = rss.Fields.Where(p => !(request.IsolateMalformedItems && OfflineRssParser.Descriptive(p.Key) && p.Value.Text?.Length > 1024))
                            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                        if (!ApplyMovieIdentity(id, fields)) return Failed(PreviewStatus.InvalidInput, "invalid-movie-metadata");
                        seeds.Add(new(id, new(rss.Id, fields), ContentFiles: request.AcquiredContentFiles?.GetValueOrDefault(id),
                            RememberedRejection: request.RememberedEntries?.Contains(id) == true));
                    }
                }
                else
                {
                    if (request.Input.Entries!.Count > limits.MaxEntries) return Failed(PreviewStatus.LimitExceeded, "entry-limit");
                    int totalBytes = 0;
                    foreach (var item in request.Input.Entries)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var id = "E" + (seeds.Count + invalidEntries.Count + 1);
                        if (item is null) return Failed(PreviewStatus.InvalidInput, "invalid-captured-entry");
                        var values = new[] { item.Title, item.Url, item.Quality, item.OriginalUrl, item.OriginalTitle }.Concat(item.Files ?? []).Concat(item.Metadata.SelectMany(p => new[] { p.Key, p.Value?.Text }));
                        foreach (var text in values.Where(v => v is not null))
                        {
                            if (text!.Length > 1024) return Failed(PreviewStatus.LimitExceeded, "captured-text-limit");
                            totalBytes += Encoding.UTF8.GetByteCount(text);
                            if (totalBytes > limits.MaxInputBytes) return Failed(PreviewStatus.LimitExceeded, "captured-input-limit");
                        }
                        string? code = string.IsNullOrEmpty(item.Title) ? "missing-title" : string.IsNullOrEmpty(item.Url) ? "missing-url" : null;
                        if (item.InitialDecision is not (EntryState.Undecided or EntryState.Accepted or EntryState.Rejected) ||
                            item.Metadata.Count > 64 || item.Files?.Count > 128) return Failed(PreviewStatus.InvalidInput, "invalid-captured-entry");
                        if (code is not null)
                        {
                            invalidEntries.Add(new(id, PreviewDecision.Unsupported, PreviewDecision.Undecided, true, null,
                                [new("captured-input", "Input", 128, code, null, null, false, false, true, [])], [],
                                [new("captured-input", code, "captured-metadata", true)]));
                            continue;
                        }
                        var fields = new Dictionary<string, RssValue>(StringComparer.Ordinal)
                        { ["title"] = new(item.Title!), ["url"] = new(item.Url!), ["original_title"] = new(item.OriginalTitle ?? item.Title!), ["original_url"] = new(item.OriginalUrl ?? item.Url!) };
                        if (item.Quality is not null) fields.Add("quality", new(item.Quality));
                        foreach (var (key, value) in item.Metadata)
                        {
                            if (!Regex.IsMatch(key, "^[a-z][a-z0-9_]{0,63}$") || key is "title" or "url" or "quality" or "original_title" or "original_url" or "series_parser" or "content_files" or "immortal" || value is null)
                                return Failed(PreviewStatus.InvalidInput, "unsupported-captured-field");
                            fields.Add(key, value.Kind switch
                            {
                                AtomKind.Text => new RssValue(value.Text!),
                                AtomKind.Integer => new RssValue(value.Integer),
                                _ => throw new InvalidDataException()
                            });
                        }
                        if (!ApplyMovieIdentity(id, fields)) return Failed(PreviewStatus.InvalidInput, "invalid-movie-metadata");
                        seeds.Add(new(id, new(seeds.Count + 1, fields), item.InitialDecision, item.Immortal, item.Files));
                    }
                }
                inputParsed = true;
                StatefulContext? state = null;
                if (request.State is { } snapshot)
                {
                    if (snapshot.Seen.Count + snapshot.Failures.Count + snapshot.Existing.Count + snapshot.Releases.Count + snapshot.Episodes.Count + (snapshot.EpisodeAcceptance?.Releases.Count ?? 0) + snapshot.SeriesHistories.Sum(h => h.Releases.Count) > limits.MaxStateRecords)
                        return Failed(PreviewStatus.LimitExceeded, "state-record-limit");
                    if (snapshot.SeriesHistories.Any(h => !plan.Pipeline.SeriesRules.Any(r => r.Name == h.SeriesName)) ||
                        snapshot.EpisodeAcceptance is { } legacy && snapshot.SeriesHistories.Any(h => h.SeriesName == legacy.SeriesName))
                        return Failed(PreviewStatus.InvalidInput, "unconfigured-or-duplicate-series-history");
                    if (snapshot.Existing.Count > 0 || snapshot.Releases.Count > 0) return Failed(PreviewStatus.InvalidInput, "unsupported-state-section");
                    if (snapshot.Episodes.Count > 0) return Failed(PreviewStatus.Partial, "episode-history-not-wired-to-task-pipeline");
                    if ((snapshot.EpisodeAcceptance is not null || snapshot.SeriesHistories.Count > 0) && plan.Pipeline.EpisodeAcceptance is null && plan.Pipeline.SeriesRules.Count == 0)
                        return Failed(PreviewStatus.Partial, "episode-acceptance-configuration-required");
                    if (snapshot.Seen.Any(record => record is null || record.Field is null || record.Added is null) ||
                        snapshot.Failures.Any(record => record is null || record.Title is null || record.OriginalUrl is null))
                        return Failed(PreviewStatus.InvalidInput, "complete-synthetic-records-required");
                    if (snapshot.Seen.Any(record => record.Task is not null && !Regex.IsMatch(record.Task, "^T[1-9][0-9]{0,2}$")))
                        return Failed(PreviewStatus.InvalidInput, "opaque-state-task-ids-required");
                    var validated = SyntheticStateEvaluator.Evaluate(StatePlugin.Validate, plan.StateRules, snapshot, [], request.EvaluationTime,
                        new(MaxRecords: limits.MaxStateRecords, MaxWork: limits.MaxWork, MaxTrace: limits.MaxTrace), cancellation);
                    if (validated.Status is StateStatus.InvalidInput or StateStatus.Unsupported) return Failed(PreviewStatus.InvalidInput, "invalid-synthetic-state");
                    if (validated.Status is StateStatus.Cancelled or StateStatus.LimitExceeded) return Failed(validated.Status == StateStatus.Cancelled ? PreviewStatus.Cancelled : PreviewStatus.LimitExceeded, "state-validation-stopped");
                    stateValidated = validated.Status == StateStatus.Completed;
                    if (validated.Status == StateStatus.Completed && !plan.MetadataBlocked && !issues.Any(i => i.Plugin is "seen" or "seen_movies" or "retry_failed" || i.Code.Contains("order", StringComparison.Ordinal)))
                        state = new(plan.StateRules, snapshot, request.EvaluationTime, limits: new(MaxRecords: limits.MaxStateRecords,
                            MaxEntries: limits.MaxEntries, MaxWork: limits.MaxWork, MaxTrace: limits.MaxTrace));
                }
                if (plan.StateRequired && state is null)
                    issues.Add(new("state", request.State?.Complete == true ? "state-context-blocked" : "complete-synthetic-state-required", "synthetic-state", true));
                var result = OfflineTaskPipeline.Run([new("capture", Entries: seeds)], plan.Pipeline,
                    DateOnly.FromDateTime(request.EvaluationTime.UtcDateTime), new(MaxEntries: limits.MaxEntries, MaxBytes: limits.MaxInputBytes,
                        MaxOperations: limits.MaxWork, MaxTrace: limits.MaxTrace), cancellation, state, request.Parser,
                    // The pipeline numbers what it was given; the caller knows entries by position.
                    request.CandidateParser is { } candidates
                        ? (ordinal, title, name, options, parseLimits, token) => candidates(
                            int.Parse(seeds[ordinal - 1].Id.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture), title, name, options, parseLimits, token)
                        : null);
                if (result.Status is PipelineStatus.Cancelled or PipelineStatus.LimitExceeded)
                    return Failed(result.Status == PipelineStatus.Cancelled ? PreviewStatus.Cancelled : PreviewStatus.LimitExceeded, "evaluation-stopped");
                if (result.Status is not (PipelineStatus.Completed or PipelineStatus.RerunRequired))
                {
                    var issue = new PreviewIssue("pipeline", result.Status == PipelineStatus.UnevaluableState ? "ambiguous-or-missing-state" : "offline-subset-unsupported", "offline-capability", true);
                    var status = result.Status == PipelineStatus.UnevaluableState ? PreviewDecision.Blocked : PreviewDecision.Unsupported;
                    return Tagged(new(2, "FlexGet 3.22.6", taskId, PreviewStatus.Partial, true, false, false, plan.Capabilities,
                        seeds.Select(seed => new EntryDecisionPreview(seed.Id, status, Decision(seed.InitialDecision), true, null,
                            [new("pipeline", "Compatibility", 0, issue.Code, null, null, false, false, true, [])], [], [issue]))
                            .Concat(invalidEntries).OrderBy(entry => int.Parse(entry.EntryId[1..], System.Globalization.CultureInfo.InvariantCulture)).ToArray(),
                        issues.Append(issue).ToArray(), inputDiagnostics.AsReadOnly()));
                }
                pipelineEvaluated = true;
                var output = result.Entries.Select(entry => Project(entry, seeds[entry.Ordinal - 1])).Concat(invalidEntries)
                    .OrderBy(e => int.Parse(e.EntryId[1..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                cancellation.ThrowIfCancellationRequested();
                return Tagged(new(2, "FlexGet 3.22.6", taskId, issues.Any(i => i.BlocksDecision) || output.Any(entry => entry.Blockers.Count > 0) || invalidEntries.Count > 0 ? PreviewStatus.Partial : PreviewStatus.Completed,
                    true, false, false, plan.Capabilities, Array.AsReadOnly(output), issues.AsReadOnly(), inputDiagnostics.AsReadOnly()));

                // Validate syntax and merge independent assertions, without inferring provider
                // equivalence. An explicit conflict remains unresolved and blocks this candidate.
                bool ApplyMovieIdentity(string id, Dictionary<string, RssValue> fields)
                {
                    foreach (var field in MovieFields)
                        if (fields.TryGetValue(field, out var value) && !ValidMovieId(field, Identifier(value))) fields.Remove(field);
                    if (request.MovieIdentityConflicts?.Contains(id) == true) return Conflict();
                    if (request.MovieIds?.GetValueOrDefault(id) is not { } movieIds) return true;
                    if (movieIds.Count > 3 || movieIds.Any(p => p.Key is not ("imdb_id" or "tmdb_id" or "trakt_movie_id") ||
                        p.Value is null || !ValidMovieId(p.Key, p.Value))) return false;
                    foreach (var pair in movieIds)
                        if (fields.TryGetValue(pair.Key, out var own) && Identifier(own) != pair.Value)
                        {
                            return Conflict();
                        }
                    foreach (var pair in movieIds)
                        if (!fields.ContainsKey(pair.Key)) fields[pair.Key] = new RssValue(pair.Value);
                    return true;

                    bool Conflict()
                    {
                        movieConflicts.Add(id);
                        foreach (var field in MovieFields) fields.Remove(field);
                        return true;
                    }
                }
                EntryDecisionPreview Project(OfflineEntry entry, PipelineSeed seed)
                {
                    var observed = Decision(entry.State);
                    // Existence only inspects accepted entries; a prior rejection is independent of that late blocker.
                    var entryIssues = issues.Where(i => i.BlocksDecision && !(observed == PreviewDecision.Rejected && i.Plugin == "exists_series" &&
                        (!request.PreferBestSeriesRelease || plan.FilesystemOptionsSupported && entry.SeriesAssessment?.PreviewRankingPolicy != true))).ToList();
                    if (movieConflicts.Contains(seed.Id))
                        entryIssues.Add(new("movie-metadata", "conflicting-movie-identifiers", "unresolved-identity", true));
                    if (entry.Series?.Status == SeriesParseStatus.OperationLimit)
                        entryIssues.Add(new("series", "series-timeout", "candidate-parser", true));
                    else if (entry.Series?.Status is SeriesParseStatus.UnsupportedInput or SeriesParseStatus.InputLimit)
                        entryIssues.Add(new("series", "series-unidentified", "candidate-parser", true));
                    if (CandidateSupport.Code(entry.Reason) is { } unsupported)
                        entryIssues.Add(new("series", unsupported, CandidateSupport.Dependency, true));
                    if (entry.Reason == PipelineReason.SeriesHistoryUnavailable)
                        entryIssues.Add(new("series", "series-history-unavailable", "series-history", true));
                    var blockers = entryIssues.ToArray();
                    // Python completes output for the current pass before a content-filter
                    // rerun. Execution may finalize that fully evaluated pass, without
                    // claiming the deferred rerun or remember/learn actions were performed.
                    bool currentPassComplete = request.FinalizeCurrentExecutionPass &&
                        result.Status == PipelineStatus.RerunRequired && result.Deferred.Count > 0 &&
                        result.Deferred.All(d => d.Kind is DeferredKind.TaskRerun or DeferredKind.RememberRejection) &&
                        (result.Stateful?.Proposals.Count ?? 0) == 0 &&
                        !result.Trace.Any(t => (t.Kind is PipelineEventKind.DeferredRemember or PipelineEventKind.DeferredRerun) && t.Stage != PipelineStage.ContentModify) &&
                        (observed != PreviewDecision.Accepted || plan.Pipeline.Content is not { Strict: true } || seed.ContentFiles is not null);
                    bool provisional = blockers.Length > 0 || !entry.IsFinal && !currentPassComplete;
                    var decision = blockers.Length == 0 ? observed : blockers.Any(i => i.Code is "unsupported-plugin" or "unsupported-plugin-configuration") ? PreviewDecision.Unsupported : PreviewDecision.Blocked;
                    var evidence = new List<DecisionEvidence> { new("template", "Prepare", 257, "template-expanded", null, null, true, true, false, template.AppliedTemplateIds) };
                    var current = Decision(seed.InitialDecision);
                    if (request.Input.Feed is not null)
                        evidence.Add(new("rss", "Input", 128, "captured-feed-decoded", PreviewDecision.Undecided, PreviewDecision.Undecided, true, true, provisional, []));
                    evidence.Add(new("captured-input", "Input", 128, seed.InitialDecision == EntryState.Undecided ? "captured-metadata" : "explicit-prior-decision",
                        null, current, true, true, provisional, []));
                    var stageEvents = result.Trace.Select((e, index) => (e, index)).Where(pair => pair.e.Kind == PipelineEventKind.Stage).ToArray();
                    foreach (var (stage, index) in stageEvents)
                    {
                        var binding = Binding(stage.Stage);
                        if (binding is null) continue;
                        var (plugin, phase, priority) = binding.Value;
                        if (!plan.Capabilities.Any(c => c.Plugin == plugin && c.SchemaSupported)) continue;
                        bool configured = plugin switch
                        {
                            "quality" => plan.Pipeline.Requirements.Count > 0,
                            "series" => plan.Pipeline.SeriesName is not null || plan.Pipeline.SeriesRules.Count > 0,
                            "content_filter" => plan.Pipeline.Content is not null,
                            "seen" => state?.Rules.Seen == true,
                            "retry_failed" => state?.Rules.RetryFailed == true,
                            "seen_movies" => state?.Rules.Movies == true,
                            "crossmatch" => plan.Pipeline.ImdbWatchlistIds is not null,
                            _ => plan.Pipeline.MetadataQuality
                        };
                        bool eligible = plugin == "content_filter" ? current == PreviewDecision.Accepted : current is PreviewDecision.Accepted or PreviewDecision.Undecided;
                        bool ran = configured && eligible && !plan.MetadataBlocked;
                        var events = result.Trace.Skip(index + 1).TakeWhile(e => e.Kind != PipelineEventKind.Stage).Where(e => e.Entry == entry.Ordinal).ToArray();
                        var changed = events.LastOrDefault(e => e.After is not null);
                        var after = changed?.After is { } next ? Decision(next) : current;
                        string code = !ran ? "not-evaluated" : "evaluated-no-decision";
                        var batch = result.Stateful?.Batches.FirstOrDefault(b => StateName(b.Plugin) == plugin);
                        var stateDecision = batch?.Result.Decisions.FirstOrDefault(d => d.EntryId == "entry-" + entry.Ordinal);
                        if (ran && stateDecision is not null) { after = Decision(stateDecision.After); code = "state-" + stateDecision.Reason; }
                        else if (ran && plugin == "series" && entry.Series?.Status == SeriesParseStatus.OperationLimit && stage.Stage == PipelineStage.MetadataSeries)
                            code = "series-timeout";
                        else if (ran && plugin == "series" && entry.Series?.Status is SeriesParseStatus.UnsupportedInput or SeriesParseStatus.InputLimit && stage.Stage == PipelineStage.MetadataSeries)
                            code = "series-unidentified";
                        else if (ran && changed is not null) code = changed.Reason.ToString();
                        else if (ran && plugin == "crossmatch") code = entry.Metadata.Fields.ContainsKey("imdb_id") ? "imdb-watchlist-no-match" : "imdb-watchlist-id-missing";
                        else if (ran && plugin == "series")
                        {
                            if (entry.Series?.Status == SeriesParseStatus.OperationLimit)
                                code = "series-timeout";
                            else if (entry.Series?.Status is SeriesParseStatus.UnsupportedInput or SeriesParseStatus.InputLimit)
                                code = "series-unidentified";
                            else
                                code = entry.Series?.Value is null ? "series-unmatched" : stage.Stage == PipelineStage.SeriesHistory
                                    ? "single-episode-acceptance-evaluated" : "series-identified-no-acceptance";
                        }
                        var evaluatedRules = new List<string>();
                        if (plugin == "quality" && ran && entry.EffectiveQuality is { } value)
                            for (int rule = 0; rule < plan.Pipeline.Requirements.Count; rule++)
                            {
                                evaluatedRules.Add(plan.QualityRuleIds[rule]);
                                if (plan.Pipeline.Requirements[rule].Allows(value)) break;
                            }
                        bool skippedContent = ran && plugin == "content_filter" && plan.Pipeline.Content is { Strict: false } && seed.ContentFiles is null;
                        if (skippedContent) code = request.DeferContentUntilAcquisition ? "deferred-content-until-acquisition" : "skipped-missing-content-files";
                        evidence.Add(new(plugin, phase, priority, code, current, after, ran, configured && !skippedContent, provisional, evaluatedRules.AsReadOnly()));
                        current = after;
                    }
                    if (state is null)
                        foreach (var capability in plan.Capabilities.Where(c => c.SyntheticStateSupported && c.SchemaSupported &&
                            (c.Plugin == "seen" ? plan.StateRules.Seen : c.Plugin == "retry_failed" ? plan.StateRules.RetryFailed : plan.StateRules.Movies)))
                            evidence.Add(new(capability.Plugin, capability.Phase, capability.Priority, "state-context-unavailable", null, null, false, false, true, []));
                    foreach (var issue in blockers)
                        evidence.Add(new(issue.Plugin, "Compatibility", 0, issue.Code, null, null, false, false, true, []));
                    if (currentPassComplete)
                        evidence.Add(new("content_filter", "Modify", 150, "current-pass-complete-rerun-not-executed", observed, observed, true, true, provisional, []));
                    var actions = new List<PotentialAction>();
                    var condition = observed == PreviewDecision.Accepted ? "IfDecisionRemainsAccepted" : "IfLaterAccepted";
                    if (plan.Download) actions.Add(new("Download", "Disabled", "DeclaredEffectOnly"));
                    if (plan.Notify) actions.Add(new("Notification", "Disabled", "DeclaredEffectOnly"));
                    if (plan.StateRules.Seen || plan.StateRules.Movies) actions.Add(new("HistoryLearning", "Disabled", condition));
                    if (plan.StateRules.RetryFailed) actions.Add(new("FailureTracking", "Disabled", "IfHypotheticalPostInputFailure"));
                    foreach (var deferred in result.Deferred.Where(d => d.Entry == entry.Ordinal))
                        actions.Add(new(deferred.Kind == DeferredKind.TaskRerun ? "Rerun" : "RememberRejection", "Disabled", "ObservedDeferredRequest"));
                    return new(entry.Id, decision, observed, provisional, entry.Series is null ? null : entry.Series.Value is not null,
                        evidence.AsReadOnly(), actions.AsReadOnly(), Array.AsReadOnly(blockers))
                    {
                        SeriesAssessment = entry.SeriesAssessment,
                        ReachedSeriesFilter = entry.ReachedSeriesFilter,
                        Release = entry.Series?.Value is { } identity
                            ? new(identity.IdType, identity.PackIdentifier, identity.Season, identity.Episode, identity.Episodes,
                                identity.SeasonPack, identity.Special, entry.EffectiveQuality?.Name, identity.ProperCount)
                            : null
                    };
                }
            }
            catch (OperationCanceledException) { return Failed(PreviewStatus.Cancelled, "cancelled"); }
            catch { return Failed(PreviewStatus.InvalidInput, "invalid-preview-input"); }

            DecisionPreviewReport Tagged(DecisionPreviewReport report) => report with
            { Progress = new(configurationAnalyzed, inputParsed, request?.State is not null, stateValidated, pipelineEvaluated) };
            DecisionPreviewReport Failed(PreviewStatus status, string code) => Tagged(new(2, "FlexGet 3.22.6", taskId, status,
                expansionVerified, false, false, [], [], [new("preview", code, "explicit-local-input", true)], []));
        }

        internal static object Normalization(string yaml, DecisionPreviewRequest request)
        {
            var selected = TaskPreviewReader.Select(yaml, request.TaskId, default);
            var plan = ConfigurationAdapter.Build(selected.Expansion.Configuration!, request, default);
            var state = plan.StateRules;
            return new
            {
                seen = state.Seen,
                local = state.LocalSeen,
                seenFields = state.SeenFields,
                retry = state.RetryFailed,
                maxRetries = state.MaxRetries,
                retrySeconds = state.RetrySeconds,
                exponential = state.ExponentialBackoff,
                movies = state.Movies,
                strictMovies = state.StrictMovies,
                localMovies = state.LocalMovies
            };
        }

        private static readonly string[] MovieFields = ["imdb_id", "tmdb_id", "trakt_movie_id"];
        // The identifier formats of the movie identity fields, shared by both preview inputs.
        private static bool ValidMovieId(string key, string? value) => MovieIdentifiers.IsValid(key, value);
        private static string? Identifier(RssValue value) => value.Text ?? value.Integer?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        private static PreviewDecision Decision(EntryState state) => state switch
        { EntryState.Accepted => PreviewDecision.Accepted, EntryState.Rejected => PreviewDecision.Rejected, EntryState.Undecided => PreviewDecision.Undecided, _ => PreviewDecision.Unsupported };
        private static string? StateName(StatePlugin plugin) => plugin switch
        { StatePlugin.Seen => "seen", StatePlugin.RetryFailed => "retry_failed", StatePlugin.SeenMovies => "seen_movies", _ => null };
        private static (string Plugin, string Phase, int Priority)? Binding(PipelineStage stage) => stage switch
        {
            PipelineStage.MetadataQuality => ("metainfo_quality", "Metainfo", 127),
            PipelineStage.MetadataSeries => ("series", "Metainfo", 125),
            PipelineStage.SeenFilter => ("seen", "Filter", 255),
            PipelineStage.RetryFilter => ("retry_failed", "Filter", 255),
            PipelineStage.SeriesHistory => ("series", "Filter", 128),
            PipelineStage.QualityFilter => ("quality", "Filter", 175),
            PipelineStage.SeenMovies => ("seen_movies", "Filter", -255),
            PipelineStage.ImdbWatchlist => ("crossmatch", "Filter", 128),
            PipelineStage.ContentModify => ("content_filter", "Modify", 150),
            _ => null
        };
    }
}
