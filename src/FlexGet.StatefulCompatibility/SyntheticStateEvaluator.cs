using FlexGet.Core.Execution;
using FlexGet.Quality;

namespace FlexGet.StatefulCompatibility
{
    public static class SyntheticStateEvaluator
    {
        private static readonly string[] MovieFields = ["imdb_id", "tmdb_id", "trakt_movie_id"];
        public static TaskPhase Phase(StatePlugin plugin) => plugin switch
        { StatePlugin.Validate => TaskPhase.Input, StatePlugin.LearnSeen or StatePlugin.LearnMovies => TaskPhase.Learn, StatePlugin.ObserveFailure => TaskPhase.Output, _ => TaskPhase.Filter };

        public static StateResult Evaluate(StatePlugin plugin, CompiledStateRules rules, SyntheticState snapshot,
            IReadOnlyList<StateEntry> entries, DateTimeOffset clock, StateLimits? limits = null, CancellationToken cancellation = default)
        {
            limits ??= new(); int work = 0; var trace = new List<StateTrace>(); var intents = new List<StateIntent>();
            var evidence = new List<string>(); var output = new List<StateDecision>(); var values = new List<Working>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (limits.MaxRecords is < 0 or > 4096 || limits.MaxEntries is < 0 or > 1024 || limits.MaxText is < 1 or > 4096 ||
                    limits.MaxWork is < 1 or > 10000000 || limits.MaxIntents is < 0 or > 4096 || limits.MaxTrace is < 1 or > 32768)
                    throw new Stop(StateStatus.InvalidInput);
                Step();
                if (clock.Ticks % 10 != 0) throw new Stop(StateStatus.Unsupported);
                if (!Enum.IsDefined(plugin) || rules is null || snapshot is null || entries is null || !StateRuleCompiler.Id(snapshot.Version)) throw new Stop(StateStatus.InvalidInput);
                if (!snapshot.Complete) throw new Stop(StateStatus.MissingState);
                if (entries.Count > limits.MaxEntries || snapshot.Seen.Count + snapshot.Failures.Count + snapshot.Existing.Count + snapshot.Releases.Count + snapshot.Episodes.Count + (snapshot.EpisodeAcceptance?.Releases.Count ?? 0) + snapshot.SeriesHistories.Sum(h => h.Releases.Count) > limits.MaxRecords) throw new Stop(StateStatus.LimitExceeded);
                if (snapshot.EpisodeAcceptance is { } acceptance)
                {
                    if (!acceptance.Complete) throw new Stop(StateStatus.MissingState);
                    if ((!acceptance.BeginAbsent && !EpisodeAcceptanceEvaluator.ValidBegin(acceptance)) ||
                        (acceptance.BeginAbsent && acceptance.BeginIdentifier is not null) || !acceptance.SeasonPacksAbsent || string.IsNullOrEmpty(acceptance.SeriesName) ||
                        acceptance.SeriesName.Length > 128 || acceptance.SeriesName.Any(c => c > 127 || char.IsControl(c))) throw new Stop(StateStatus.Unsupported);
                    if (acceptance.Identification is not ("ep" or "sequence") ||
                        acceptance.Releases.Any(r => r is not null && !(acceptance.Identification == "sequence"
                            ? FlexGet.SeriesParsing.SequenceIdentifier.IsCanonical(r.Identifier)
                            : EpisodeAcceptanceEvaluator.TryCanonicalEpisode(r.Identifier, out _, out _))))
                        throw new Stop(StateStatus.Unsupported);
                }
                if (snapshot.SeriesHistories.Count > 256 || snapshot.EpisodeAcceptance is { } duplicate && snapshot.SeriesHistories.Any(h => h.SeriesName == duplicate.SeriesName) || snapshot.SeriesHistories.Select(h => h.SeriesName).Distinct(StringComparer.Ordinal).Count() != snapshot.SeriesHistories.Count)
                    throw new Stop(StateStatus.InvalidInput);
                foreach (var scope in snapshot.SeriesHistories)
                {
                    Step();
                    // Declared unread: nothing is evaluated from it, and it concerns no other
                    // series. Whoever evaluates that series withholds its candidates.
                    if (!scope.Complete) continue;
                    var checkedScope = Evaluate(StatePlugin.Validate, rules, new SyntheticState("scoped-history", true, episodeAcceptance: scope), [], clock, limits, cancellation);
                    if (checkedScope.Status != StateStatus.Completed) throw new Stop(checkedScope.Status);
                }
                foreach (var r in snapshot.Seen)
                {
                    if (r is null) throw new Stop(StateStatus.InvalidInput); Id(r.Id);
                    if (!StateRuleCompiler.Id(r.OwnerId) || r.Task is not null && !StateRuleCompiler.Id(r.Task)) throw new Stop(StateStatus.InvalidInput);
                    Text(r.Field); Text(r.Value);
                    if (r.Added?.Ticks % 10 != 0 && r.Added is not null) throw new Stop(StateStatus.Unsupported);
                }
                foreach (var group in snapshot.Seen.GroupBy(r => r.OwnerId))
                    if (group.Any(r => r.Task != group.First().Task || r.Local != group.First().Local || r.Added != group.First().Added)) throw new Stop(StateStatus.InvalidInput);
                foreach (var r in snapshot.Failures)
                { if (r is null) throw new Stop(StateStatus.InvalidInput); Id(r.Id); Text(r.Title); Text(r.OriginalUrl); if (r.Count is < 0 or > 101 || r.RetryAt is not null && r.RetryAt.Value.Ticks % 10 != 0) throw new Stop(StateStatus.Unsupported); }
                foreach (var r in snapshot.Existing)
                { if (r is null || r.Parsed is null) throw new Stop(StateStatus.InvalidInput); Id(r.Id); if (!StateRuleCompiler.Id(r.SeriesKey)) throw new Stop(StateStatus.InvalidInput); }
                foreach (var r in snapshot.Releases)
                { if (r is null || r.Quality is null) throw new Stop(StateStatus.InvalidInput); Id(r.Id); if (!StateRuleCompiler.Id(r.SeriesKey) || r.ProperCount is < -100 or > 100) throw new Stop(StateStatus.InvalidInput); }
                // The old Episodes section remains evidence only; the new section has explicit single-series scope.
                var acceptanceRecords = snapshot.EpisodeAcceptance?.Releases ?? [];
                var episodeRecords = snapshot.Episodes.Concat(acceptanceRecords).ToArray();
                for (int i = 0; i < episodeRecords.Length; i++)
                {
                    Step();
                    var r = episodeRecords[i];
                    if (r is null || r.Quality is null || !StateRuleCompiler.Id(r.RecordId) ||
                        r.ProperCount < 0 || r.Identifier is null || r.Identifier.Length > 64 ||
                        !(snapshot.EpisodeAcceptance?.Identification == "sequence" && i >= snapshot.Episodes.Count
                            ? FlexGet.SeriesParsing.SequenceIdentifier.IsCanonical(r.Identifier)
                            : EpisodeHistoryInspection.ValidEpisodeIdentifier(r.Identifier)))
                        throw new Stop(StateStatus.InvalidInput);
                }
                // An acceptance history may hold several downloads of one quality: the acceptance
                // evaluator follows their order. The evidence only section is read by the
                // narrower downloaded branch projection, which does not.
                if (episodeRecords.Select(r => r.RecordId).Distinct(StringComparer.Ordinal).Count() != episodeRecords.Length ||
                    snapshot.Episodes.Where(r => r.Downloaded).GroupBy(r => (r.Identifier, r.Quality)).Any(g => g.Count() > 1))
                    throw new Stop(StateStatus.AmbiguousState);
                ids.Clear();
                foreach (var e in entries.ToArray())
                {
                    Step(); if (e is null) throw new Stop(StateStatus.InvalidInput); Id(e.Id);
                    if (!Enum.IsDefined(e.State) || e.Fields.Count > 64) throw new Stop(StateStatus.InvalidInput);
                    foreach (var field in e.Fields)
                    { Text(field.Key); if (!StateRuleCompiler.Id(field.Key) || field.Value is null || !Enum.IsDefined(field.Value.Kind) || field.Value.Kind == AtomKind.Text && field.Value.Text is null) throw new Stop(StateStatus.InvalidInput); Text(field.Value.Text); }
                    if (new[] { "title", "url", "original_url" }.Any(f => !e.Fields.TryGetValue(f, out var v) || v.Kind != AtomKind.Text)) throw new Stop(StateStatus.Unsupported);
                    var decision = new Entry("synthetic-state-decision");
                    // The supplied snapshot is a prior state, not a new reject action.
                    if (e.State == EntryState.Accepted) decision.Accept(); else if (e.State == EntryState.Rejected) decision.Reject(); else if (e.State == EntryState.Failed) decision.Fail();
                    decision.SetField("immortal", e.Immortal); values.Add(new(e, decision, values.Count + 1));
                }
                switch (plugin)
                {
                    case StatePlugin.Seen when rules.Seen:
                        foreach (var e in Active()) Seen(e, rules.SeenFields, rules.LocalSeen); break;
                    case StatePlugin.RetryFailed when rules.RetryFailed:
                        foreach (var e in Active())
                        {
                            var record = Failure(e);
                            if (record is null) e.Retry = RetryEligibility.NoRecord;
                            else if (record.Count > rules.MaxRetries) { e.Retry = RetryEligibility.Exhausted; Reject(e, StateReason.RetryExhausted); }
                            else if (record.RetryAt > clock) { e.Retry = RetryEligibility.Waiting; Reject(e, StateReason.RetryWaiting); }
                            else e.Retry = RetryEligibility.Eligible;
                        }
                        break;
                    case StatePlugin.SeenMovies when rules.Movies:
                        if (rules.StrictMovies) foreach (var e in Active()) if (!MovieFields.Any(f => e.Input.Fields.ContainsKey(f))) Reject(e, StateReason.MovieIdMissing);
                        foreach (var e in Active()) Seen(e, MovieFields, rules.LocalMovies);
                        var accepted = MovieFields.ToDictionary(f => f, _ => new HashSet<StateAtom>(), StringComparer.Ordinal);
                        foreach (var e in values.Where(v => v.Decision.State == EntryState.Accepted))
                            foreach (var f in MovieFields)
                                if (e.Input.Fields.TryGetValue(f, out var atom))
                                { Step(); if (!accepted[f].Add(atom)) { Reject(e, StateReason.DuplicateMovie); break; } }
                        break;
                    case StatePlugin.ExistsSeries when rules.ExistsPolicy is not null:
                        foreach (var e in values.Where(v => v.Decision.State == EntryState.Accepted && v.Input.Parsed is not null))
                            foreach (var row in snapshot.Existing)
                            {
                                Step(); if (row.SeriesKey != e.Input.SeriesKey) continue; Consult(e, row.Id);
                                var parsed = e.Input.Parsed!;
                                if (row.Parsed.IdType != parsed.IdType || row.Parsed.Identifiers[0] != parsed.Identifiers[0]) continue;
                                if (rules.ExistsPolicy == "better" && parsed.Quality.CompareTo(row.Parsed.Quality) > 0) continue;
                                if (rules.ExistsPolicy == "different" && !parsed.Quality.Equals(row.Parsed.Quality)) continue;
                                if (row.Parsed.ProperCount >= parsed.ProperCount) Reject(e, StateReason.EpisodeExists);
                            }
                        break;
                    case StatePlugin.SeriesDate when rules.SeriesDate:
                        Series(); break;
                    case StatePlugin.LearnSeen when rules.Seen && rules.ProposeLearning:
                        foreach (var e in values.Where(v => v.Decision.State == EntryState.Accepted)) Learn(e, rules.SeenFields, rules.LocalSeen); break;
                    case StatePlugin.LearnMovies when rules.Movies && rules.ProposeLearning:
                        foreach (var e in values.Where(v => v.Decision.State == EntryState.Accepted)) Learn(e, MovieFields, rules.LocalMovies); break;
                    case StatePlugin.ObserveFailure:
                        // Upstream opens/commits a separate failure session per callback. Repeated
                        // identities would observe earlier writes; a frozen snapshot cannot invent that.
                        if (rules.RetryFailed && values.Where(e => e.Input.State != EntryState.Failed)
                            .GroupBy(e => (e.Input.Fields["title"].Text, e.Input.Fields["original_url"].Text)).Any(g => g.Count() > 1))
                            throw new Stop(StateStatus.AmbiguousState);
                        foreach (var e in values)
                        {
                            if (e.Decision.State == EntryState.Failed) continue;
                            Change(e, StateReason.FailureObserved, accept: false, fail: true);
                            if (!rules.RetryFailed) continue;
                            var old = Failure(e); int count = old?.Count ?? 0;
                            if (count > 100) { e.Reason = StateReason.FailureLimit; continue; }
                            double seconds = Math.Min(rules.RetrySeconds * Math.Pow(rules.ExponentialBackoff ? 1.5 : 1, count), 2592000);
                            long microseconds = (long)Math.Round(seconds * 1000000, MidpointRounding.ToEven);
                            var retry = clock.ToUniversalTime().AddTicks(checked(microseconds * 10));
                            string id = old?.Id ?? "new-failure-" + e.Input.Id;
                            Emit(e, IntentKind.UpsertFailure, id, IntentPrecondition.PriorFailureVersionUnchanged, new Dictionary<string, string> { ["reason"] = "synthetic-failure" }, count: count + 1, retryAt: retry);
                            if (count + 1 <= rules.MaxRetries) Emit(e, IntentKind.AddBacklog, id, IntentPrecondition.FailureObservedAfterInput, count: count + 1, retryAt: retry);
                            Emit(e, IntentKind.RequestTaskRerun, id, IntentPrecondition.FailureObservedAfterInput);
                        }
                        break;
                }
                foreach (var e in values)
                { Step(); output.Add(new(e.Input.Id, e.Input.State, e.Decision.State, e.Reason, e.Retry, Array.AsReadOnly(e.Consulted.ToArray()))); }
                Step();
                return Result(StateStatus.Completed);
            }
            catch (OperationCanceledException) { return Result(StateStatus.Cancelled, false); }
            catch (Stop stop) { return Result(stop.Status, false); }
            catch (ArgumentOutOfRangeException) { return Result(StateStatus.Unsupported, false); }
            catch (OverflowException) { return Result(StateStatus.Unsupported, false); }

            void Step(int amount = 1) { cancellation.ThrowIfCancellationRequested(); work += amount; if (work > limits.MaxWork) throw new Stop(StateStatus.LimitExceeded); }
            void Text(string? text) { Step(); if (text is not null) { if (text.Length > limits.MaxText) throw new Stop(StateStatus.LimitExceeded); Step(text.Length); } }
            void Id(string id) { Step(); if (!StateRuleCompiler.Id(id) || !ids.Add(id)) throw new Stop(StateStatus.InvalidInput); }
            IEnumerable<Working> Active() => values.Where(v => v.Decision.State is EntryState.Undecided or EntryState.Accepted).ToArray();
            void Consult(Working e, string id) { Step(); if (!e.Consulted.Contains(id)) e.Consulted.Add(id); if (!evidence.Contains(id)) evidence.Add(id); }
            void Change(Working e, StateReason reason, bool accept = false, bool fail = false)
            {
                Step(); var before = e.Decision.State;
                if (accept) e.Decision.Accept(); else if (fail) e.Decision.Fail(); else e.Decision.Reject();
                if (before != e.Decision.State) e.Reason = reason;
                if (trace.Count >= limits.MaxTrace) throw new Stop(StateStatus.LimitExceeded);
                trace.Add(new(trace.Count + 1, plugin, Phase(plugin), e.Ordinal, reason, before, e.Decision.State));
            }
            void Reject(Working e, StateReason reason) => Change(e, reason);
            void Seen(Working e, IEnumerable<string> fields, bool local)
            {
                var lookup = new HashSet<string>(StringComparer.Ordinal);
                foreach (string field in fields) { Step(); if (e.Input.Fields.TryGetValue(field, out var value) && value.Truthy) lookup.Add(value.PythonString); }
                var matches = new List<SeenRecord>();
                foreach (var row in snapshot.Seen)
                { Step(); if (row.Value is not null && lookup.Contains(row.Value) && (local ? row.Task == rules.Task : row.Local is null or false)) { Consult(e, row.Id); matches.Add(row); } }
                // One download is stored under each of its fields, and pinned FlexGet takes the
                // first row that matches. Several matches decide the same as one.
                if (matches.Count > 0) { if (matches.Any(match => match.Added is null)) throw new Stop(StateStatus.Unsupported); Reject(e, StateReason.PreviouslySeen); }
            }
            FailureRecord? Failure(Working e)
            {
                if (!e.Input.Fields.TryGetValue("title", out var title) || title.Kind != AtomKind.Text || !e.Input.Fields.TryGetValue("original_url", out var url) || url.Kind != AtomKind.Text) throw new Stop(StateStatus.Unsupported);
                var found = new List<FailureRecord>();
                foreach (var r in snapshot.Failures) { Step(); if (r.Title == title.Text && r.OriginalUrl == url.Text) { Consult(e, r.Id); found.Add(r); } }
                if (found.Count > 1) throw new Stop(StateStatus.AmbiguousState);
                return found.SingleOrDefault();
            }
            void Learn(Working e, IEnumerable<string> fields, bool local)
            {
                var raw = new HashSet<StateAtom>(); var payload = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string field in fields)
                { Step(); if (e.Input.Fields.TryGetValue(field, out var value) && raw.Add(value)) payload.Add(field, value.PythonString); }
                if (payload.Count > 0)
                {
                    // Task/local are typed intent context; synthetic field values are data, never trace text.
                    if (!e.Input.Fields.TryGetValue("title", out var title) || title.Kind != AtomKind.Text) throw new Stop(StateStatus.Unsupported);
                    Emit(e, IntentKind.AddSeen, "new-" + plugin + "-" + e.Input.Id, IntentPrecondition.AcceptedAtLearnSnapshot, payload, local: local);
                }
            }
            void Emit(Working e, IntentKind kind, string id, IntentPrecondition condition, IReadOnlyDictionary<string, string>? fields = null, int? count = null, DateTimeOffset? retryAt = null, bool? local = null)
            {
                Step(); if (intents.Count >= limits.MaxIntents) throw new Stop(StateStatus.LimitExceeded);
                e.Input.Fields.TryGetValue("title", out var title); e.Input.Fields.TryGetValue("original_url", out var url);
                intents.Add(new(intents.Count + 1, kind, plugin == StatePlugin.ObserveFailure ? StatePlugin.RetryFailed : plugin, Phase(plugin), e.Input.Id, id, snapshot.Version, condition, e.Reason, fields, count, retryAt,
                    kind == IntentKind.AddSeen ? rules.Task : null, local, title?.Text, kind == IntentKind.AddSeen ? null : url?.Text,
                    kind == IntentKind.UpsertFailure ? clock.ToUniversalTime() : null));
            }
            void Series()
            {
                // A configured series candidate without parsed identity cannot be treated as absent.
                // Doing so would silently produce a successful but incomplete history decision.
                var scoped = Active().Where(e => e.Input.SeriesKey == rules.SeriesKey).ToArray();
                if (scoped.Any(e => e.Input.Parsed is null || e.Input.Parsed.IdType != "date" || e.Input.Parsed.EpisodeDate is null || e.Input.Quality is null))
                    throw new Stop(StateStatus.Unsupported);
                var candidates = scoped;
                // Source sorts date entities by descending year, preserving group insertion order for ties.
                foreach (var group in candidates.GroupBy(e => e.Input.Parsed!.EpisodeDate!.Value).OrderByDescending(g => g.Key.Year))
                {
                    var releases = new List<SeriesReleaseRecord>();
                    foreach (var row in snapshot.Releases)
                    { Step(); if (row.SeriesKey == rules.SeriesKey && row.EpisodeDate == group.Key) { foreach (var e in group) Consult(e, row.Id); releases.Add(row); } }
                    var downloaded = releases.Where(r => r.Downloaded).ToArray();
                    if (downloaded.GroupBy(r => r.Quality).Any(g => g.Count() > 1)) throw new Stop(StateStatus.AmbiguousState);
                    var pool = group.Where(e => rules.SeriesQuality is null || rules.SeriesQuality.Allows(e.Input.Quality)).ToList();
                    if (pool.Count == 0) continue;
                    var best = pool.OrderByDescending(e => e.Input.Quality).ThenByDescending(e => e.Input.Parsed!.ProperCount)
                        .GroupBy(e => e.Input.Quality!).ToDictionary(g => g.Key, g => g.First());
                    foreach (var e in pool.ToArray()) if (e.Input.Parsed!.ProperCount < best[e.Input.Quality!].Input.Parsed!.ProperCount) { Reject(e, StateReason.Nuked); pool.Remove(e); }
                    if (rules.Propers)
                        foreach (var pair in best)
                        { Step(); var old = downloaded.SingleOrDefault(r => r.Quality.Equals(pair.Key)); if (old is not null && pair.Value.Input.Parsed!.ProperCount > old.ProperCount) { Change(pair.Value, StateReason.Proper, true); pool.Remove(pair.Value); } }
                    foreach (var e in pool.AsEnumerable().Reverse().ToArray())
                        if (downloaded.Any(r => r.Quality.Equals(e.Input.Quality))) { Reject(e, StateReason.QualityDownloaded); pool.Remove(e); }
                    if (pool.Count == 0) continue;
                    if (downloaded.Length > 0)
                    {
                        var max = downloaded.Select(r => r.Quality).Max()!;
                        if (rules.Upgrade) foreach (var e in pool.AsEnumerable().Reverse().ToArray())
                            if (e.Input.Quality!.CompareTo(max) < 0) { Reject(e, StateReason.WorseQuality); pool.Remove(e); }
                        if (rules.Upgrade && pool.Count > 0) Change(pool[0], StateReason.Upgrade, true);
                        else if (!rules.Upgrade) foreach (var e in pool) Reject(e, StateReason.AlreadyDownloaded);
                    }
                    else Change(pool[0], rules.SeriesQuality is null ? StateReason.FirstMatch : StateReason.MatchesQuality, true);
                }
            }
            StateResult Result(StateStatus status, bool success = true) => new(status,
                Array.AsReadOnly(success ? output.ToArray() : []), Array.AsReadOnly(success ? intents.ToArray() : []),
                Array.AsReadOnly(trace.ToArray()), Array.AsReadOnly(evidence.ToArray()), work);
        }
        private sealed class Stop(StateStatus status) : Exception { internal StateStatus Status { get; } = status; }
        private sealed class Working(StateEntry input, Entry decision, int ordinal)
        {
            internal StateEntry Input = input; internal Entry Decision = decision; internal int Ordinal = ordinal;
            internal StateReason Reason; internal RetryEligibility Retry; internal List<string> Consulted = [];
        }
    }
}
