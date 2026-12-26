using System;
using System.Globalization;
using System.Threading;
using FlexGet.Core.Execution;
using FlexGet.Quality;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;

namespace FlexGet.OfflinePipeline
{
    /// <summary>Fixed offline composition; no external effects.</summary>
    public static class OfflineTaskPipeline
    {
        /// <summary>
        /// A plain ASCII title used to test whether a configuration itself can be parsed.
        /// It is never matched against a candidate and never reaches a decision.
        /// </summary>
        private const string ReferenceTitle = "Flexget.Reference.Title";

        public static PipelineResult Run(IReadOnlyList<PipelineFeed> feeds, CompiledPipeline configuration,
            DateOnly referenceDate, PipelineLimits? limits = null, CancellationToken cancellation = default, StatefulContext? stateful = null,
            Func<string?, string?, SeriesParseOptions?, SeriesParseLimits?, CancellationToken, SeriesParseResult>? parser = null, SeriesCandidateParser? candidateParser = null)
        {
            limits ??= new();
            var trace = new List<PipelineEvent>(); var deferred = new List<DeferredRequest>();
            var entries = new List<RuntimeEntry>(); var stage = PipelineStage.Prepare; int work = 0;
            var batches = new List<StatefulBatch>(); var proposals = new List<OrderedProposal>();
            int stateWork = 0, stateTrace = 0; StateResult? lastState = null;
            try
            {
                if (limits.MaxFeeds is < 1 or > 32 || limits.MaxEntries is < 1 or > 1024 || limits.MaxBytes is < 1 or > 8388608 ||
                    limits.MaxTextLength is < 1 or > 4096 || limits.MaxFiles is < 1 or > 512 || limits.MaxOperations is < 1 or > 10000000 || limits.MaxTrace is < 1 or > 32768)
                    return new(PipelineStatus.InvalidInput, Array.AsReadOnly(Array.Empty<OfflineEntry>()), Array.AsReadOnly(Array.Empty<PipelineEvent>()), Array.AsReadOnly(Array.Empty<DeferredRequest>()));
                Step();
                if (feeds is null || configuration is null || feeds.Count > limits.MaxFeeds) throw new Stop(PipelineStatus.InvalidInput);
                if (stateful is not null && (stateful.Rules is null || stateful.State is null || referenceDate != DateOnly.FromDateTime(stateful.Clock.UtcDateTime) ||
                    stateful.Rules.SeriesDate && configuration.SeriesName is null || stateful.OutputFailureObservations.Count > limits.MaxEntries ||
                    stateful.OutputFailureObservations.Distinct(StringComparer.Ordinal).Count() != stateful.OutputFailureObservations.Count)) throw new Stop(PipelineStatus.InvalidInput);
                var supplied = feeds.ToArray();
                Record(PipelineEventKind.Stage);
                stage = PipelineStage.Input; Record(PipelineEventKind.Stage);
                var feedIds = new HashSet<string>(StringComparer.Ordinal); int bytes = 0;
                foreach (var feed in supplied)
                {
                    Step();
                    if (feed is null || !Id(feed.Id) || !feedIds.Add(feed.Id)) throw new Stop(PipelineStatus.InvalidInput);
                    if (feed.Entries is not null && (!feed.Bytes.IsEmpty || feed.Options is not null)) throw new Stop(PipelineStatus.InvalidInput);
                    PipelineSeed[] seeds;
                    if (feed.Entries is { } source)
                    {
                        if (source.Count > limits.MaxEntries) throw new Stop(PipelineStatus.LimitExceeded);
                        seeds = source.ToArray();
                    }
                    else
                    {
                        if (feed.Bytes.Length > limits.MaxBytes - bytes) throw new Stop(PipelineStatus.LimitExceeded);
                        bytes += feed.Bytes.Length;
                        var rss = OfflineRssParser.Parse(feed.Bytes.Span, feed.Options,
                            new(MaxBytes: Math.Min(limits.MaxBytes, 1048576), MaxEntries: limits.MaxEntries, MaxItems: limits.MaxEntries, MaxTextLength: limits.MaxTextLength), cancellation);
                        if (rss.Status != RssStatus.Success) throw new Stop(rss.Status switch
                        { RssStatus.Cancelled => PipelineStatus.Cancelled, RssStatus.LimitExceeded => PipelineStatus.LimitExceeded, _ => PipelineStatus.Unsupported });
                        seeds = rss.Entries.Select(e => new PipelineSeed("entry-" + e.Id, e)).ToArray();
                    }
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var seed in seeds)
                    {
                        Step();
                        if (entries.Count >= limits.MaxEntries) throw new Stop(PipelineStatus.LimitExceeded);
                        if (seed is null || !Id(seed.Id) || !ids.Add(seed.Id) || seed.Metadata is null || !Enum.IsDefined(seed.InitialDecision)) throw new Stop(PipelineStatus.InvalidInput);
                        if (seed.Metadata.Fields.Keys.Any(k => k is "series_parser" or "immortal" or "content_files")) throw new Stop(PipelineStatus.Unsupported);
                        if (new[] { "title", "url", "original_title", "original_url" }.Any(k => seed.Metadata.Fields.TryGetValue(k, out var v) && v.Kind != RssValueKind.String)) throw new Stop(PipelineStatus.Unsupported);
                        foreach (var field in seed.Metadata.Fields)
                        {
                            Text(field.Key);
                            if (field.Value.Text is { } text) Text(text);
                            foreach (string value in field.Value.Strings) Text(value);
                        }
                        if (seed.Metadata.Fields.TryGetValue("quality", out var q) && q.Kind != RssValueKind.String) throw new Stop(PipelineStatus.Unsupported);
                        string[]? files = null;
                        if (seed.ContentFiles is { } suppliedFiles)
                        {
                            if (suppliedFiles.Count > limits.MaxFiles) throw new Stop(PipelineStatus.LimitExceeded);
                            files = suppliedFiles.ToArray();
                            // Any well formed text is a file name; nothing is normalized.
                            foreach (string file in files) { Text(file); if (!WellFormed(file)) throw new Stop(PipelineStatus.Unsupported); }
                        }
                        var state = new Entry("offline-synthetic-decision");
                        state.SetField("immortal", seed.Immortal);
                        if (seed.InitialDecision == EntryState.Accepted) state.Accept();
                        else if (seed.InitialDecision == EntryState.Rejected) state.Reject();
                        else if (seed.InitialDecision == EntryState.Failed) state.Fail();
                        var entry = new RuntimeEntry(entries.Count + 1, feed.Id, seed.Id, seed.Metadata, state, files,
                            q?.Text, state.State == EntryState.Undecided ? PipelineReason.None : PipelineReason.SeedDecision)
                        { Remembered = seed.RememberedRejection };
                        entries.Add(entry); Record(PipelineEventKind.EntryCreated, entry.Number);
                    }
                }
                if (stateful is not null) { stage = PipelineStage.StateInput; StateStage(StatePlugin.Validate); }
                stage = PipelineStage.MetadataQuality; Record(PipelineEventKind.Stage);
                foreach (var e in Active())
                {
                    Step();
                    // Builtin 127: explicit strings eager, otherwise title remains lazy until needed.
                    if (configuration.MetadataQuality)
                    {
                        if (e.Explicit is not null) EnsureQuality(e);
                        else e.Origin = QualityOrigin.PendingTitle;
                    }
                }
                stage = PipelineStage.MetadataSeries; Record(PipelineEventKind.Stage);
                if (configuration.SeriesName is { } name)
                    foreach (var e in Active())
                    {
                        Step();
                        var parsed = (candidateParser?.Invoke(e.Number, e.Rss.Title, name, configuration.SeriesOptions! with { ReferenceDate = referenceDate }, null, cancellation) ?? parser?.Invoke(e.Rss.Title, name, configuration.SeriesOptions! with { ReferenceDate = referenceDate }, null, cancellation) ?? OfflineSeriesParser.Parse(e.Rss.Title, name, configuration.SeriesOptions! with { ReferenceDate = referenceDate }, null, cancellation));
                        e.Series = parsed;
                        if (parsed.Status == SeriesParseStatus.OperationLimit)
                        {
                            Timeout(e);
                            continue;
                        }
                        if (parsed.Status is not (SeriesParseStatus.Success or SeriesParseStatus.NoMatch))
                        {
                            if (ScopedToCandidate(e.Number, parsed, name, configuration.SeriesOptions! with { ReferenceDate = referenceDate }))
                            {
                                Unidentified(e);
                                Record(PipelineEventKind.SeriesUnmatched, e.Number);
                                continue;
                            }
                            throw new Stop(parsed.Status == SeriesParseStatus.Cancelled ? PipelineStatus.Cancelled : PipelineStatus.Unsupported);
                        }
                        if (parsed.Value is not { } value) { Record(PipelineEventKind.SeriesUnmatched, e.Number); continue; }
                        if (configuration.MetadataQuality || e.Explicit is not null) EnsureQuality(e);
                        if (e.Effective is not null && !e.Effective.Equals(value.Quality)) Record(PipelineEventKind.QualityConflict, e.Number);
                        e.Effective = value.Quality; e.Origin = QualityOrigin.SeriesParser;
                        Record(PipelineEventKind.SeriesMatched, e.Number);
                    }
                if (configuration.SeriesRules.Count > 0)
                    foreach (var e in Active())
                    {
                        e.Assessment = new("unmatched", "not-subscribed", "not-ranked", "not-required");
                        for (int r = 0; r < configuration.SeriesRules.Count; r++)
                        {
                            Step(); var rule = configuration.SeriesRules[r];
                            var parsed = (candidateParser?.Invoke(e.Number, e.Rss.Title, rule.Name, rule.Options with { ReferenceDate = referenceDate }, null, cancellation) ?? parser?.Invoke(e.Rss.Title, rule.Name, rule.Options with { ReferenceDate = referenceDate }, null, cancellation) ?? OfflineSeriesParser.Parse(e.Rss.Title, rule.Name, rule.Options with { ReferenceDate = referenceDate }, null, cancellation));
                            if (parsed.Status == SeriesParseStatus.OperationLimit)
                            {
                                e.Series = parsed;
                                Timeout(e);
                                break;
                            }
                            if (parsed.Status is not (SeriesParseStatus.Success or SeriesParseStatus.NoMatch))
                            {
                                // A candidate that cannot be identified is scoped to that candidate:
                                // it is rejected on its own and the run continues for every other
                                // candidate. A configuration that cannot be parsed stops the run.
                                if (ScopedToCandidate(e.Number, parsed, rule.Name, rule.Options with { ReferenceDate = referenceDate }))
                                {
                                    e.Series = parsed;
                                    Unidentified(e);
                                    break;
                                }
                                throw new Stop(parsed.Status == SeriesParseStatus.Cancelled ? PipelineStatus.Cancelled : PipelineStatus.Unsupported);
                            }
                            if (parsed.Value is not { } identity) continue;
                            e.Series = parsed; e.Rule = rule;
                            e.Assessment = new("matched", rule.Acceptance is null ? "parse-only" : "pending", "not-ranked", "not-evaluated", "S" + (r + 1));
                            if (configuration.MetadataQuality || e.Explicit is not null) EnsureQuality(e);
                            if (e.Effective is not null && !e.Effective.Equals(identity.Quality)) Record(PipelineEventKind.QualityConflict, e.Number);
                            e.Effective = identity.Quality; e.Origin = QualityOrigin.SeriesParser;
                            Record(PipelineEventKind.SeriesMatched, e.Number); break;
                        }
                            if (e.Rule is null && e.Series?.Status != SeriesParseStatus.OperationLimit)
                                Record(PipelineEventKind.SeriesUnmatched, e.Number);
                    }
                // A release the content filter rejected before is set aside ahead of every
                // filter, where pinned FlexGet's remember_rejected runs.
                foreach (var e in Active().Where(e => e.Remembered).ToArray())
                    Reject(e, PipelineReason.RememberedRejection);
                if (stateful is not null)
                    foreach (var plugin in stateful.Rules.EarlyOrder == "seen-first" ? new[] { StatePlugin.Seen, StatePlugin.RetryFailed } : [StatePlugin.RetryFailed, StatePlugin.Seen])
                        if (plugin == StatePlugin.Seen ? stateful.Rules.Seen : stateful.Rules.RetryFailed)
                        { stage = plugin == StatePlugin.Seen ? PipelineStage.SeenFilter : PipelineStage.RetryFilter; StateStage(plugin); }
                stage = PipelineStage.QualityFilter; Record(PipelineEventKind.Stage);
                if (configuration.Requirements.Count > 0)
                    foreach (var e in Active())
                    {
                        Step(); EnsureQuality(e);
                        if (e.Effective is null) Reject(e, PipelineReason.QualityMissing);
                        else if (!configuration.Requirements.Any(r => r.Allows(e.Effective))) Reject(e, PipelineReason.QualityMismatch);
                    }
                // Where the series filter of pinned FlexGet runs: it stores what is left here.
                foreach (var e in Active())
                    e.ReachedSeries = e.Series?.Value is not null &&
                        (e.Rule is { Acceptance: not null } || configuration.EpisodeAcceptance is not null);
                if (configuration.EpisodeAcceptance is { } episodeOptions && stateful is not null)
                {
                    stage = PipelineStage.SeriesHistory; Record(PipelineEventKind.Stage);
                    var snapshot = stateful.State.EpisodeAcceptance;
                    if (snapshot is null) throw new Stop(PipelineStatus.UnevaluableState);
                    if (snapshot.SeriesName != configuration.SeriesName) throw new Stop(PipelineStatus.Unsupported);
                    var selected = Active().Where(e => e.Series?.Value is not null).ToArray();
                    if (selected.Length > 0)
                    {
                        if (selected.GroupBy(e => (
                            e.Rss.Fields.TryGetValue("original_title", out var t) ? t.Text : e.Rss.Title,
                            e.Rss.Fields.TryGetValue("original_url", out var u) ? u.Text : e.Rss.Url)).Any(g => g.Count() > 1))
                            throw new Stop(PipelineStatus.Unsupported);
                        // Charge the bounded history/candidate cross-product before evaluating.
                        foreach (var e in selected) for (int i = 0; i <= snapshot.Releases.Count; i++) Step();
                        var episodeDecisions = new List<EpisodeAcceptanceItem>();
                        // Ep-only/no-season-pack decisions share immutable prior history, not learning
                        // from this batch. Preserve candidate order within each episode group.
                        foreach (var group in selected.GroupBy(e => e.Series!.Value!.PackIdentifier))
                        {
                            var accepted = EpisodeAcceptanceEvaluator.Evaluate(group.Select(e => new EpisodeDecisionCandidate(
                                "E" + e.Number, e.Series!.Value!, e.Effective!, e.Series.Value!.ProperCount)).ToArray(),
                                snapshot, episodeOptions, stateful.Limits.MaxRecords, cancellation);
                            if (accepted.Status != StateStatus.Completed) throw new Stop(accepted.Status switch
                            {
                                StateStatus.Cancelled => PipelineStatus.Cancelled,
                                StateStatus.LimitExceeded => PipelineStatus.LimitExceeded,
                                StateStatus.MissingState or StateStatus.AmbiguousState => PipelineStatus.UnevaluableState,
                                _ => PipelineStatus.Unsupported
                            });
                            episodeDecisions.AddRange(accepted.Items);
                        }
                        foreach (var item in episodeDecisions)
                        {
                            var e = selected.Single(e => "E" + e.Number == item.Id);
                            var before = e.State.State;
                            var reason = Enum.Parse<PipelineReason>("Episode" + item.Reason);
                            if (item.Decision == EntryState.Rejected) Reject(e, reason);
                            else if (item.Decision == EntryState.Accepted)
                            { Step(); e.State.Accept(); e.Reason = reason; Record(PipelineEventKind.StateEvaluated, e.Number, before, e.State.State, reason); }
                        }
                    }
                }
                if (configuration.SeriesRules.Any(r => r.Acceptance is not null) && stateful is not null)
                {
                    stage = PipelineStage.SeriesHistory; Record(PipelineEventKind.Stage);
                    foreach (var e in Active().Where(e => e.Rule?.Acceptance is not null).ToArray())
                    {
                        Step(); var identity = e.Series!.Value!;
                        if (identity.SeasonPack) { e.Assessment = e.Assessment! with { Eligibility = "season-pack-disabled" }; Reject(e, PipelineReason.SeriesSeasonPackDisabled); }
                        // Not evaluated rather than rejected by a rule: pinned FlexGet may well
                        // download it. The candidate alone is withheld.
                        else if (identity.Special) Withhold(e, PipelineReason.SeriesSpecialUnsupported);
                        else if (identity.IdType is not ("ep" or "sequence")) Withhold(e, PipelineReason.SeriesIdentificationUnsupported);
                        else if (identity.Episodes != 1 || identity.Identifiers.Count != 1) Withhold(e, PipelineReason.SeriesMultiEpisodeUnsupported);
                        else if (identity.ProperCount is < 0 or > 100) Withhold(e, PipelineReason.SeriesProperCountUnsupported);
                        else if (BeforeUnlistedBaseline(e, stateful.State)) Withhold(e, PipelineReason.SeriesNewBaselineUnestablished);
                        else if (BeforeBegin(e, stateful.State))
                        { e.Assessment = e.Assessment! with { Eligibility = "ineligible", History = "before-begin" }; Reject(e, PipelineReason.EpisodeBeforeBegin); }
                        else if (e.Rule!.Quality is { } requirement && !requirement.Allows(e.Effective!))
                        { e.Assessment = e.Assessment! with { Eligibility = "quality-prohibited", PreviewRankingPolicy = true }; Reject(e, PipelineReason.SeriesQualityMismatch); }
                    }
                    foreach (var group in Active().Where(e => e.Rule?.Acceptance is not null).GroupBy(e => (e.Rule!.Name, e.Series!.Value!.IdType, e.Series.Value.PackIdentifier)))
                    {
                        var selected = group.ToArray(); var rule = selected[0].Rule!;
                        var snapshot = stateful.State.SeriesHistories.SingleOrDefault(h => h.SeriesName == rule.Name) ??
                            (stateful.State.EpisodeAcceptance?.SeriesName == rule.Name ? stateful.State.EpisodeAcceptance : null);
                        if (snapshot is null) throw new Stop(PipelineStatus.UnevaluableState);
                        // This series alone: its history is not there to decide from.
                        if (!snapshot.Complete || snapshot.Identification != selected[0].Series!.Value!.IdType ||
                            snapshot.Identification == "sequence" && rule.Options.IdentifiedBy != SeriesIdentification.Sequence)
                        {
                            foreach (var e in selected) { Step(); Withhold(e, PipelineReason.SeriesHistoryUnavailable); }
                            continue;
                        }
                        foreach (var e in selected) for (int i = 0; i <= snapshot.Releases.Count + snapshot.Handoffs.Count; i++) Step();
                        if (rule.Begin is not null) snapshot = snapshot.WithBegin(rule.Begin);
                        // Pinned FlexGet takes the first acceptable release in feed order. Quality
                        // ranking remains only for rules that ask for upgrades.
                        bool qualityRanked = configuration.PreferBestSeriesRelease && rule.Acceptance!.Upgrade;
                        var ordered = qualityRanked ? selected.OrderByDescending(e => e.Effective).ThenByDescending(e => e.Series!.Value!.ProperCount).ThenBy(e => e.Number).ToArray() : selected;
                        if (qualityRanked)
                            foreach (var e in selected) e.Assessment = e.Assessment! with { QualityRanked = true };
                        var decisions = EpisodeAcceptanceEvaluator.Evaluate(ordered.Select(e => new EpisodeDecisionCandidate("E" + e.Number, e.Series!.Value!, e.Effective!, e.Series.Value!.ProperCount)).ToArray(), snapshot, rule.Acceptance, stateful.Limits.MaxRecords, cancellation);
                        if (decisions.Status != StateStatus.Completed) throw new Stop(decisions.Status switch
                        { StateStatus.Cancelled => PipelineStatus.Cancelled, StateStatus.LimitExceeded => PipelineStatus.LimitExceeded, StateStatus.MissingState or StateStatus.AmbiguousState => PipelineStatus.UnevaluableState, _ => PipelineStatus.Unsupported });
                        foreach (var item in decisions.Items)
                        {
                            var e = selected.Single(e => "E" + e.Number == item.Id); var before = e.State.State;
                            e.Assessment = e.Assessment! with
                            {
                                Eligibility = item.Decision == EntryState.Rejected ? "ineligible" : "eligible",
                                History = item.Reason switch
                                { StateReason.Proper => "proper-replacement", StateReason.Upgrade => "upgrade-allowed", StateReason.QualityDownloaded or StateReason.AlreadyDownloaded or StateReason.WorseQuality => "downloaded", StateReason.BeforeBegin or StateReason.TrackingBeforeDefaultBegin => "before-begin", _ => "no-downloaded-match" }
                            };
                            var reason = Enum.Parse<PipelineReason>("Episode" + item.Reason);
                            if (item.Decision == EntryState.Rejected) Reject(e, reason);
                            else if (item.Decision == EntryState.Accepted) { Step(); e.State.Accept(); e.Reason = reason; Record(PipelineEventKind.StateEvaluated, e.Number, before, e.State.State, reason); }
                        }
                        if (configuration.PreferBestSeriesRelease)
                        {
                            // Without upgrades every accepted release stands: like pinned FlexGet,
                            // one needed proper of each downloaded quality is accepted.
                            var winners = ordered.Where(e => e.State.State == EntryState.Accepted).Take(qualityRanked ? 1 : int.MaxValue).ToArray();
                            if (winners.Length > 0)
                            {
                                foreach (var winner in winners)
                                    winner.Assessment = winner.Assessment! with { Ranking = qualityRanked ? "best-eligible" : "first-eligible", PreviewRankingPolicy = selected.Length > 1 };
                                foreach (var e in selected.Where(e => !winners.Contains(e) && e.State.State is EntryState.Accepted or EntryState.Undecided))
                                { e.Assessment = e.Assessment! with { Ranking = qualityRanked ? "inferior-eligible" : "later-eligible", PreviewRankingPolicy = true }; Reject(e, PipelineReason.SeriesLowerCandidate); }
                            }
                        }
                    }
                }
                if (stateful?.Rules.SeriesDate == true) { stage = PipelineStage.SeriesHistory; StateStage(StatePlugin.SeriesDate); }
                if (stateful?.Rules.ExistsPolicy is not null) { stage = PipelineStage.ExistsSeries; StateStage(StatePlugin.ExistsSeries); }
                if (configuration.ImdbWatchlistIds is { } watchlist)
                {
                    if (watchlist.Count > 5000 || configuration.WatchlistAction is not ("accept" or "reject")) throw new Stop(PipelineStatus.InvalidConfiguration);
                    stage = PipelineStage.ImdbWatchlist; Record(PipelineEventKind.Stage);
                    foreach (var e in Active().ToArray())
                    {
                        Step();
                        if (!e.Rss.Fields.TryGetValue("imdb_id", out var imdb) || imdb.Text is null || !watchlist.Contains(imdb.Text)) continue;
                        if (configuration.WatchlistAction == "reject") Reject(e, PipelineReason.ImdbWatchlistRejected);
                        else
                        {
                            var before = e.State.State; e.State.Accept(); e.Reason = PipelineReason.ImdbWatchlistMatch;
                            Record(PipelineEventKind.DecisionChanged, e.Number, before, e.State.State, e.Reason);
                        }
                    }
                }
                if (stateful?.Rules.Movies == true) { stage = PipelineStage.SeenMovies; StateStage(StatePlugin.SeenMovies); }
                stage = PipelineStage.ContentModify; Record(PipelineEventKind.Stage);
                if (configuration.Content is { } content)
                    foreach (var e in entries.Where(e => e.State.State == EntryState.Accepted).ToArray())
                    {
                        Step();
                        PipelineReason reason = PipelineReason.None;
                        if (e.Files is null) { if (content.Strict) reason = PipelineReason.ContentMetadataMissing; }
                        else if (content.Require.Count > 0 && !content.Require.Any(mask => e.Files.Any(file => Matches(file, mask)))) reason = PipelineReason.RequiredFilesMissing;
                        else if (content.RequireAll.Count > 0 && !content.RequireAll.All(mask => e.Files.Any(file => Matches(file, mask)))) reason = PipelineReason.AllRequiredFilesMissing;
                        else if (content.Reject.Any(mask => e.Files.Any(file => Matches(file, mask)))) reason = PipelineReason.BannedFile;
                        else if (content.MinFiles is { } min && min != 0 && e.Files.Length < min) reason = PipelineReason.TooFewFiles;
                        else if (content.MaxFiles is { } max && max != 0 && e.Files.Length > max) reason = PipelineReason.TooManyFiles;
                        if (reason == PipelineReason.None) continue;
                        bool changed = Reject(e, reason);
                        if (changed) { deferred.Add(new(e.Number, DeferredKind.RememberRejection)); Record(PipelineEventKind.DeferredRemember, e.Number); }
                        deferred.Add(new(e.Number, DeferredKind.TaskRerun)); Record(PipelineEventKind.DeferredRerun, e.Number);
                    }
                if (stateful is not null)
                {
                    if (stateful.OutputFailureObservations.Count > 0)
                    { stage = PipelineStage.FailureObservations; StateStage(StatePlugin.ObserveFailure, stateful.OutputFailureObservations); }
                    if (stateful.Rules.ProposeLearning)
                    {
                        stage = PipelineStage.StateLearn;
                        if (stateful.Rules.Seen) StateStage(StatePlugin.LearnSeen);
                        if (stateful.Rules.Movies) StateStage(StatePlugin.LearnMovies);
                    }
                }
                // Preserve laziness: without a reader, absent quality remains unmaterialized.
                stage = PipelineStage.Completed; Step();
                bool rerun = deferred.Count > 0 || proposals.Any(p => p.Proposal.Kind == IntentKind.RequestTaskRerun);
                bool final = !rerun && proposals.Count == 0;
                foreach (var e in entries.Where(e => e.Assessment is { Eligibility: "pending" } && e.State.State == EntryState.Rejected))
                    e.Assessment = e.Assessment! with { Eligibility = "ineligible" };
                var output = entries.Select(e => new OfflineEntry(e.Number, e.Id, e.Feed, e.Rss, e.Explicit, e.Detected,
                    e.Series, e.Effective, e.Origin, e.State.State, e.Reason, e.Files, final)
                { SeriesAssessment = e.Assessment, ReachedSeriesFilter = e.ReachedSeries }).ToArray();
                Step();
                Terminal(PipelineEventKind.Finished);
                return new(rerun ? PipelineStatus.RerunRequired : PipelineStatus.Completed, Array.AsReadOnly(output), Array.AsReadOnly(trace.ToArray()), Array.AsReadOnly(deferred.ToArray()), Report(StateStatus.Completed));
            }
            catch (OperationCanceledException) { return Failed(PipelineStatus.Cancelled); }
            catch (Stop error) { return Failed(error.Status); }

            IEnumerable<RuntimeEntry> Active() => entries.Where(e => e.State.State is EntryState.Undecided or EntryState.Accepted).ToArray();
            void Step(int amount = 1) { cancellation.ThrowIfCancellationRequested(); work += amount; if (work > limits.MaxOperations) throw new Stop(PipelineStatus.LimitExceeded); }
            void Text(string? text) { Step(); if (text is null) throw new Stop(PipelineStatus.InvalidInput); if (text.Length > limits.MaxTextLength) throw new Stop(PipelineStatus.LimitExceeded); Step(text.Length); }
            bool Id(string? id) => id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
            void Record(PipelineEventKind kind, int? entry = null, EntryState? before = null, EntryState? after = null, PipelineReason reason = PipelineReason.None)
            {
                Step(); if (trace.Count >= limits.MaxTrace - 1) throw new Stop(PipelineStatus.LimitExceeded);
                trace.Add(new(trace.Count + 1, stage, kind, entry, before, after, reason));
            }
            void Terminal(PipelineEventKind kind) { if (trace.Count < limits.MaxTrace) trace.Add(new(trace.Count + 1, stage, kind)); }
            PipelineResult Failed(PipelineStatus status)
            {
                Terminal(PipelineEventKind.Stopped);
                var stateStatus = lastState is { Status: not StateStatus.Completed } ? lastState.Status : status switch
                {
                    PipelineStatus.Cancelled => StateStatus.Cancelled,
                    PipelineStatus.LimitExceeded => StateStatus.LimitExceeded,
                    PipelineStatus.Unsupported => StateStatus.Unsupported,
                    _ => StateStatus.InvalidInput
                };
                return new(status, Array.AsReadOnly(Array.Empty<OfflineEntry>()), Array.AsReadOnly(trace.ToArray()), Array.AsReadOnly(Array.Empty<DeferredRequest>()),
                    stateful is null ? null : new(stateStatus, Array.AsReadOnly(Array.Empty<StatefulBatch>()), Array.AsReadOnly(Array.Empty<OrderedProposal>()), lastState?.Evidence ?? Array.AsReadOnly(Array.Empty<string>())));
            }
            StatefulRunReport? Report(StateStatus status) => stateful is null ? null : new(status, Array.AsReadOnly(batches.ToArray()), Array.AsReadOnly(proposals.ToArray()),
                Array.AsReadOnly(batches.SelectMany(b => b.Result.Evidence ?? []).Distinct(StringComparer.Ordinal).ToArray()));
            bool BeforeBegin(RuntimeEntry e, SyntheticState history)
            {
                // A stored begin of an unread history is not relied on; a configured one is.
                var snapshot = history.SeriesHistories.SingleOrDefault(h => h.SeriesName == e.Rule!.Name) ??
                    (history.EpisodeAcceptance?.SeriesName == e.Rule!.Name ? history.EpisodeAcceptance : null);
                var identity = e.Series!.Value!;
                if (identity.IdType == "sequence" && (snapshot is not { Complete: true, Identification: "sequence" } ||
                    e.Rule!.Options.IdentifiedBy != SeriesIdentification.Sequence)) return false;
                var begin = e.Rule!.Begin ?? (snapshot is { Complete: true } ? snapshot.BeginIdentifier : null);
                return begin is not null && EpisodeAcceptanceEvaluator.IsBefore(identity, begin);
            }
            // A series the library does not hold starts empty. Where pinned FlexGet would put
            // its begin depends on every release it has seen of the series, which is not known
            // here: season and episode zero, and seasons before one already handed off, stay
            // undecided unless a begin is configured or the episode itself is already held.
            bool BeforeUnlistedBaseline(RuntimeEntry e, SyntheticState history)
            {
                var snapshot = history.SeriesHistories.SingleOrDefault(h => h.SeriesName == e.Rule!.Name);
                var identity = e.Series!.Value!;
                return snapshot is { Unlisted: true, Complete: true } && e.Rule!.Begin is null &&
                    !snapshot.Handoffs.Any(r => r.Identifier == identity.PackIdentifier) &&
                    (identity.Season < 1 || identity.Episode < 1 || identity.Season < snapshot.HandedSeason);
            }
            void StateStage(StatePlugin plugin, IReadOnlyList<string>? subset = null)
            {
                Step(); Record(PipelineEventKind.Stage);
                string Alias(RuntimeEntry e) => "entry-" + e.Number;
                if (subset is not null && subset.Any(id => !entries.Any(e => Alias(e) == id))) throw new Stop(PipelineStatus.InvalidInput);
                var selected = entries.Where(e => subset is null || subset.Contains(Alias(e))).ToArray();
                var inputs = selected.Select(e =>
                {
                    var fields = new Dictionary<string, StateAtom>(StringComparer.Ordinal);
                    foreach (var p in e.Rss.Fields)
                    {
                        if (p.Value.Kind == RssValueKind.String) fields[p.Key] = StateAtom.From(p.Value.Text!);
                        else if (p.Value.Kind == RssValueKind.Integer) fields[p.Key] = StateAtom.From(p.Value.Integer!.Value);
                        else if (stateful!.Rules.SeenFields.Contains(p.Key) || p.Key is "imdb_id" or "tmdb_id" or "trakt_movie_id") throw new Stop(PipelineStatus.Unsupported);
                    }
                    fields["title"] = StateAtom.From(e.Rss.Title); fields["url"] = StateAtom.From(e.Rss.Url);
                    fields["original_url"] = StateAtom.From(e.Rss.Fields.TryGetValue("original_url", out var original) ? original.Text! : e.Rss.Url);
                    return new StateEntry(Alias(e), fields, e.State.State, e.State.Fields["immortal"] is true, stateful!.Rules.SeriesKey,
                        e.Series?.Value, e.Effective);
                }).ToArray();
                var cap = stateful!.Limits;
                if (stateWork >= cap.MaxWork || stateTrace >= cap.MaxTrace) throw new Stop(PipelineStatus.LimitExceeded);
                lastState = SyntheticStateEvaluator.Evaluate(plugin, stateful.Rules, stateful.State, inputs, stateful.Clock,
                    cap with { MaxWork = cap.MaxWork - stateWork, MaxTrace = cap.MaxTrace - stateTrace, MaxIntents = Math.Max(0, cap.MaxIntents - proposals.Count) }, cancellation);
                stateWork += lastState.Work; stateTrace += lastState.Trace.Count;
                if (lastState.Status != StateStatus.Completed) throw new Stop(lastState.Status switch
                {
                    StateStatus.Cancelled => PipelineStatus.Cancelled,
                    StateStatus.LimitExceeded => PipelineStatus.LimitExceeded,
                    StateStatus.AmbiguousState or StateStatus.MissingState => PipelineStatus.UnevaluableState,
                    StateStatus.Unsupported => PipelineStatus.Unsupported,
                    _ => PipelineStatus.InvalidInput
                });
                batches.Add(new(plugin, Array.AsReadOnly(inputs.Select(e => e.Id).ToArray()), lastState));
                foreach (var result in lastState.Decisions)
                {
                    var e = selected.Single(e => Alias(e) == result.EntryId);
                    if (e.State.State != result.After)
                    {
                        if (result.After == EntryState.Accepted) e.State.Accept(); else if (result.After == EntryState.Rejected) e.State.Reject(); else if (result.After == EntryState.Failed) e.State.Fail();
                        e.Reason = PipelineReason.StatefulDecision;
                    }
                    if (result.Before != result.After) Record(PipelineEventKind.StateEvaluated, e.Number, result.Before, result.After, PipelineReason.StatefulDecision);
                }
                foreach (var proposal in lastState.Intents) proposals.Add(new(proposals.Count + 1, proposal));
            }
            void EnsureQuality(RuntimeEntry e)
            {
                if (e.Effective is not null || (!configuration.MetadataQuality && e.Explicit is null)) return;
                Step(); var quality = OfflineQuality.ParseTitle(e.Explicit ?? e.Rss.Title, cancellationToken: cancellation);
                // Text of this candidate that the quality parser does not read concerns it alone.
                if (quality.Status is QualityStatus.UnsupportedUnicode or QualityStatus.InputLimit)
                {
                    if (e.State.State != EntryState.Rejected) Withhold(e, PipelineReason.QualityUnidentified);
                    return;
                }
                if (quality.Value is null) throw new Stop(quality.Status == QualityStatus.Cancelled ? PipelineStatus.Cancelled : PipelineStatus.Unsupported);
                e.Detected = e.Effective = quality.Value; e.Origin = e.Explicit is not null ? QualityOrigin.ExplicitField : QualityOrigin.LazyTitle;
                Record(PipelineEventKind.QualityDerived, e.Number);
            }
            void Timeout(RuntimeEntry e)
            {
                var before = e.State.State;
                e.State.ForceReject("series-timeout");
                e.Reason = PipelineReason.SeriesTimeout;
                Record(PipelineEventKind.DecisionChanged, e.Number, before, e.State.State, e.Reason);
                Record(PipelineEventKind.SeriesUnmatched, e.Number);
            }
            // A candidate whose own title the parser rejects is scoped to that candidate: it
            // is rejected on its own and every other candidate is still evaluated. The
            // configured series name and its aliases are shared by the whole run, so a
            // configuration that the parser rejects stops the run instead.
            bool ScopedToCandidate(int ordinal, SeriesParseResult parsed, string? name, SeriesParseOptions options)
            {
                if (parsed.Status is not (SeriesParseStatus.UnsupportedInput or SeriesParseStatus.InputLimit)) return false;
                // A sound configuration parses a reference title. When it does not, the
                // failure belongs to the configuration and is not scoped to the candidate.
                var reference = candidateParser?.Invoke(ordinal, ReferenceTitle, name, options, null, cancellation)
                    ?? parser?.Invoke(ReferenceTitle, name, options, null, cancellation)
                    ?? OfflineSeriesParser.Parse(ReferenceTitle, name, options, null, cancellation);
                return reference.Status is SeriesParseStatus.Success or SeriesParseStatus.NoMatch;
            }
            // The candidate could not be identified. It is rejected rather than accepted, so
            // unknown evidence never becomes an eligible candidate.
            void Unidentified(RuntimeEntry e)
            {
                var before = e.State.State;
                e.State.ForceReject("series-unidentified");
                e.Reason = PipelineReason.SeriesUnidentified;
                Record(PipelineEventKind.DecisionChanged, e.Number, before, e.State.State, e.Reason);
            }
            // Nothing is decided about the candidate; it is only kept from being accepted.
            void Withhold(RuntimeEntry e, PipelineReason reason)
            {
                var before = e.State.State;
                e.State.ForceReject("candidate-withheld");
                e.Reason = reason;
                if (e.Assessment is not null) e.Assessment = e.Assessment with { Eligibility = "unsupported" };
                Record(PipelineEventKind.DecisionChanged, e.Number, before, e.State.State, reason);
            }
            bool Reject(RuntimeEntry e, PipelineReason reason)
            {
                Step(); var before = e.State.State; e.State.Reject(); bool changed = e.State.State != before;
                if (changed) e.Reason = reason;
                Record(changed ? PipelineEventKind.DecisionChanged : PipelineEventKind.DecisionIgnored, e.Number, before, e.State.State, reason);
                return changed;
            }
            bool Matches(string file, string mask)
            {
                // POSIX fnmatch literal/*/? subset; slash and leading dot are ordinary characters.
                // As in Python, "?" is one code point, not one UTF-16 unit.
                var name = file.EnumerateRunes().ToArray();
                Step(); var previous = new bool[name.Length + 1]; previous[0] = true;
                foreach (var pattern in mask.EnumerateRunes())
                {
                    Step();
                    var current = new bool[name.Length + 1]; current[0] = pattern.Value == '*' && previous[0];
                    for (int i = 1; i <= name.Length; i++)
                    { Step(); current[i] = pattern.Value == '*' ? previous[i] || current[i - 1] : previous[i - 1] && (pattern.Value == '?' || pattern == name[i - 1]); }
                    previous = current;
                }
                return previous[name.Length];
            }
            static bool WellFormed(string text)
            {
                for (int i = 0; i < text.Length; i++)
                    if (char.IsHighSurrogate(text[i])) { if (++i >= text.Length || !char.IsLowSurrogate(text[i])) return false; }
                    else if (char.IsLowSurrogate(text[i])) return false;
                return true;
            }
        }
        private sealed class Stop(PipelineStatus status) : Exception { internal PipelineStatus Status { get; } = status; }
        private sealed class RuntimeEntry(int number, string feed, string id, RssEntry rss, Entry state, string[]? files, string? explicitQuality, PipelineReason reason)
        {
            internal int Number = number; internal string Feed = feed, Id = id; internal RssEntry Rss = rss; internal Entry State = state;
            internal string[]? Files = files; internal string? Explicit = explicitQuality; internal PipelineReason Reason = reason;
            internal SeriesAssessment? Assessment; internal CompiledSeriesRule? Rule;
            internal bool ReachedSeries;
            internal bool Remembered;
            internal QualityValue? Detected, Effective; internal SeriesParseResult? Series; internal QualityOrigin Origin = explicitQuality is null ? QualityOrigin.Missing : QualityOrigin.ExplicitField;
        }
    }
}
