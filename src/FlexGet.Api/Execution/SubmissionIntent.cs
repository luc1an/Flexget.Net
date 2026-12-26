using System.Security.Cryptography;
using System.Text;

namespace FlexGet.Api.Execution;

/// <summary>
/// What the final decision knew about a release, for the submission intent. Every part that
/// is not established is null; nothing is guessed, and no title is parsed to fill it.
/// </summary>
/// <param name="TitleDigest">See <see cref="Digest"/>. The title itself is never kept.</param>
public sealed record ReleaseIdentity(string? ConfiguredSeries = null, string? CanonicalSeries = null,
    string? Episode = null, string? Quality = null, int? ProperCount = null, string? TitleDigest = null)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// SHA-256 over the UTF-8 bytes of the exact title: no trimming, case folding or Unicode
    /// normalization, because pinned Python compares the title exactly. Null for a string
    /// that has no UTF-8 form.
    /// </summary>
    internal static string? Digest(string title)
    {
        try { return Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(title))); }
        catch (EncoderFallbackException) { return null; }
    }

    /// <summary>
    /// The same digest from the stored bytes of a title, so an import hashes exactly what the
    /// source holds. Null for bytes that are not UTF-8.
    /// </summary>
    internal static string? DigestUtf8(ReadOnlySpan<byte> title) =>
        System.Text.Unicode.Utf8.IsValid(title) ? Convert.ToHexStringLower(SHA256.HashData(title)) : null;

    /// <summary>
    /// What a manual submission was established to be (S1C): <c>movie</c> when it was detected and
    /// kept as a movie. Null otherwise; an episode is attributed by its series and episode. It is
    /// stored with the intent, so it outlives the receipt; no provider identifier is implied.
    /// </summary>
    public string? Classification { get; init; }

    // Series names are configuration and are not written to logs.
    public override string ToString() => nameof(ReleaseIdentity);
}

/// <summary>What the ledger records with the reservation of one submission.</summary>
/// <param name="Kind"><c>task</c> or <c>manual</c>.</param>
public sealed record SubmissionIntent(string Owner, string Kind, ReleaseIdentity Release)
{
    /// <summary>
    /// What lets this submission stand beside an earlier one of the same episode. It is not
    /// stored; without it a held identity always refuses.
    /// </summary>
    public ProperClaim? Proper { get; init; }
    public override string ToString() => nameof(SubmissionIntent);
}

/// <param name="EpisodeIdentities">The reservation identities of the episode.</param>
/// <param name="PropersAllowed">The <c>propers</c> setting of the series rule that accepted the release.</param>
public sealed record ProperClaim(string[] EpisodeIdentities, bool PropersAllowed)
{
    /// <summary>What the imported history holds as downloaded of the episode.</summary>
    public IReadOnlyList<(string Quality, int ProperCount)> Downloaded { get; init; } = [];
    public override string ToString() => nameof(ProperClaim);
}

/// <summary>
/// The state an intent moves to. <c>handed-off</c> means Transmission returned the torrent;
/// it never means that the transfer completed.
/// </summary>
public sealed record IntentOutcome
{
    internal const string ReservedState = "reserved";
    internal const string HandedOffState = "handed-off";
    internal const string NotSubmittedState = "not-submitted";
    internal const string UncertainState = "uncertain";

    private IntentOutcome(string state, string? provenance) => (State, Provenance) = (state, provenance);
    public string State { get; }
    /// <summary>How a handoff is known. Null in every other state.</summary>
    public string? Provenance { get; }

    /// <summary>This application added a new torrent.</summary>
    internal static IntentOutcome Added { get; } = new(HandedOffState, "added");
    /// <summary>The add answered that the torrent was there.</summary>
    internal static IntentOutcome Duplicate { get; } = new(HandedOffState, "duplicate");
    /// <summary>The torrent was found before anything was added.</summary>
    internal static IntentOutcome PresentBeforeAdd { get; } = new(HandedOffState, "present-before-add");
    /// <summary>A reconciliation found the torrent of an uncertain submission.</summary>
    internal static IntentOutcome Reconciled { get; } = new(HandedOffState, "reconciled");
    internal static IntentOutcome NotSubmitted { get; } = new(NotSubmittedState, null);
    internal static IntentOutcome Uncertain { get; } = new(UncertainState, null);
}

/// <summary>
/// One stored intent. No acceptance decision reads it; only the admission of a higher proper
/// beside an earlier reservation does, inside the ledger.
/// </summary>
/// <param name="Sequence">Assigned by the ledger; ascending in the order of reservation.</param>
internal sealed record StoredSubmissionIntent(long Sequence, string ExecutionId, string EntryId, string Owner, string Kind,
    string? ConfiguredSeries, string? CanonicalSeries, string? Episode, string? Quality, int? ProperCount,
    string? TitleDigest, string Endpoint, string Hash, string State, string? Provenance,
    DateTimeOffset Created, DateTimeOffset? Resolved)
{
    /// <summary>
    /// What an operator concluded about an uncertain submission: happened or not-happened.
    /// <see cref="State"/> and <see cref="Provenance"/> then say what holds now; the stored
    /// intent still says uncertain.
    /// </summary>
    public string? Recovered { get; init; }
    /// <summary>See <see cref="ReleaseIdentity.Classification"/>.</summary>
    public string? Classification { get; init; }
    internal const string OperatorProvenance = "operator-attested";
}
