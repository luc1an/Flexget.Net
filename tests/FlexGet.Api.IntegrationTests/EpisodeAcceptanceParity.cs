using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using FlexGet.Core.Execution;
using FlexGet.DecisionPreview;
using FlexGet.Rss;
using FlexGet.StatefulCompatibility;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

/// <summary>Identity and history captured together by the real legacy reader. Never runtime authority.</summary>
internal sealed class VerifiedLegacyAcceptance
{
    internal string Owner { get; }
    internal string ConfiguredName { get; }
    internal LegacySeriesIdentities.Row? Identity { get; }
    internal EpisodeAcceptanceSnapshot? Snapshot { get; }
    internal string? Refusal { get; }
    /// <summary>The <c>begin</c> of the task configuration. It overrides the stored one.</summary>
    internal string? ConfiguredBegin { get; }

    private VerifiedLegacyAcceptance(string owner, string name, LegacySeriesIdentities.Row? identity,
        EpisodeAcceptanceSnapshot? snapshot, string? refusal, string? configuredBegin = null)
        => (Owner, ConfiguredName, Identity, Snapshot, Refusal, ConfiguredBegin) =
            (owner, name, identity, snapshot, refusal, configuredBegin);

    /// <summary>The caller owns source selection, authorization and source stability.</summary>
    internal static VerifiedLegacyAcceptance Read(string owner, string configuredName,
        SqliteConnection db, SqliteTransaction transaction, PreviewPlan plan, IReadOnlyList<RssEntry> entries,
        string task, string taskId, DateOnly referenceDate, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var names = plan.Pipeline.SeriesRules.Count > 0
            ? plan.Pipeline.SeriesRules.Where(r => r.Acceptance is not null).Select(r => r.Name).ToArray()
            : plan.Pipeline.EpisodeAcceptance is not null && plan.Pipeline.SeriesName is { } name ? [name] : [];
        if (names.Count(n => n == configuredName) != 1)
            return new(owner, configuredName, null, null, "configuration-not-associated");
        try
        {
            var identities = LegacySeriesIdentities.Read(db, transaction, [configuredName]);
            cancellation.ThrowIfCancellationRequested();
            if (identities.Ambiguous.Contains(configuredName) || !identities.Rows.TryGetValue(configuredName, out var identity))
                return new(owner, configuredName, null, null, "legacy-identity-unavailable");
            var read = LegacyHistory.Read(db, transaction, plan, entries, task, taskId, null, referenceDate,
                cancellation, identities);
            var histories = read.State.SeriesHistories.Concat(read.State.EpisodeAcceptance is { } single ? [single] : [])
                .Where(h => h.SeriesName == configuredName).ToArray();
            return new(owner, configuredName, identity, histories.SingleOrDefault(),
                histories.Length != 1 || !histories[0].Complete ? "legacy-history-unavailable" : null,
                plan.Pipeline.SeriesRules.SingleOrDefault(r => r.Name == configuredName)?.Begin);
        }
        catch (Exception e) when (e is SqliteException or InvalidDataException or InvalidCastException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(owner, configuredName, null, null, "legacy-read-unavailable");
        }
    }

    // Avoid accidental logging of configured names or stored evidence.
    public override string ToString() => nameof(VerifiedLegacyAcceptance);
}

internal enum AcceptanceParityStatus { Matched, Mismatched, LegacyUnavailable, NativeUnavailable, Unsupported, LimitExceeded, Cancelled }

internal sealed record AcceptanceDifference(int CandidatePosition, EntryState? LegacyDecision,
    StateReason? LegacyReason, EntryState? NativeDecision, StateReason? NativeReason, string Kind);

internal sealed record AcceptanceParityResult(AcceptanceParityStatus Status, string? SeriesReference,
    StateStatus? LegacyStatus, StateStatus? NativeStatus, int Compared, int Matching, int Differing,
    IReadOnlyList<AcceptanceDifference> Differences, string? Reason, NativeOrderingStatus? OrderingStatus);

internal sealed record NativeAcceptanceProjection(EpisodeAcceptanceSnapshot? Snapshot,
    NativeOrderingStatus? OrderingStatus, string? Refusal);

/// <summary>Read-only ordered evidence adapter. No unordered fallback and no production callers.</summary>
internal static class NativeAcceptanceAdapter
{
    internal static NativeAcceptanceProjection Read(NativeStateStore store, string owner, string seriesId,
        VerifiedLegacyAcceptance legacy, int maxRecords, CancellationToken cancellation)
    {
        if (owner != legacy.Owner || legacy.Identity is null)
            return new(null, null, "identity-not-associated");
        var canonical = store.ResolveSeries(owner, legacy.Identity.CanonicalName, cancellation);
        var configured = store.ResolveSeries(owner, legacy.ConfiguredName, cancellation);
        if (canonical is null || configured is null || canonical.Id != seriesId || configured.Id != seriesId ||
            canonical.Owner != owner || canonical.NormalizedName != SeriesReader.NormalizeName(legacy.Identity.CanonicalName) ||
            !store.HasUnambiguousSeriesIdentity(owner, seriesId, legacy.Identity.CanonicalName, legacy.ConfiguredName, cancellation))
            return new(null, null, "identity-not-associated");
        var ordered = store.OrderedHistory(owner, seriesId, cancellation);
        if (ordered.Status != NativeOrderingStatus.Ordered)
            return new(null, ordered.Status, "native-ordering-unavailable");
        if (ordered.Series?.Owner != owner || ordered.Series.Id != seriesId ||
            ordered.Series.NormalizedName != canonical.NormalizedName)
            return new(null, ordered.Status, "identity-not-associated");
        if (ordered.Releases.Count > maxRecords)
            return new(null, ordered.Status, "record-limit");
        var snapshot = ordered.Snapshot(legacy.ConfiguredName);
        // A configured begin is part of the task, not of either history. The legacy reader
        // and the pipeline apply it over the stored one, so this side has to as well.
        if (snapshot is not null && legacy.ConfiguredBegin is { } begin)
            snapshot = new(snapshot.SeriesName, snapshot.Complete, false, snapshot.SeasonPacksAbsent, snapshot.Releases, begin);
        return new(snapshot, ordered.Status, snapshot is null ? "native-identification-unsupported" : null);
    }
}

/// <summary>Explicit observation only. Uses the existing evaluator twice; never writes or submits.</summary>
internal static class EpisodeAcceptanceParity
{
    internal static AcceptanceParityResult Compare(NativeStateStore store, string owner, string seriesId,
        VerifiedLegacyAcceptance legacy, IReadOnlyList<EpisodeDecisionCandidate> candidates,
        EpisodeAcceptanceOptions options, int maxRecords = 1024, int maxDifferences = 32,
        CancellationToken cancellation = default)
    {
        StateStatus? leftStatus = null, rightStatus = null;
        NativeOrderingStatus? ordering = null;
        // The reference is derived from trusted resolution, never arbitrary caller text.
        string? reference = legacy.Owner == owner && legacy.Identity is { SeriesId: { } legacyId }
            ? "L" + legacyId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        AcceptanceParityResult Refuse(AcceptanceParityStatus status, string reason) =>
            new(status, reference, leftStatus, rightStatus, 0, 0, 0, [], reason, ordering);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (maxRecords is < 0 or > 4096 || maxDifferences is < 0 or > 256 || candidates.Count > 256)
                return Refuse(AcceptanceParityStatus.LimitExceeded, "comparison-limit");
            if (legacy.Refusal is not null || legacy.Snapshot is null)
                return Refuse(AcceptanceParityStatus.LegacyUnavailable, legacy.Refusal ?? "legacy-history-unavailable");
            // Freeze caller-owned collection so both sides see identical inputs and order.
            var input = candidates.ToArray();
            var left = EpisodeAcceptanceEvaluator.Evaluate(input, legacy.Snapshot, options, maxRecords, cancellation);
            leftStatus = left.Status;
            var projection = NativeAcceptanceAdapter.Read(store, owner, seriesId, legacy, maxRecords, cancellation);
            ordering = projection.OrderingStatus;
            if (projection.Snapshot is null)
                return Refuse(projection.Refusal == "record-limit" ? AcceptanceParityStatus.LimitExceeded :
                    AcceptanceParityStatus.NativeUnavailable, projection.Refusal!);
            // The adapter has verified this against the resolved, owner-scoped record.
            reference = seriesId;
            var right = EpisodeAcceptanceEvaluator.Evaluate(input, projection.Snapshot, options, maxRecords, cancellation);
            rightStatus = right.Status;
            cancellation.ThrowIfCancellationRequested();
            if (left.Status == StateStatus.Cancelled || right.Status == StateStatus.Cancelled)
                return Refuse(AcceptanceParityStatus.Cancelled, "evaluation-cancelled");
            if (left.Status == StateStatus.LimitExceeded || right.Status == StateStatus.LimitExceeded)
                return Refuse(AcceptanceParityStatus.LimitExceeded, "record-limit");
            if (left.Status != StateStatus.Completed || right.Status != StateStatus.Completed)
                return Refuse(AcceptanceParityStatus.Unsupported,
                    left.Status == right.Status ? "evaluation-not-completed" : "evaluation-status-differs");
            var differences = new List<AcceptanceDifference>();
            int matching = 0, differing = 0;
            for (int i = 0; i < Math.Max(input.Length, Math.Max(left.Items.Count, right.Items.Count)); i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var l = i < left.Items.Count ? left.Items[i] : null;
                var r = i < right.Items.Count ? right.Items[i] : null;
                bool covered = i < input.Length && l?.Id == input[i].Id && r?.Id == input[i].Id;
                if (covered && l!.Decision == r!.Decision && l.Reason == r.Reason) matching++;
                else
                {
                    differing++;
                    if (differences.Count < maxDifferences)
                        differences.Add(new(i + 1, l?.Decision, l?.Reason, r?.Decision, r?.Reason,
                            covered ? "decision-or-reason" : "candidate-coverage-or-order"));
                }
            }
            return new(differing == 0 ? AcceptanceParityStatus.Matched : AcceptanceParityStatus.Mismatched,
                reference, leftStatus, rightStatus, input.Length, matching, differing,
                differences.AsReadOnly(), differing == 0 ? null : "decisions-differ", ordering);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return Refuse(AcceptanceParityStatus.Cancelled, "comparison-cancelled"); }
        catch (NativeHistoryOverflowException)
        { return Refuse(AcceptanceParityStatus.LimitExceeded, "native-history-limit"); }
        catch (SqliteException)
        { return Refuse(AcceptanceParityStatus.NativeUnavailable, "native-read-failed"); }
        catch (ArgumentException)
        { return Refuse(AcceptanceParityStatus.Unsupported, "identity-or-input-unsupported"); }
    }
}
