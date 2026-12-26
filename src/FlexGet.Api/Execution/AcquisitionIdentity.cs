using FlexGet.Api.State;
using FlexGet.SeriesParsing;

namespace FlexGet.Api.Execution;

/// <summary>What a manual addition was attributed to.</summary>
/// <param name="Name">The series name the attribution was made by.</param>
/// <param name="Identifier">
/// The canonical identifier in the numbering of <paramref name="Series"/>. Null when the release
/// concerns a sequence series and which number of which series it is was not established.
/// </param>
internal sealed record ManualAttribution(NativeSeriesRecord Series, string Name, string? Identifier)
{
    internal bool Sequence => Series.Identification == NativeIdentification.Sequence;
    public override string ToString() => nameof(ManualAttribution);
}

/// <summary>
/// The durable identity of one release of a series: how it is reserved, and how a stored
/// identifier says its numbering. An episode is <c>SxxEyy</c> and a sequence number is ASCII
/// digits without padding; no value is both, so a stored identifier needs no mode beside it.
/// Only those two numberings are ever recorded.
/// </summary>
internal static class AcquisitionIdentity
{
    internal const string SequenceUnverified = "sequence-identity-unverified";
    /// <summary>A sequence series without any downloaded release, whose begin no native history verifies.</summary>
    internal const string BeginOnlyUnverified = "sequence-begin-only-requires-native-history";

    /// <summary>Whether a stored identifier is a sequence number.</summary>
    internal static bool IsSequence(string? identifier) => SequenceIdentifier.IsCanonical(identifier);

    /// <summary>
    /// Whether a stored identifier is numbered in another way than its series. Only a proven
    /// contradiction counts for an episodic series, whose older rows are left as they were.
    /// </summary>
    internal static bool Contradicts(string identification, string identifier) =>
        identification == NativeIdentification.Sequence ? !IsSequence(identifier) : IsSequence(identifier);

    /// <summary>
    /// The reservation identities of a release, one for each name its series is known by here.
    /// The numbering is part of what is hashed, so episode and sequence identities never meet.
    /// The episodic form is what it always was: existing reservations keep protecting.
    /// </summary>
    internal static string[] Keys(Func<string, string> identity, string endpoint, bool sequence, string identifier, params string[] names)
    {
        if (sequence && !IsSequence(identifier)) throw new ExecutionProblem(SequenceUnverified, 409, definitelyNotSubmitted: true);
        return [.. names.Select(name => identity(endpoint + (sequence ? ":sequence:" : ":episode:") + name.ToLowerInvariant() + ":" + identifier))
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The series release a manual addition is, or null when it is none that is known here. An
    /// episode is taken from a high confidence classification. A sequence number is taken only
    /// from torrent metadata whose every name reads as the same number of the same one series
    /// that this owner has as a sequence series: digits in a title attribute nothing. Anything
    /// less that still names such a series is returned without an identifier.
    /// </summary>
    internal static ManualAttribution? Attribute(NativeStateStore state, string owner, ITorrentPayload payload,
        TorrentClassification classification, string? selectedKind, DateOnly referenceDate, CancellationToken cancellation = default)
    {
        if (selectedKind != "SeriesEpisode") return null;
        NativeSeriesRecord? episodic = null;
        if (classification is { Kind: "SeriesEpisode", Confidence: "high", Series: { Length: > 0 } series, Season: { } season, Episode: { } number })
        {
            episodic = state.ResolveSeries(owner, series, cancellation);
            if (episodic is not null && episodic.Identification != NativeIdentification.Sequence)
                return new(episodic, series, $"S{season:00}E{number:00}");
        }

        var names = new[] { payload.DisplayName }.Concat(TorrentClassifier.VideoNames(payload)).OfType<string>()
            .Select(TorrentClassifier.WithoutExtension).Distinct(StringComparer.Ordinal).Take(MaximumNames + 1).ToArray();
        var verifiable = payload.Metainfo is not null && names.Length <= MaximumNames;
        ManualAttribution? found = null;
        foreach (var candidate in state.ListSeries(owner, cancellation).Where(s => s.Identification == NativeIdentification.Sequence))
        {
            var aliases = state.SeriesAliases(owner, candidate.Id, cancellation).Select(a => a.Alias).ToArray();
            var options = new SeriesParseOptions(SeriesIdentification.Sequence, aliases, StrictName: true, ReferenceDate: referenceDate);
            var numbers = names.Select(name => OfflineSeriesParser.Parse(name, candidate.CanonicalName, options, cancellation: cancellation).Value is
                { IdType: "sequence", Special: false, SeasonPack: false, Episodes: 1 } parsed ? parsed.PackIdentifier : null).Distinct().ToArray();
            cancellation.ThrowIfCancellationRequested();
            if (numbers.All(number => number is null)) continue;
            // A second series the same payload names: it is neither's.
            if (found is not null) return found with { Identifier = null };
            found = new(candidate, candidate.CanonicalName, verifiable && numbers is [{ } one] && IsSequence(one) ? one : null);
        }
        // An episode of a series that has none, next to whatever else its names say.
        return episodic is not null ? new(episodic, episodic.CanonicalName, null) : found;
    }

    /// <summary>The names of one payload an attribution reads; a payload with more proves nothing.</summary>
    private const int MaximumNames = 64;
}
