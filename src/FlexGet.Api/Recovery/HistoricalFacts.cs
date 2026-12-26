using System.Security.Claims;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.State;

namespace FlexGet.Api.Recovery;

/// <summary>Factual, provenance-separated view. It never evaluates acceptance or replays events.</summary>
internal sealed class HistoricalFacts(NativeStateStore state, IExecutionHistoryStore history, Configuration.ImportedSources sources, TimeProvider clock)
{
    /// <summary>
    /// What one baseline chain member stands for, read from its own audit (S9.1 Stage 8): its
    /// cutoff, how each channel was established, whether it rests on attestation, and for a
    /// replacement what it superseded and how each challenge was answered. Null fields when the
    /// audit cannot be read or does not match its digest; it is then never shown as valid.
    /// </summary>
    private static object Member(BaselineHead head, string[] invalidations, string? current)
    {
        BaselineAudit? audit = null; SupersessionAudit? supersession = null;
        if (NativeStateStore.HistoricalDigest(head.Body) == head.Digest)
            try
            {
                if (head.Original) audit = JsonSerializer.Deserialize<BaselineAudit>(head.Body, HistoricalBaselines.Json);
                else { supersession = JsonSerializer.Deserialize<SupersessionAudit>(head.Body, HistoricalBaselines.Json); audit = supersession?.Replacement; }
            }
            catch (JsonException) { }
        return new
        {
            head.Id, head.Original, head.Supersedes, head.Confirmed, invalidations, current = head.Id == current,
            auditReadable = audit is not null, cutoff = audit?.Proposal.Cutoff, audit?.CutoffSemantics, dependsOnAttestation = audit?.DependsOnAttestation,
            reason = audit?.Proposal.Reason,
            channels = audit?.Channels?.Select(c => new { c.Channel, c.Basis }),
            coverage = audit?.Proposal.Coverage.Select(c => new { c.Id, c.Disposition, c.Availability, limitations = c.Limitations.Length, contradictions = c.Contradictions.Length }),
            exclusions = audit?.Proposal.Exclusions.Length,
            supersededInvalidations = supersession?.SupersededInvalidations, supersessionReason = supersession?.Reason, resolution = supersession?.Resolution
        };
    }

    internal object Read(string owner, string seriesId, CancellationToken cancellation)
    {
        using var ownership = history.AcquireExecutionLease();
        // One coherent read: baseline applicability checks inside it reuse its evidence reads,
        // and a read during which the native evidence moved is not returned (TD3).
        using var snapshot = HistoricalSnapshot.Open();
        var revisionBefore = state.ReadEvidenceRevision(owner, cancellation);
        var series = state.GetSeries(owner, seriesId, cancellation) ?? throw new RecoveryProblem("history-series-unknown", 404);
        if (history is not ExecutionHistoryStore concrete || history is not IRecoveryLedger ledger) throw new RecoveryProblem("history-store-unavailable", 503);
        var associations = state.Associations(owner);
        var events = state.ReleaseEvents(owner, cancellation);
        var observations = ledger.Observations(owner, 0, 4097);
        if (observations.Count > 4096) throw new RecoveryProblem("history-evidence-limit", 422);
        var rows = concrete.HistoricalEvidence(owner, cancellation);
        var intents = ledger.SubmissionIntents(owner);
        var related = intents.Where(i => associations.Resolve(null, i.ConfiguredSeries, i.CanonicalSeries).Concerns(seriesId)).ToArray();
        var receipts = rows["executions"].Concat(rows["execution_safety_receipts"])
            .GroupBy(r => HistoricalBaselines.S(r, "id")).Select(g => g.First())
            .Select(r => JsonSerializer.Deserialize<ExecutionRecord>(HistoricalBaselines.S(r, "body")!)!).ToArray();
        var old = new List<object>();
        foreach (var receipt in receipts)
            foreach (var entry in receipt.Entries.Where(e => !intents.Any(i => i.ExecutionId == receipt.Id && i.EntryId == e.Id)))
            {
                // A classifier or display title suggests a candidate only. No release fields
                // or discovery order are manufactured from it, including its quality/proper.
                var candidate = associations.Resolve(null, entry.Manual?.Series ?? entry.Title, null);
                if (!candidate.Concerns(seriesId)) continue;
                old.Add(new { executionId = receipt.Id, entryId = entry.Id, kind = "historical-receipt", receipt.Origin,
                    entry.Status, receiptStarted = receipt.StartedAt, candidateAssociation = candidate.Kind,
                    association = "insufficient-historical-context", candidateSeriesId = seriesId,
                    classifiedSeason = entry.Manual?.Season, classifiedEpisode = entry.Manual?.Episode, classifiedNumber = entry.Manual?.SequenceNumber,
                    releaseIdentity = "unverified", discoverySequence = (long?)null, properCount = (int?)null,
                    quality = (string?)null, titleDigest = (string?)null,
                    predatesObservations = rows["release_observation_predating"].Any(r => HistoricalBaselines.S(r, "execution_id") == receipt.Id),
                    reservations = ledger.Held(receipt.Id, entry.Id).Count });
            }
        var externalRows = state.ExternalEvidence(owner, seriesId);
        var externalStatuses = state.ExternalStatuses(owner, seriesId);
        var reconciliations = state.Reconciliations(owner, seriesId);
        // The current member of the baseline chain; every earlier member stays listed with its challenges.
        var baseline = state.BaselineHead(owner, seriesId);
        BaselineAudit? audit = baseline is null || baseline.Digest != NativeStateStore.HistoricalDigest(baseline.Body)
            ? null : HistoricalBaselines.ReadAudit(baseline);
        // The configured tasks naming the series and their filesystem scopes; null when the
        // configuration cannot be read (unknown, never "none").
        var names = state.SeriesAliases(owner, seriesId, cancellation).Select(a => a.Normalized).Append(series.NormalizedName).ToHashSet(StringComparer.Ordinal);
        var configured = Configuration.ConfiguredSeriesTasks.Read(sources, clock, cancellation)?.Where(t => t.Rules.Any(r => (r.Options.AlternateNames ?? []).Prepend(r.Name)
            .Select(SeriesReader.NormalizeName).Any(names.Contains))).ToArray();
        var unifiedInputs = UnifiedInputs.Load(state, ledger, owner, cancellation: cancellation, events: events);
        unifiedInputs = unifiedInputs with { Resolved = ConflictInventory.ApplicableDecisions(ledger, history, owner, intents, unifiedInputs.Events, cancellation) };
        var result = new
        {
            seriesId, historyState = series.HistoryState.ToString(), series.Identification, series.Origin,
            series.CanonicalName, lifecycle = series.Lifecycle.ToString().ToLowerInvariant(), series.BeginIdentifier,
            aliases = state.SeriesAliases(owner, seriesId, cancellation).Select(a => a.Alias).Order(StringComparer.Ordinal),
            configuredTasks = configured?.Select(t => t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            filesystemScopes = configured?.Where(t => t.ExistsSeries).Select(t => new { task = t.Name, taskId = t.TaskId }),
            baseline = audit is null ? null : new { baseline!.Id, baseline.Original, baseline.Supersedes, baseline.Confirmed, audit.Proposal.Cutoff, audit.CutoffSemantics,
                audit.Meaning, audit.DependsOnAttestation, audit.TechnicalFindings, applicability = HistoricalBaselines.Applicability(state, ledger, owner, seriesId, cancellation) ?? "applicable",
                coverage = audit.Proposal.Coverage.Select(c => new { c.Id, c.Disposition, c.Availability, c.Through,
                    limitations = c.Limitations.Length, contradictions = c.Contradictions.Length }) },
            importedReleases = state.EpisodeHistory(owner, seriesId, cancellation).Select(e => new { e.Identifier, e.Quality, e.ProperCount,
                e.Downloaded, e.ImportRun, e.Origin, sourceHistoryState = series.HistoryState.ToString() }),
            originalObservations = observations.Where(o => associations.Resolve(null, o.Release.ConfiguredSeries, o.Release.CanonicalSeries).Concerns(seriesId))
                .Select(o => new { o.ExecutionId, o.EntryId, o.Sequence, o.Release.Episode, o.Release.Quality, o.Release.ProperCount,
                    o.Release.TitleDigest, o.Unverified, o.BaselineRun, association = associations.Resolve(null, o.Release.ConfiguredSeries, o.Release.CanonicalSeries).Kind }),
            applicationOutcomes = related.DistinctBy(i => (i.ExecutionId, i.EntryId)).Select(i => new
            {
                i.ExecutionId, i.EntryId, i.Kind, i.State, i.Provenance, i.Created, i.Resolved, i.Episode, i.Quality, i.ProperCount, i.TitleDigest,
                association = associations.Resolve(null, i.ConfiguredSeries, i.CanonicalSeries).Kind,
                originalDiscoverySequence = observations.FirstOrDefault(o => o.ExecutionId == i.ExecutionId && o.EntryId == i.EntryId)?.Sequence,
                eventReferences = events.Where(e => e.ExecutionId == i.ExecutionId && e.EntryId == i.EntryId).Select(e => new { e.Id, e.Sequence, e.Kind, e.SeriesId, e.LedgerSequence }),
                reservations = ledger.Held(i.ExecutionId, i.EntryId).Count,
                confirmedHandoff = i.State == "handed-off", completedDownloadEstablished = false
            }),
            historicalReceipts = old,
            baselineChain = state.BaselineChain(owner, seriesId).Select(m => Member(m.Baseline, m.Invalidations, baseline?.Id)),
            // Reviewed interpretations of unsupported source rows; the original rows and
            // diagnostics stay as imported and the history state is unchanged by them.
            reconciliations = reconciliations.Select((r, i) => new { r.Id, r.Outcome, r.Confirmed, historyEffect = "history-state-unchanged",
                applicability = HistoricalReferences.ReconciliationApplicability(state, ledger, owner, seriesId, r, i == reconciliations.Length - 1, cancellation) }),
            referenceRevisions = state.ReferenceRevisions(owner, seriesId).Select(r => new { r.Sequence, r.Kind, r.Recorded }),
            externalEpisodeEvidence = externalRows.Select(e => new { e.Id, e.Episode, e.Kind, e.Recorded, e.Acquired,
                e.Quality, e.ProperCount, e.Fingerprint, attributeBasis = e.Kind == "filesystem-presence" ? "unknown" : "operator-attested",
                statusRevision = HistoricalBaselines.Hash(new { record = e, statuses = externalStatuses }),
                statuses = externalStatuses.Where(s => s.EvidenceId == e.Id).Select(s => new { s.Id, s.Status, s.SupersededBy, s.Recorded }),
                orderedRelease = false, completedDownloadEstablished = false }),
            confirmedApplicationHandoffs = related.Where(i => i.State == "handed-off").DistinctBy(i => (i.ExecutionId, i.EntryId)).Count(),
            orderedHistoryRefusals = UnifiedReleaseHistory.Read(state, unifiedInputs, owner, seriesId, cancellation).Refusals
        };
        var element = JsonSerializer.SerializeToElement(result, HistoricalBaselines.Json);
        if (state.ReadEvidenceRevision(owner, cancellation) != revisionBefore) throw new RecoveryProblem("history-evidence-changed", 409);
        return element;
    }
}

public static class HistoricalFactsEndpoints
{
    public static void MapHistoricalFacts(this RouteGroupBuilder api)
    {
        api.MapGet("/management/native-series/{id}/evidence", (string id, HttpContext c, HistoricalFacts facts) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            try { return Results.Ok(facts.Read(c.User.FindFirstValue(ClaimTypes.NameIdentifier)!, id, c.RequestAborted)); }
            catch (RecoveryProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or JsonException or FormatException)
            { return Results.Json(new { error = "history-evidence-unavailable" }, statusCode: 503); }
        }).RequireAuthorization(RecoveryOperators.Policy);
    }
}
