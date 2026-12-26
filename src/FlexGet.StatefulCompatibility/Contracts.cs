using System.Collections.ObjectModel;
using FlexGet.Core.Execution;
using FlexGet.Quality;
using FlexGet.SeriesParsing;

namespace FlexGet.StatefulCompatibility
{
    public enum StateStatus { Completed, InvalidInput, Unsupported, MissingState, AmbiguousState, LimitExceeded, Cancelled }
    public enum StatePlugin { Seen, RetryFailed, SeriesDate, ExistsSeries, SeenMovies, LearnSeen, LearnMovies, ObserveFailure, Validate }
    public enum StateReason { None, PreviouslySeen, MovieIdMissing, DuplicateMovie, RetryExhausted, RetryWaiting, EpisodeExists, Nuked, Proper, QualityDownloaded, WorseQuality, AlreadyDownloaded, Upgrade, FirstMatch, MatchesQuality, FailureObserved, FailureLimit, TrackingBeforeDefaultBegin, BeforeBegin }
    public enum RetryEligibility { NotEvaluated, NoRecord, Eligible, Waiting, Exhausted }
    public enum IntentKind { AddSeen, UpsertFailure, AddBacklog, RequestTaskRerun }
    public enum IntentDisposition { Proposed }
    public enum IntentPrecondition { AcceptedAtLearnSnapshot, FailureObservedAfterInput, PriorFailureVersionUnchanged }
    public enum AtomKind { Null, Text, Integer }
    public sealed class StateAtom : IEquatable<StateAtom>
    {
        private StateAtom(AtomKind kind, string? text = null, long integer = 0) => (Kind, Text, Integer) = (kind, text, integer);
        public AtomKind Kind { get; }
        public string? Text { get; }
        public long Integer { get; }
        public static StateAtom Null { get; } = new(AtomKind.Null);
        public static StateAtom From(string text) => new(AtomKind.Text, text);
        public static StateAtom From(long value) => new(AtomKind.Integer, integer: value);
        public bool Truthy => Kind == AtomKind.Text ? !string.IsNullOrEmpty(Text) : Kind == AtomKind.Integer && Integer != 0;
        public string PythonString => Kind switch { AtomKind.Null => "None", AtomKind.Text => Text!, _ => Integer.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        public bool Equals(StateAtom? other) => other is not null && Kind == other.Kind && Text == other.Text && Integer == other.Integer;
        public override bool Equals(object? obj) => obj is StateAtom other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Kind, Text, Integer);
        public override string ToString() => "StateAtom";
    }
    public sealed record SeenRecord(string Id, string OwnerId, string? Task, bool? Local, string Field, string? Value, DateTimeOffset? Added = null)
    { public override string ToString() => "SeenRecord"; }
    public sealed record FailureRecord(string Id, string Title, string OriginalUrl, int Count, DateTimeOffset? RetryAt)
    { public override string ToString() => "FailureRecord"; }
    public sealed record ExistingSeriesRecord(string Id, string SeriesKey, SeriesIdentity Parsed)
    { public override string ToString() => "ExistingSeriesRecord"; }
    public sealed record SeriesReleaseRecord(string Id, string SeriesKey, DateOnly EpisodeDate, QualityValue Quality, int ProperCount, bool Downloaded)
    { public override string ToString() => "SeriesReleaseRecord"; }
    public sealed class SyntheticState
    {
        public SyntheticState(string version, bool complete, IEnumerable<SeenRecord>? seen = null, IEnumerable<FailureRecord>? failures = null,
            IEnumerable<ExistingSeriesRecord>? existing = null, IEnumerable<SeriesReleaseRecord>? releases = null,
            IEnumerable<EpisodeHistoryRecord>? episodes = null, EpisodeAcceptanceSnapshot? episodeAcceptance = null,
            IEnumerable<EpisodeAcceptanceSnapshot>? seriesHistories = null)
        {
            Version = version; Complete = complete; Seen = Array.AsReadOnly((seen ?? []).Take(4097).ToArray()); Failures = Array.AsReadOnly((failures ?? []).Take(4097).ToArray());
            Existing = Array.AsReadOnly((existing ?? []).Take(4097).ToArray()); Releases = Array.AsReadOnly((releases ?? []).Take(4097).ToArray());
            Episodes = Array.AsReadOnly((episodes ?? []).Take(4097).ToArray()); EpisodeAcceptance = episodeAcceptance;
            SeriesHistories = Array.AsReadOnly((seriesHistories ?? []).Take(257).ToArray());
        }
        public ReadOnlyCollection<EpisodeAcceptanceSnapshot> SeriesHistories { get; }
        public EpisodeAcceptanceSnapshot? EpisodeAcceptance { get; }
        public string Version { get; }
        public bool Complete { get; }
        public ReadOnlyCollection<SeenRecord> Seen { get; }
        public ReadOnlyCollection<FailureRecord> Failures { get; }
        public ReadOnlyCollection<ExistingSeriesRecord> Existing { get; }
        public ReadOnlyCollection<SeriesReleaseRecord> Releases { get; }
        public ReadOnlyCollection<EpisodeHistoryRecord> Episodes { get; }
        public override string ToString() => "SyntheticState";
    }
    public sealed class StateEntry
    {
        public StateEntry(string id, IReadOnlyDictionary<string, StateAtom> fields, EntryState state = EntryState.Undecided, bool immortal = false,
            string? seriesKey = null, SeriesIdentity? parsed = null, QualityValue? quality = null)
        {
            Id = id; Fields = new ReadOnlyDictionary<string, StateAtom>(fields.Take(65).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
            State = state; Immortal = immortal; SeriesKey = seriesKey; Parsed = parsed; Quality = quality;
        }
        public string Id { get; }
        public IReadOnlyDictionary<string, StateAtom> Fields { get; }
        public EntryState State { get; }
        public bool Immortal { get; }
        public string? SeriesKey { get; }
        public SeriesIdentity? Parsed { get; }
        public QualityValue? Quality { get; }
        public override string ToString() => "StateEntry";
    }
    public sealed record StateLimits(int MaxRecords = 1024, int MaxEntries = 256, int MaxText = 1024, int MaxWork = 2000000, int MaxIntents = 1024, int MaxTrace = 8192);
    public sealed record StateDecision(string EntryId, EntryState Before, EntryState After, StateReason Reason, RetryEligibility Retry, IReadOnlyList<string> Consulted)
    { public override string ToString() => Reason.ToString(); }
    public sealed record StateTrace(int Sequence, StatePlugin Plugin, TaskPhase Phase, int? EntryOrdinal, StateReason Reason, EntryState? Before = null, EntryState? After = null);
    public sealed class StateIntent
    {
        internal StateIntent(int sequence, IntentKind kind, StatePlugin plugin, TaskPhase phase, string entryId, string recordId,
            string version, IntentPrecondition condition, StateReason reason, IReadOnlyDictionary<string, string>? fields = null,
            int? count = null, DateTimeOffset? retryAt = null, string? task = null, bool? local = null, string? title = null, string? originalUrl = null, DateTimeOffset? failedAt = null)
        {
            Sequence = sequence; Kind = kind; Plugin = plugin; Phase = phase; EntryId = entryId; RecordId = recordId; SnapshotVersion = version;
            Precondition = condition; Reason = reason; Fields = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(fields ?? new Dictionary<string, string>())); Count = count; RetryAt = retryAt;
            Task = task; Local = local; Title = title; OriginalUrl = originalUrl; FailedAt = failedAt;
        }
        public DateTimeOffset? FailedAt { get; }
        public string? Task { get; }
        public bool? Local { get; }
        public string? Title { get; }
        public string? OriginalUrl { get; }
        public int Sequence { get; }
        public IntentKind Kind { get; }
        public StatePlugin Plugin { get; }
        public TaskPhase Phase { get; }
        public string EntryId { get; }
        public string RecordId { get; }
        public string SnapshotVersion { get; }
        public IntentPrecondition Precondition { get; }
        public StateReason Reason { get; }
        public IReadOnlyDictionary<string, string> Fields { get; }
        public int? Count { get; }
        public DateTimeOffset? RetryAt { get; }
        public IntentDisposition Disposition => IntentDisposition.Proposed;
        public override string ToString() => Kind.ToString();
    }
    public sealed record StateResult(StateStatus Status, IReadOnlyList<StateDecision> Decisions, IReadOnlyList<StateIntent> Intents, IReadOnlyList<StateTrace> Trace,
        IReadOnlyList<string>? Evidence = null, int Work = 0)
    { public override string ToString() => Status.ToString(); }
    public sealed record StateCompilation(StateStatus Status, CompiledStateRules? Rules)
    { public override string ToString() => Status.ToString(); }
    public sealed class CompiledStateRules
    {
        internal CompiledStateRules(string task, bool seen, bool local, string[] fields, bool movies, bool strict, bool movieLocal,
            bool retry, int maxRetries, int seconds, bool exponential, string order, string? exists, bool series, string? key,
            bool upgrade, bool propers, QualityRequirements? quality, bool learn)
        {
            Task = task; Seen = seen; LocalSeen = local; SeenFields = Array.AsReadOnly(fields); Movies = movies; StrictMovies = strict; LocalMovies = movieLocal;
            RetryFailed = retry; MaxRetries = maxRetries; RetrySeconds = seconds; ExponentialBackoff = exponential; EarlyOrder = order; ExistsPolicy = exists;
            SeriesDate = series; SeriesKey = key; Upgrade = upgrade; Propers = propers; SeriesQuality = quality; ProposeLearning = learn;
        }
        public string Task { get; }
        public bool Seen { get; }
        public bool LocalSeen { get; }
        public ReadOnlyCollection<string> SeenFields { get; }
        public bool Movies { get; }
        public bool StrictMovies { get; }
        public bool LocalMovies { get; }
        public bool RetryFailed { get; }
        public int MaxRetries { get; }
        public int RetrySeconds { get; }
        public bool ExponentialBackoff { get; }
        public string EarlyOrder { get; }
        public string? ExistsPolicy { get; }
        public bool SeriesDate { get; }
        public string? SeriesKey { get; }
        public bool Upgrade { get; }
        public bool Propers { get; }
        public QualityRequirements? SeriesQuality { get; }
        public bool ProposeLearning { get; }
        public CompiledStateRules WithEarlyOrder(string order)
        {
            if (order is not ("seen-first" or "retry-first")) throw new ArgumentException("Unsupported early filter order.", nameof(order));
            return new(Task, Seen, LocalSeen, SeenFields.ToArray(), Movies, StrictMovies, LocalMovies, RetryFailed, MaxRetries,
                RetrySeconds, ExponentialBackoff, order, ExistsPolicy, SeriesDate, SeriesKey, Upgrade, Propers, SeriesQuality, ProposeLearning);
        }
        public override string ToString() => "CompiledStateRules";
    }
    public sealed class StatefulContext
    {
        public StatefulContext(CompiledStateRules rules, SyntheticState state, DateTimeOffset clock, IEnumerable<string>? outputFailureObservations = null, StateLimits? limits = null)
        { Rules = rules; State = state; Clock = clock; OutputFailureObservations = Array.AsReadOnly((outputFailureObservations ?? []).Take(1025).ToArray()); Limits = limits ?? new(); }
        public CompiledStateRules Rules { get; }
        public SyntheticState State { get; }
        public DateTimeOffset Clock { get; }
        public ReadOnlyCollection<string> OutputFailureObservations { get; }
        public StateLimits Limits { get; }
        public override string ToString() => "StatefulContext";
    }
    public sealed record StatefulBatch(StatePlugin Plugin, IReadOnlyList<string> EntryIds, StateResult Result)
    { public override string ToString() => Plugin.ToString(); }
    public sealed record OrderedProposal(int Sequence, StateIntent Proposal)
    { public override string ToString() => Proposal.Kind.ToString(); }
    public sealed record StatefulRunReport(StateStatus Status, IReadOnlyList<StatefulBatch> Batches, IReadOnlyList<OrderedProposal> Proposals, IReadOnlyList<string> Evidence)
    { public override string ToString() => Status.ToString(); }
}
