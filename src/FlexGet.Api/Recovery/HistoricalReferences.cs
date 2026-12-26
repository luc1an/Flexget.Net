using System.Security.Claims;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery;

/// <summary>
/// The historical reference of one native series (S9.1 Stage 6): which kind of evidence its
/// history before the application's own activity rests on, its identity and material
/// revision, provenance, applicability, what it cannot supply, and whether it may take part
/// in ordered historical evidence. It grants nothing;
/// this descriptor remains the shared recovery and historical-context contract.
/// </summary>
/// <param name="Kind">
/// <c>verified-python-import</c>, <c>audited-native-baseline</c>, <c>reviewed-reconciliation</c>,
/// <c>unsupported</c>, <c>incomplete</c> or <c>inapplicable</c>.
/// </param>
/// <param name="Revision">The newest material reference revision; ordinary activity never moves it.</param>
/// <param name="RevisionToken">A digest of everything that identifies the reference now.</param>
internal sealed record ReferenceDescriptor(string Owner, string SeriesId, string Kind, string Scope, string? ReferenceId, long Revision,
    string RevisionToken, string? EvidenceDigest, string Provenance, string? Generation, string? AuditId, string Applicability,
    string[] RequiredAttributes, string[] Limitations, string? Refusal);

internal static class HistoricalReferences
{
    /// <summary>
    /// Whether a recorded reconciliation is still the applicable reviewed interpretation of the
    /// series (S9.1 Stages 5-7 review R3). The audit existing establishes nothing by itself:
    /// <c>applicable</c> only when its integrity, scope, source, generation and dependent
    /// evidence are unchanged; otherwise <c>superseded</c>, <c>outdated:&lt;reason&gt;</c>,
    /// <c>contradictory:&lt;reason&gt;</c>, <c>invalid:&lt;reason&gt;</c>, or
    /// <c>unverified:&lt;reason&gt;</c> when applicability cannot be established now. Ordinary
    /// observations and acquisitions record no material revision and change nothing here.
    /// </summary>
    internal static string ReconciliationApplicability(NativeStateStore state, IReleaseLedger? ledger, string owner, string seriesId,
        HistoricalReconciliation record, bool latest, CancellationToken cancellation)
    {
        if (NativeStateStore.HistoricalDigest(record.Body) != record.Digest) return "invalid:reconciliation-audit-altered";
        ReconciliationAudit? audit;
        try { audit = JsonSerializer.Deserialize<ReconciliationAudit>(record.Body, HistoricalBaselines.Json); }
        catch (JsonException) { return "invalid:reconciliation-audit-unreadable"; }
        var identity = state.Identity();
        if (audit is null || audit.Operator != owner || audit.SeriesId != seriesId || record.Owner != owner || record.SeriesId != seriesId ||
            audit.Installation != identity?.Installation || audit.State != identity?.StateId)
            return "invalid:reconciliation-audit-scope";
        if (!latest) return "superseded";
        if (audit.Contradictions.Length != 0 || audit.Outcome == "contradictory") return "contradictory:recorded";
        if (state.GetSeries(owner, seriesId, cancellation) is not { } series) return "invalid:series-unknown";
        if (series.HistoryState is not (NativeHistoryState.Incomplete or NativeHistoryState.Conflicted)) return "outdated:history-state-changed";
        var names = state.SeriesAliases(owner, seriesId, cancellation).Select(a => a.Normalized).Append(series.NormalizedName)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (!names.SequenceEqual(audit.Names)) return "outdated:identity-scope-changed";
        if (state.SourceGeneration(owner, cancellation)?.Id != audit.Generation) return "outdated:source-generation-changed";
        // Every material revision of the series after the reconciliation's own: an identity or
        // completeness change, external evidence or its status, a later reconciliation, or a
        // supported mutation (import, recovery decision, source activation) requiring review.
        var revisions = state.ReferenceRevisions(owner, seriesId);
        var own = revisions.FirstOrDefault(r => r.Kind == "historical-reconciliation" && r.Reference == record.Id);
        if (own is null) return "unverified:reference-revision-missing";
        if (revisions.FirstOrDefault(r => r.Sequence > own.Sequence) is { } later) return "outdated:historical-reference-changed:" + later.Kind;
        var withdrawn = state.ExternalStatuses(owner, seriesId).Where(s => s.Status is "withdrawn" or "disputed" or "superseded").Select(s => s.EvidenceId).ToHashSet(StringComparer.Ordinal);
        var presence = state.ExternalEvidence(owner, seriesId).Where(e => !withdrawn.Contains(e.Id)).Select(e => e.Episode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        if (!presence.SequenceEqual(audit.PresenceEpisodes)) return "outdated:external-presence-changed";
        if (ledger is IRecoveryLedger recovery && recovery.Contradictions(owner).Any(c =>
                new[] { c.ConfiguredSeries, c.CanonicalSeries }.Any(n => n is not null && names.Contains(FlexGet.Api.Series.SeriesReader.NormalizeName(n)))))
            return "contradictory:recovery-contradiction";
        // The original representation must still be the active source's, by content.
        if (state.HistoricalSources is not { } sources) return "unverified:source-unavailable";
        try
        {
            using var lease = sources.Acquire();
            if (lease.DatabasePath is not { } database || !File.Exists(database)) return "unverified:source-unavailable";
            if (HistoricalSnapshot.ContentKey(database) != audit.CurrentFingerprint) return "outdated:source-changed";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "unverified:source-unreadable"; }
        return "applicable";
    }

    private static readonly string[] Ordered = ["episode", "quality", "proper-count", "title-digest", "release-order"];

    /// <summary>Describes the reference of a series now. It writes nothing.</summary>
    internal static ReferenceDescriptor Describe(NativeStateStore state, IReleaseLedger ledger, string owner, string seriesId, CancellationToken cancellation)
    {
        var series = state.GetSeries(owner, seriesId, cancellation) ?? throw new RecoveryProblem("reference-series-unknown", 404);
        var revision = state.ReferenceSequence(owner, seriesId);
        var generation = state.SourceGeneration(owner, cancellation);
        var external = state.ExternalEvidence(owner, seriesId).Length;
        var limitations = new List<string>();
        if (external != 0) limitations.Add("external-episode-evidence-unordered");
        ReferenceDescriptor Make(string kind, string scope, string? id, string? digest, string provenance, string applicability, string[] required,
            bool orderedSource, string? refusal, string? audit = null)
        {
            var token = HistoricalBaselines.Hash(new { kind, id, revision, digest, generation = generation?.Id, applicability });
            return new(owner, seriesId, kind, scope, id, revision, token, digest, provenance, generation?.Id, audit, applicability, required,
                [.. limitations.Distinct()], external != 0 && orderedSource ? "external-episode-evidence-unordered" : refusal);
        }
        switch (series.HistoryState)
        {
            case NativeHistoryState.Complete:
            {
                var evidence = state.SourceEvidence(owner, seriesId, cancellation);
                var contradicted = generation?.Contradiction is not null || !evidence.Available;
                return Make("verified-python-import", "imported-python-history", generation?.Id, evidence.Digest, "python-source-import",
                    contradicted ? "source-evidence-" + (evidence.Refusal ?? "contradicted") : "applicable", Ordered, !contradicted,
                    contradicted ? "source-evidence-unavailable" : null);
            }
            case NativeHistoryState.InitializedEmpty:
            {
                var head = state.BaselineHead(owner, seriesId);
                var applicability = HistoricalBaselines.Applicability(state, ledger, owner, seriesId, cancellation) ?? "applicable";
                var audit = head is null ? null : HistoricalBaselines.ReadAudit(head);
                limitations.Add("bounded-knowledge-not-universal-absence");
                limitations.Add("ordered-history-from-application-activity-only");
                if (audit?.DependsOnAttestation == true) limitations.Add("depends-on-operator-attestation");
                return Make(applicability == "applicable" ? "audited-native-baseline" : "inapplicable",
                    audit is null ? "none" : "acquisitions-strictly-before:" + audit.Proposal.Cutoff.UtcDateTime.ToString("O"),
                    head?.Id, head?.Digest, audit?.DependsOnAttestation == true ? "audited-attested-baseline" : "audited-technical-baseline",
                    applicability, Ordered, applicability == "applicable", applicability == "applicable" ? null : applicability, audit: head?.Id);
            }
            case NativeHistoryState.Incomplete or NativeHistoryState.Conflicted:
            {
                var reconciliations = state.Reconciliations(owner, seriesId);
                if (reconciliations.Length != 0)
                {
                    var latest = reconciliations[^1];
                    limitations.Add("python-representation-unsupported");
                    limitations.Add("reconciliation-does-not-complete-ordered-history");
                    var applicability = ReconciliationApplicability(state, ledger, owner, seriesId, latest, latest: true, cancellation);
                    // The Python-compatible logic reads the same unsupported source rows, so no
                    // reference independent of the reconciliation itself can be built.
                    return Make("reviewed-reconciliation", "reconciled:" + latest.Outcome, latest.Id, latest.Digest, "reviewed-reconciliation",
                        applicability, Ordered, false, "ordered-history-unavailable", audit: latest.Id);
                }
                return Make("unsupported", "imported-python-history", generation?.Id, null, "python-source-import", "unsupported", Ordered, false,
                    series.HistoryState == NativeHistoryState.Conflicted ? "history-conflicted" : "history-unsupported");
            }
            default:
                limitations.Add("no-historical-reference");
                return Make("incomplete", "none", null, null, "none", "unavailable", Ordered, false, "history-not-established");
        }
    }
}

public static class HistoricalReferenceEndpoints
{
    public static void MapHistoricalReferences(this RouteGroupBuilder api)
    {
        api.MapGet("/management/native-series/{id}/reference", (string id, HttpContext c, NativeStateStore state, IExecutionHistoryStore history) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            try
            {
                using var snapshot = HistoricalSnapshot.Open();
                return Results.Ok(JsonSerializer.SerializeToElement(HistoricalReferences.Describe(state, (IReleaseLedger)history,
                    c.User.FindFirstValue(ClaimTypes.NameIdentifier)!, id, c.RequestAborted), HistoricalBaselines.Json));
            }
            catch (RecoveryProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or SqliteException or JsonException or FormatException)
            { return Results.Json(new { error = "reference-unavailable" }, statusCode: 503); }
        }).RequireAuthorization(RecoveryOperators.Policy);
    }
}
