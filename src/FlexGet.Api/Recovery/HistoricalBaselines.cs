using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Series;
using FlexGet.Api.State;
using FlexGet.Api.Simulation;
using FlexGet.ConfigurationPreview;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery;

internal sealed record CoverageChannel(string Id, string Disposition, string Availability, string Scope,
    DateTimeOffset Through, string[] References, string KnowledgeBasis, string Statement, bool SufficientKnowledge,
    string TechnicalLimitation, string[] Limitations, string[] Contradictions);
internal sealed record HistoricalExclusion(string ExecutionId, string EntryId, string Statement, string KnowledgeBasis,
    string[] References, bool SufficientKnowledge);
internal sealed record BaselineProposal(string SeriesId, DateTimeOffset Cutoff, CoverageChannel[] Coverage,
    HistoricalExclusion[] Exclusions, string Reason);
internal sealed record BaselineConfirmation(BaselineProposal Proposal, string Revision, string RequestId, bool Confirm);
/// <summary>
/// A replacement interpretation for the current, challenged member of a baseline chain
/// (S9.1 Stage 5). <c>Resolution</c> states how each recorded challenge is resolved by the
/// replacement; it is retained, and it never by itself makes anything applicable.
/// </summary>
internal sealed record SupersessionProposal(string SeriesId, string Supersedes, BaselineProposal Replacement, string Reason, string[] Resolution);
internal sealed record SupersessionConfirmation(SupersessionProposal Proposal, string Revision, string RequestId, bool Confirm);
/// <summary>The audit of a replacement baseline: what it supersedes, every challenge that member had, and the replacement's own full audit.</summary>
internal sealed record SupersessionAudit(string Supersedes, string SupersededDigest, string[] SupersededInvalidations, string Reason,
    string[] Resolution, BaselineAudit Replacement);
internal sealed record BaselineAudit(string Operator, string Installation, string Ledger, string State,
    BaselineProposal Proposal, string[] Names, string[] Tasks, string Configuration, string? Python,
    string NativeContext, string RecoveryContext, string ExclusionContext, string ProposalRevision,
    string CutoffSemantics = "acquisitions-strictly-before-cutoff", string Meaning = "bounded-admissible-knowledge-not-universal-absence",
    string[]? TechnicalFindings = null, TechnicalCoverage[]? TechnicalSources = null, bool DependsOnAttestation = true,
    ChannelBasis[]? Channels = null);
/// <summary>
/// How one coverage channel is established. <c>Basis</c> is technical-established (a
/// server-owned provider established the period and scope), operator-attested,
/// operator-attested-not-applicable or unknown. <c>Inspections</c> are findings of direct
/// inspection of available records; they are retained whatever the basis and are never by
/// themselves coverage of the historical period.
/// </summary>
internal sealed record ChannelBasis(string Channel, string Basis, string[] Inspections, string[] Providers);
internal sealed record BaselineAssessment(string Revision, string[] Refusals, string[] Names, string[] Tasks,
    string Configuration, string? Python, string NativeContext, string RecoveryContext, string ExclusionContext,
    bool DependsOnAttestation, string[] TechnicalFindings, TechnicalCoverage[] TechnicalSources, ChannelBasis[] Channels)
{
    /// <summary>
    /// Every coverage channel the policy requires of this proposal: the standard channels, each
    /// server technical source and each earlier historical source (S9.1 Stage 8, shown by a
    /// preview so an operator can address each). Not part of any audit.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] Expected { get; init; } = [];
}

internal sealed class HistoricalBaselines(NativeStateStore state, IExecutionHistoryStore history, ImportedSources sources,
    StorePairing pairing, ExecutionGate gate, SeriesImportService imports, TimeProvider clock)
{
    internal const string KnowledgeStatement = "I have sufficient knowledge of this defined channel and know of no relevant acquisitions strictly before the specified cutoff.";
    internal const string ExclusionStatement = "I have sufficient knowledge to attest that this exact execution and entry do not concern the target series or any applicable canonical or alternate name.";
    internal static readonly string[] Channels = ["python", "ledger", "activity", "manual", "external", "other"];
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 24 };
    internal static string Hash(object value) => NativeStateStore.HistoricalDigest(JsonSerializer.Serialize(value, Json));
    internal static string? S(JsonElement r, string key) => r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    internal static DateTimeOffset? Time(JsonElement r, string key) => DateTimeOffset.TryParse(S(r, key), out var t) ? t : null;
    private static bool Text(string? s, int max = 2048) => !string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Any(c => char.IsControl(c) && c is not '\n' and not '\r');

    internal static void Validate(BaselineProposal p)
    {
        if (p is null || !Text(p.SeriesId, 64) || p.Coverage is null || p.Exclusions is null || p.Coverage.Length > 64 || p.Exclusions.Length > 256 || !Text(p.Reason))
            throw new RecoveryProblem("baseline-input-invalid", 400);
        foreach (var c in p.Coverage)
            if (c is null || !Text(c.Id, 128) || !Text(c.Scope) || c.References is null || c.References.Length is 0 or > 32 || c.References.Any(r => !Text(r, 256)) ||
                c.Limitations is null || c.Contradictions is null || c.Limitations.Length > 32 || c.Contradictions.Length > 32 ||
                c.Limitations.Concat(c.Contradictions).Any(x => !Text(x))) throw new RecoveryProblem("baseline-input-invalid", 400);
        foreach (var x in p.Exclusions)
            if (x is null || !Text(x.ExecutionId, 128) || !Text(x.EntryId, 128) || !Text(x.Statement) || !Text(x.KnowledgeBasis) ||
                x.References is null || x.References.Length is 0 or > 32 || x.References.Any(r => !Text(r, 256)))
                throw new RecoveryProblem("baseline-input-invalid", 400);
        if (p.Exclusions.Select(x => (x.ExecutionId, x.EntryId)).Distinct().Count() != p.Exclusions.Length)
            throw new RecoveryProblem("baseline-input-invalid", 400);
    }

    internal async Task<object> Preview(string owner, BaselineProposal p, CancellationToken cancellation)
    {
        Validate(p);
        return await Locked(owner, () =>
        {
            var a = Assess(state, history, sources, owner, p, cancellation);
            return new { revision = a.Revision, refusals = a.Refusals, names = a.Names, tasks = a.Tasks,
                dependsOnAttestation = a.DependsOnAttestation, eligible = a.Refusals.Length == 0, channels = a.Channels,
                technicalFindings = a.TechnicalFindings, requiredChannels = a.Expected, technicalSources = Sources(a),
                cutoffSemantics = "acquisitions-strictly-before-cutoff" };
        }, cancellation);
    }

    internal async Task<object> Confirm(string owner, BaselineConfirmation c, CancellationToken cancellation)
    {
        Validate(c.Proposal);
        if (!c.Confirm || !Text(c.RequestId, 128) || !Text(c.Revision, 64)) throw new RecoveryProblem("baseline-confirmation-required", 400);
        return await Locked(owner, () =>
        {
            var old = state.Baseline(owner, c.Proposal.SeriesId);
            if (old is not null)
            {
                var audit = JsonSerializer.Deserialize<BaselineAudit>(old.Body, Json)!;
                if (old.RequestId != c.RequestId || audit.ProposalRevision != c.Revision || Hash(audit.Proposal) != Hash(c.Proposal))
                    throw new RecoveryProblem("baseline-already-established");
                return new { baselineId = old.Id, repeated = true, historyState = "initialized-empty" };
            }
            using var held = sources.Acquire();
            var assessment = Assess(state, history, sources, owner, c.Proposal, cancellation, held: held);
            if (assessment.Refusals.Length != 0) throw new RecoveryProblem("baseline-evidence-refused", 422);
            if (assessment.Revision != c.Revision) throw new RecoveryProblem("baseline-evidence-stale");
            var identity = state.Identity()!;
            var body = JsonSerializer.Serialize(new BaselineAudit(owner, identity.Installation, identity.LedgerId, identity.StateId,
                c.Proposal, assessment.Names, assessment.Tasks, assessment.Configuration, assessment.Python,
                assessment.NativeContext, assessment.RecoveryContext, assessment.ExclusionContext, c.Revision,
                TechnicalFindings: assessment.TechnicalFindings, TechnicalSources: assessment.TechnicalSources, DependsOnAttestation: assessment.DependsOnAttestation,
                Channels: assessment.Channels), Json);
            var revision = state.ReadEvidenceRevision(owner);
            var baseline = new HistoricalBaseline("HB" + Hash(new { owner, c.RequestId })[..24], owner, c.Proposal.SeriesId,
                c.RequestId, NativeStateStore.HistoricalDigest(body), body, clock.GetUtcNow());
            state.EstablishBaseline(baseline, revision, cancellation);
            return new { baselineId = baseline.Id, repeated = false, historyState = "initialized-empty" };
        }, cancellation);
    }

    /// <summary>Which channels a server technical source spoke for, and how; never its references.</summary>
    internal static object[] Sources(BaselineAssessment a) =>
        [.. a.TechnicalSources.Select(t => new { channel = t.Channel, disposition = t.Disposition, availability = t.Availability, through = t.Through })];

    internal async Task<object> Locked(string owner, Func<object> work, CancellationToken cancellation, bool requirePairing = true)
    {
        await gate.Semaphore.WaitAsync(cancellation);
        try
        {
            using var lifetime = history.AcquireExecutionLease();
            using var turn = imports.TryHold(owner) ?? throw new RecoveryProblem("series-import-busy");
            return await Task.Run(() =>
            {
                if (requirePairing && !pairing.Inspect().Paired) throw new RecoveryProblem("baseline-database-unpaired");
                return work();
            }, cancellation);
        }
        finally { gate.Semaphore.Release(); }
    }

    internal static BaselineAssessment Assess(NativeStateStore state, IExecutionHistoryStore history, ImportedSources sources,
        string owner, BaselineProposal p, CancellationToken cancellation, bool established = false, ImportedSources.Lease? held = null,
        bool reuse = false, bool reconciling = false)
    {
        Validate(p);
        HistoricalWork.Add(HistoricalWorkKind.Assessment);
        HistoricalSnapshot.Reuse(reuse, "state-integrity", () => { state.HistoricalIntegrity(); return true; });
        var record = state.GetSeries(owner, p.SeriesId, cancellation) ?? throw new RecoveryProblem("baseline-series-unknown", 404);
        if (history is not ExecutionHistoryStore concrete || history is not IRecoveryLedger ledger || history is not IPairingLedger authority)
            throw new RecoveryProblem("baseline-store-unavailable", 503);
        // One coherent read of the retained application evidence, bound to owner, ledger
        // identity and native evidence revision.
        var (rows, intents, contradictions, releaseEvidence, observations, events, checkpoint) = HistoricalSnapshot.Reuse(reuse,
            $"ledger|{owner}|{ledger.ReleaseLedgerId}|{state.ReadEvidenceRevision(owner, cancellation)}", () =>
            {
                HistoricalWork.Add(HistoricalWorkKind.LedgerRead, 4);
                return (concrete.HistoricalEvidence(owner, cancellation), ledger.SubmissionIntents(owner), ledger.Contradictions(owner),
                    ledger.ReleaseEvidence(owner), ledger.Observations(owner, 0, int.MaxValue), state.ReleaseEvents(owner, cancellation),
                    state.ObservationCheckpoint(owner, ledger.ReleaseLedgerId, cancellation));
            });
        var refusals = new HashSet<string>(StringComparer.Ordinal);
        if (p.Cutoff > state.HistoricalNow) refusals.Add("cutoff-in-future");
        // A reconciliation assesses coverage of an imported series whose history stays incomplete.
        if (reconciling ? record.HistoryState is not (NativeHistoryState.Incomplete or NativeHistoryState.Conflicted)
            : record.HistoryState != (established ? NativeHistoryState.InitializedEmpty : NativeHistoryState.None)) refusals.Add("history-ineligible");
        var paired = authority.Pairing();
        var identityNow = state.Identity();
        if (paired is null || identityNow is null || paired.Phase != "paired" || paired.Installation != identityNow.Installation ||
            paired.StateId != identityNow.StateId || paired.LedgerId != ledger.ReleaseLedgerId || identityNow.LedgerId != paired.LedgerId ||
            identityNow.Checkpoint < paired.Checkpoint || identityNow.Checkpoint > paired.Pending) refusals.Add("database-unpaired");
        if (state.ExternalEvidence(owner, p.SeriesId).Length != 0) refusals.Add("external-history-requires-review");
        var names = state.SeriesAliases(owner, p.SeriesId, cancellation).Select(a => a.Normalized).Append(record.NormalizedName).ToHashSet(StringComparer.Ordinal);
        using var lease = held is null ? sources.Acquire() : null;
        var source = held ?? lease!;
        if (source.ConfigurationPath is not { } config || !File.Exists(config) || new FileInfo(config).Length > TaskYamlMetadata.MaximumBytes)
            throw new RecoveryProblem("baseline-configuration-unavailable", 503);
        // Reused evidence is keyed by content, and what is read under the key must be that content.
        var keyed = reuse && HistoricalSnapshot.Active;
        var configurationBytes = ImportedSources.ReadConfigurationBytes(config, cancellation);
        HistoricalWork.Add(HistoricalWorkKind.ConfigurationRead);
        var configurationDigest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(configurationBytes));
        HistoricalSnapshot.Observe(config, configurationDigest);
        var configKey = keyed ? configurationDigest : "";
        var (bytes, tasks) = HistoricalSnapshot.Reuse(reuse, "configuration|" + configKey, () =>
        {
            var read = configurationBytes;
            if (keyed && "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(read)) != configKey)
                throw new RecoveryProblem("baseline-source-changed-during-assessment", 503);
            return (read, ConfiguredSeriesTasks.Read(Encoding.UTF8.GetString(read).TrimStart('﻿'), DateTimeOffset.UtcNow, cancellation));
        });
        if (tasks.Any(t => t.Rules.Count == 0)) refusals.Add("configuration-unavailable");
        int count;
        do
        {
            count = names.Count;
            foreach (var rule in tasks.SelectMany(t => t.Rules).Where(r => (r.Options.AlternateNames ?? []).Prepend(r.Name).Select(SeriesReader.NormalizeName).Any(names.Contains)))
                foreach (var spelling in (rule.Options.AlternateNames ?? []).Prepend(rule.Name)) names.Add(SeriesReader.NormalizeName(spelling));
        } while (count != names.Count);
        var referring = tasks.Where(t => t.Rules.Any(r => (r.Options.AlternateNames ?? []).Prepend(r.Name).Select(SeriesReader.NormalizeName).Any(names.Contains))).ToArray();
        foreach (var t in referring)
            foreach (var r in t.Rules.Where(r => (r.Options.AlternateNames ?? []).Prepend(r.Name).Select(SeriesReader.NormalizeName).Any(names.Contains)))
                foreach (var n in (r.Options.AlternateNames ?? []).Prepend(r.Name))
                {
                    if (state.ResolveSeries(owner, r.Name, cancellation)?.Id != record.Id) refusals.Add("identity-ambiguous");
                    names.Add(SeriesReader.NormalizeName(n));
                    if (state.ResolveSeries(owner, n, cancellation) is { } other && other.Id != record.Id) refusals.Add("identity-ambiguous");
                }
        if (referring.Length == 0) refusals.Add("series-not-configured");
        var mounts = state.HistoricalConfiguration["FLEXGET_SERIES_MOUNTS"] ?? "";
        foreach (var task in referring.Where(t => t.ExistsSeries))
        {
            var verified = HistoricalSnapshot.Reuse(reuse, $"filesystem|{configKey}|{task.TaskId}|{mounts}", () =>
            {
                var expanded = TaskPreviewReader.Select(Encoding.UTF8.GetString(bytes).TrimStart('﻿'), task.TaskId, cancellation).Expansion.Configuration;
                var probe = MountedSeriesInventory.Inspect(expanded, state.HistoricalConfiguration, cancellation); HistoricalWork.Add(HistoricalWorkKind.FilesystemScan);
                return FilesystemProvenance.Verified(probe.Provenance);
            });
            if (!verified) refusals.Add("required-filesystem-unavailable");
        }
        if (state.ListSeries(owner, cancellation).Any(s => s.Id != record.Id && names.Contains(s.NormalizedName))) refusals.Add("identity-ambiguous");
        if (authority.OutstandingSeriesAuthority() is not null ||
            state.FrozenSeries().Any(f => state.GetSeries(f.Owner, f.SeriesId, cancellation) is not { } s || names.Contains(s.NormalizedName)))
            refusals.Add("authority-protected");
        // The controlled transition retires Python as an execution source for its migration owner.
        // Keep a sealed baseline's recorded provenance; all native/context/invalidation checks still apply.
        var nativeAuthority = concrete.InstallationAuthority() is { Authority: ExecutionHistoryStore.NativeAuthority } installation && installation.Owner == owner;
        string? python = nativeAuthority && established && state.BaselineHead(owner, p.SeriesId) is { } establishedHead
            ? ReadAudit(establishedHead).Python : null;
        if (!nativeAuthority && source.DatabasePath is { } database)
        {
            if (!File.Exists(database)) throw new RecoveryProblem("baseline-required-source-unavailable", 503);
            var sourceKey = keyed ? HistoricalSnapshot.ContentKey(database) : "";
            var extracted = HistoricalSnapshot.Reuse(reuse, "python|" + sourceKey, () =>
            {
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
                {
                    db.Open(); using var q = db.CreateCommand(); q.CommandText = "PRAGMA query_only=ON; PRAGMA integrity_check";
                    if (q.ExecuteScalar() as string != "ok") throw new RecoveryProblem("baseline-source-integrity", 503);
                    HistoricalWork.Add(HistoricalWorkKind.SourceIntegrityCheck);
                }
                var extraction = LegacySeriesExtractor.Extract(database, cancellation); HistoricalWork.Add(HistoricalWorkKind.PythonExtraction);
                if (!LegacySeriesImporter.Trusted(extraction)) throw new RecoveryProblem("baseline-source-unreadable", 503);
                if (keyed && extraction.SourceFingerprint != sourceKey) throw new RecoveryProblem("baseline-source-changed-during-assessment", 503);
                return (extraction.SourceFingerprint, Names: extraction.Series.SelectMany(s => s.Aliases.Select(a => a.Normalized).Prepend(s.NormalizedName))
                    .ToHashSet(StringComparer.Ordinal));
            });
            python = extracted.SourceFingerprint;
            // Under reconciliation the Python identity is the representation being reviewed; its
            // rows are accounted for by the reconciliation itself, not ignored.
            if (extracted.Names.Overlaps(names) && !reconciling) refusals.Add("python-identity-present-use-import");
        }
        var technicalSources = state.HistoricalCoverage?.Inspect(owner, p.SeriesId, names.Order(StringComparer.Ordinal).ToArray(), p.Cutoff, cancellation) ?? [];
        if (technicalSources.Length > 64) throw new RecoveryProblem("baseline-technical-source-limit", 503);
        foreach (var technical in technicalSources)
        {
            if (technical is null || !Text(technical.Channel, 128) || !Text(technical.Scope) || technical.References is null ||
                technical.Findings is null || technical.Contradictions is null || technical.References.Length > 32 || technical.Findings.Length > 32 ||
                technical.Contradictions.Length > 32 || technical.References.Any(r => !Text(r, 256)) ||
                technical.Findings.Concat(technical.Contradictions).Any(r => !Text(r)))
                throw new RecoveryProblem("baseline-technical-source-invalid", 503);
            if (technical.Availability is "temporarily-unavailable" or "unreadable" || technical.Contradictions.Length != 0 || technical.Disposition == "contradictory")
                refusals.Add("technical-source-refused");
            if (technical.Through != p.Cutoff || string.IsNullOrWhiteSpace(technical.Fingerprint) || technical.References.Length == 0)
                refusals.Add("technical-source-scope-invalid");
        }
        var expected = Channels.Concat(technicalSources.Select(s => s.Channel)).Concat(state.ImportRuns(owner).Select(r => r.SourceFingerprint).Where(f => f is not null && f != python)
            .Select(f => "historical-source:" + f)).Distinct(StringComparer.Ordinal).ToArray();
        if (p.Coverage.Select(c => c.Id).Distinct().Count() != p.Coverage.Length || expected.Any(id => !p.Coverage.Any(c => c.Id == id))) refusals.Add("coverage-missing");
        // Direct inspection of available records. These findings are retained whether the
        // channel is technically established or attested, and never establish by themselves
        // coverage of the historical period: a current Python snapshot need not retain every
        // series it ever held, the ledger retains only what happened after it existed, and
        // activity predating durable observations left no observation records.
        var predating = rows["release_observation_predating"].Length;
        var inspections = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["python"] = python is null ? ["python-current:not-configured"]
                : ["python-current:integrity-ok", "python-current:readable-identity-absent:" + python, "python-current:historical-retention-unestablished"],
            ["ledger"] = ["execution-ledger:integrity-ok", "retained-intents:" + intents.Count,
                "retained-receipts:" + (rows["executions"].Length + rows["execution_safety_receipts"].Length), "ledger:pre-retention-period-unestablished"],
            ["activity"] = ["retained-observations:" + observations.Count, "executions-predating-durable-observation:" + predating,
                "activity:pre-observation-period-unestablished"],
        };
        bool ProviderEstablished(string channel)
        {
            var provided = technicalSources.Where(t => t.Channel == channel).ToArray();
            return provided.Length != 0 && provided.All(t => t.Disposition == "technical" && t.Availability == "available" &&
                t.Contradictions.Length == 0 && t.Through == p.Cutoff && !string.IsNullOrWhiteSpace(t.Fingerprint) && t.References.Length != 0);
        }
        var channels = new List<ChannelBasis>();
        foreach (var c in p.Coverage)
        {
            if ((c.Id is "ledger" or "activity" || c.Id == "python" && python is not null) && c.Availability != "available") refusals.Add("available-source-misclassified");
            if (c.Id.StartsWith("historical-source:", StringComparison.Ordinal) && c.Availability == "available") refusals.Add("historical-source-inspection-required");
            if (c.Through != p.Cutoff || c.Contradictions.Length != 0) refusals.Add("coverage-contradictory");
            if (c.Availability is not ("available" or "historically-unavailable" or "not-applicable") || c.Disposition is "unknown" or "temporarily-unavailable" or "contradictory") refusals.Add("coverage-unavailable");
            string basis;
            if (c.Disposition is "attested" or "not-applicable")
            {
                var admissible = c.SufficientKnowledge && c.Statement == KnowledgeStatement && Text(c.KnowledgeBasis) && Text(c.TechnicalLimitation);
                if (!admissible) refusals.Add("operator-knowledge-insufficient");
                basis = !admissible ? "unknown" : c.Disposition == "attested" ? "operator-attested" : "operator-attested-not-applicable";
            }
            // Technical coverage requires server-established evidence of the historical period
            // and acquisition scope of this channel. A caller's label, and direct inspection of
            // the records that happen to be retained, are not such evidence.
            else if (c.Disposition == "technical" && c.Availability == "available" && ProviderEstablished(c.Id) && !(c.Id == "python" && python is null))
                basis = "technical-established";
            else { refusals.Add("technical-coverage-not-established"); basis = "unknown"; }
            channels.Add(new(c.Id, basis, inspections.GetValueOrDefault(c.Id) ??
                (c.Id.StartsWith("historical-source:", StringComparison.Ordinal) ? ["historical-source:not-retained"] : ["no-server-inspection-available"]),
                technicalSources.Where(t => t.Channel == c.Id).Select(t => t.Fingerprint).ToArray()));
        }
        bool Match(string? n) => n is not null && names.Contains(SeriesReader.NormalizeName(n));
        bool Unattributed(StoredSubmissionIntent i) => i.ConfiguredSeries is null && i.CanonicalSeries is null;
        bool Mine(StoredSubmissionIntent i) => Match(i.ConfiguredSeries) || Match(i.CanonicalSeries);
        bool Concerns(NativeReleaseEvent e) => e.SeriesId == p.SeriesId || Match(e.ConfiguredSeries) || Match(e.CanonicalSeries);
        bool Admissible(HistoricalExclusion? x) => x is not null && x.SufficientKnowledge && x.Statement == ExclusionStatement;
        var intentsByEntry = intents.GroupBy(i => (i.ExecutionId, i.EntryId)).ToDictionary(g => g.Key, g => g.ToArray());
        var exclusionsByEntry = p.Exclusions.ToDictionary(x => (x.ExecutionId, x.EntryId));
        var eventsByEntry = events.ToLookup(e => (e.ExecutionId, e.EntryId));
        var observationsByEntry = observations.ToLookup(o => (o.ExecutionId, o.EntryId));
        // A confirmed addition by this application, wholly at or after the cutoff: the torrent
        // did not exist in the client before this submission, and the submission itself began
        // no earlier than the cutoff. Nothing else establishes acquisition chronology; the
        // creation, receipt completion or projection time of a record is never used instead.
        bool NewAddition(StoredSubmissionIntent i) => i.State == IntentOutcome.HandedOffState && i.Provenance == "added" &&
            i.Recovered is null && i.Resolved is { } resolved && i.Created >= p.Cutoff && resolved >= i.Created;
        var usedExclusions = new List<string>();
        foreach (var i in intents)
        {
            bool mine = Mine(i), unknown = Unattributed(i);
            if (!mine && !unknown) continue;
            if (unknown && exclusionsByEntry.TryGetValue((i.ExecutionId, i.EntryId), out var exclusion))
            {
                // A specific exclusion may resolve attribution only; it cannot settle an
                // unresolved outcome or contradict retained evidence naming the target.
                bool contradicted = eventsByEntry[(i.ExecutionId, i.EntryId)].Any(Concerns) ||
                    observationsByEntry[(i.ExecutionId, i.EntryId)].Any(o => Match(o.Release.ConfiguredSeries) || Match(o.Release.CanonicalSeries));
                if (!Admissible(exclusion) || contradicted) refusals.Add("historical-applicability-unresolved");
                else if (i.State is IntentOutcome.ReservedState or IntentOutcome.UncertainState) refusals.Add("outcome-unresolved");
                else usedExclusions.Add(Hash(new { intent = new { i.ExecutionId, i.EntryId, i.State, i.Provenance, i.Recovered, i.Hash, i.Endpoint, i.Created, i.Resolved }, exclusion }));
                continue;
            }
            if (i.State is IntentOutcome.ReservedState or IntentOutcome.UncertainState && (!established || i.Created < p.Cutoff)) refusals.Add("outcome-unresolved");
            if (i.State != IntentOutcome.HandedOffState) continue;
            if (unknown && i.Created < p.Cutoff) refusals.Add("attribution-unresolved");
            if (i.Resolved is null || i.Created < p.Cutoff) { refusals.Add("prior-or-uncertain-acquisition"); continue; }
            if (NewAddition(i)) continue;
            // An existing torrent (duplicate, present before the add, or found by reconciliation)
            // is subsequent only when an earlier confirmed addition of this application, itself
            // wholly after the cutoff, created it before this outcome. A recovered (operator
            // attested) outcome has no chronology of its own.
            bool chained = i.Recovered is null && i.Provenance is "duplicate" or "present-before-add" or "reconciled" && i.Resolved >= i.Created &&
                intents.Any(old => old.Sequence < i.Sequence && old.Hash == i.Hash && old.Endpoint == i.Endpoint && NewAddition(old) && old.Resolved <= i.Resolved);
            if (!chained) refusals.Add("acquisition-timing-unestablished");
        }
        foreach (var row in rows["executions"].Concat(rows["execution_safety_receipts"]).GroupBy(r => S(r, "id")).Select(g => g.First()))
        {
            var receipt = JsonSerializer.Deserialize<ExecutionRecord>(S(row, "body")!) ?? throw new InvalidDataException();
            foreach (var entry in receipt.Entries.Where(e => e.Status is "submitted" or "submitting" or "uncertain" or "reconciliation-required"))
            {
                if (intentsByEntry.ContainsKey((receipt.Id, entry.Id))) continue;
                if (entry.Status != "submitted") refusals.Add("outcome-unresolved");
                var exclusion = exclusionsByEntry.GetValueOrDefault((receipt.Id, entry.Id));
                if (!Admissible(exclusion) || Match(entry.Manual?.Series)) refusals.Add("historical-applicability-unresolved");
                else usedExclusions.Add(Hash(new { execution = receipt.Id, entry = entry.Id, entry.Status, entry.Manual, exclusion }));
            }
        }
        foreach (var reservation in rows["submission_reservations"].Where(r => !intentsByEntry.ContainsKey((S(r, "execution_id")!, S(r, "entry_id")!))))
        {
            var exclusion = exclusionsByEntry.GetValueOrDefault((S(reservation, "execution_id")!, S(reservation, "entry_id")!));
            if (!Admissible(exclusion)) refusals.Add("historical-applicability-unresolved");
            else usedExclusions.Add(Hash(new { reservation, exclusion }));
        }
        foreach (var exclusion in p.Exclusions)
        {
            var key = (exclusion.ExecutionId, exclusion.EntryId);
            intentsByEntry.TryGetValue(key, out var referenced);
            if (!rows["executions"].Concat(rows["execution_safety_receipts"]).Any(r => S(r, "id") == exclusion.ExecutionId) &&
                !rows["submission_reservations"].Any(r => S(r, "execution_id") == exclusion.ExecutionId && S(r, "entry_id") == exclusion.EntryId) &&
                !(referenced is not null && referenced.All(Unattributed))) refusals.Add("exclusion-reference-invalid");
            // An exclusion cannot detach an entry that retained evidence attributes to the target.
            if (referenced is not null && referenced.Any(Mine) || eventsByEntry[key].Any(Concerns)) refusals.Add("exclusion-contradicted");
        }
        if (contradictions.Any(c => Match(c.ConfiguredSeries) || Match(c.CanonicalSeries))) refusals.Add("recovery-contradiction");
        if (events.Any(e => Concerns(e) && e.Refusal is not null)) refusals.Add("event-unverified");
        if (events.Any(e => e.SeriesId is not null && e.SeriesId != p.SeriesId && (Match(e.ConfiguredSeries) || Match(e.CanonicalSeries)))) refusals.Add("identity-contradictory");
        if (releaseEvidence.ReceiptConflicts.Any(i => Match(i.ConfiguredSeries) || Match(i.CanonicalSeries))) refusals.Add("receipt-intent-contradiction");
        // Projected facts must rest on retained ledger facts: a handoff event concerning the
        // target needs its own intent with compatible attribution and outcome, and an
        // observation event its own original observation.
        foreach (var e in events.Where(e => e.IsHandoff && Concerns(e)))
        {
            if (e.LedgerId != ledger.ReleaseLedgerId) { refusals.Add("event-ledger-foreign"); continue; }
            if (!intentsByEntry.TryGetValue((e.ExecutionId, e.EntryId), out var owned)) { refusals.Add("handoff-event-without-intent"); continue; }
            if (owned.Any(i => !Mine(i) && !Unattributed(i))) refusals.Add("identity-contradictory");
            if (owned.Any(i => i.State != IntentOutcome.HandedOffState)) refusals.Add("handoff-outcome-contradictory");
        }
        foreach (var e in events.Where(e => e.IsObservation && Concerns(e)))
        {
            if (e.LedgerId != ledger.ReleaseLedgerId) { refusals.Add("event-ledger-foreign"); continue; }
            if (!observationsByEntry[(e.ExecutionId, e.EntryId)].Any(o => o.Sequence == e.LedgerSequence)) refusals.Add("observation-event-without-record");
        }
        var observationEvents = events.Where(e => e.IsObservation && e.LedgerId == ledger.ReleaseLedgerId)
            .ToLookup(e => (e.ExecutionId, e.EntryId, e.LedgerSequence));
        foreach (var observation in observations.Where(o => Match(o.Release.ConfiguredSeries) || Match(o.Release.CanonicalSeries)))
            if (observation.Unverified is not null || observation.Sequence > checkpoint || !observationEvents[(observation.ExecutionId, observation.EntryId, observation.Sequence)].Any(e =>
                e.Episode == observation.Release.Episode && e.TitleDigest == observation.Release.TitleDigest && e.Quality == observation.Release.Quality && e.ProperCount == observation.Release.ProperCount))
                refusals.Add("observation-projection-unverified");
        foreach (var intent in intents.Where(i => Mine(i) && i.State == IntentOutcome.HandedOffState))
            if (!eventsByEntry[(intent.ExecutionId, intent.EntryId)].Any(e => e.IsHandoff && e.LedgerId == ledger.ReleaseLedgerId &&
                e.Episode == intent.Episode && e.TitleDigest == intent.TitleDigest && e.Quality == intent.Quality && e.ProperCount == intent.ProperCount))
                refusals.Add("handoff-projection-unverified");
        var native = Hash(new { record.Id, record.CanonicalName, record.Identification, record.BeginIdentifier,
            names = names.Order(StringComparer.Ordinal).ToArray(), technicalSources, mediaMappings = Hash(mounts), generation = state.SourceGeneration(owner), identity = state.Identity() is { } identity ? new { identity.Installation, identity.StateId, identity.LedgerId } : null });
        var recovery = Hash(rows["recovery_dispositions"]);
        var exclusions = Hash(usedExclusions.Order(StringComparer.Ordinal).ToArray());
        var cfg = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var revision = Hash(new { p, cfg, python, native, recovery, exclusions, rows, events,
            revision = state.ReadEvidenceRevision(owner), pairing = authority.Pairing() });
        return new(revision, refusals.Order(StringComparer.Ordinal).ToArray(), names.Order(StringComparer.Ordinal).ToArray(), referring.Select(t => t.Name).Order(StringComparer.Ordinal).ToArray(),
            cfg, python, native, recovery, exclusions, p.Coverage.Any(c => c.Disposition is "attested" or "not-applicable") || p.Exclusions.Length != 0,
            ["native-state:integrity-ok", "execution-ledger:integrity-ok", "pairing:checked", nativeAuthority ? "python:retired-after-native-transition" : python is null ? "python-current:not-configured" : "python-current:readable-identity-absent:" + python,
             "retained-intents:" + intents.Count, "retained-observations:" + observations.Count, "retained-events:" + events.Count,
             "projection-checkpoint:" + checkpoint, "historical-exclusions:" + p.Exclusions.Length, "executions-predating-durable-observation:" + predating],
            technicalSources, [.. channels]) { Expected = expected };
    }

    /// <summary>
    /// Side-effect free: a read never writes an invalidation. Within an open
    /// <see cref="HistoricalSnapshot"/> the evidence read by one operation is reused, while
    /// applicability itself is decided afresh for this baseline.
    /// </summary>
    internal static string? Applicability(NativeStateStore state, IReleaseLedger ledger, string owner, string seriesId, CancellationToken cancellation, ImportedSources.Lease? sourceLease = null)
    {
        HistoricalWork.Add(HistoricalWorkKind.Applicability);
        // The current member of the baseline chain: a superseded member never applies again.
        var baseline = state.BaselineHead(owner, seriesId);
        if (baseline is null || NativeStateStore.HistoricalDigest(baseline.Body) != baseline.Digest) return "baseline-audit-unavailable";
        if (state.BaselineInvalidations(owner, seriesId).Length != 0) return "baseline-inapplicable";
        try
        {
            var audit = ReadAudit(baseline);
            if (audit is null || audit.Proposal is null || audit.Operator != owner || audit.Installation != state.Identity()?.Installation || audit.Ledger != ledger.ReleaseLedgerId || audit.State != state.Identity()?.StateId || audit.Proposal.SeriesId != seriesId || ledger is not IExecutionHistoryStore history || state.HistoricalSources is null)
                return "baseline-audit-invalid";
            var a = Assess(state, history, state.HistoricalSources, owner, audit.Proposal, cancellation, established: true, held: sourceLease, reuse: true);
            if (a.Refusals.Length != 0 || audit.Configuration != a.Configuration || audit.Python != a.Python || audit.NativeContext != a.NativeContext ||
                audit.RecoveryContext != a.RecoveryContext || audit.ExclusionContext != a.ExclusionContext) return "baseline-context-changed";
            return null;
        }
        catch (RecoveryProblem) { return "baseline-evidence-unavailable"; }
        catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or InvalidOperationException or ArgumentException or JsonException or FormatException)
        { return "baseline-evidence-unavailable"; }
    }

    /// <summary>The baseline audit a chain member stands for: its own, or a replacement's.</summary>
    internal static BaselineAudit ReadAudit(BaselineHead head) => head.Original
        ? JsonSerializer.Deserialize<BaselineAudit>(head.Body, Json)!
        : JsonSerializer.Deserialize<SupersessionAudit>(head.Body, Json)!.Replacement;

    /// <summary>What a replacement interprets: cutoff, every channel's assessment and the exact exclusions; never reason text.</summary>
    private static string Interpretation(BaselineProposal p) => Hash(new
    {
        p.Cutoff,
        coverage = p.Coverage.Select(c => new { c.Id, c.Disposition, c.Availability, c.Scope, c.Through, c.References, c.KnowledgeBasis, c.TechnicalLimitation, c.Limitations }),
        exclusions = p.Exclusions.Select(x => new { x.ExecutionId, x.EntryId, x.KnowledgeBasis, x.References })
    });

    private static void Validate(SupersessionProposal p)
    {
        if (p is null || !Text(p.SeriesId, 64) || !Text(p.Supersedes, 64) || p.Replacement is null || !Text(p.Reason) ||
            p.Resolution is null || p.Resolution.Length is 0 or > 32 || p.Resolution.Any(r => !Text(r)) || p.Replacement.SeriesId != p.SeriesId)
            throw new RecoveryProblem("supersession-input-invalid", 400);
        Validate(p.Replacement);
    }

    /// <summary>
    /// Assesses a replacement against current evidence with the approved admissibility policy,
    /// as for a first baseline, and adds what supersession itself requires: the superseded
    /// member is the current one, it carries a recorded challenge, and the replacement is a
    /// different interpretation or rests on different evidence.
    /// </summary>
    private (BaselineAssessment Assessment, BaselineHead Head, string[] Invalidations, string[] Refusals, string Revision) AssessSupersession(
        string owner, SupersessionProposal p, CancellationToken cancellation, ImportedSources.Lease? held = null)
    {
        var head = state.BaselineHead(owner, p.SeriesId) ?? throw new RecoveryProblem("supersession-no-baseline", 404);
        var invalidations = state.BaselineInvalidations(owner, p.SeriesId);
        var a = Assess(state, history, sources, owner, p.Replacement, cancellation, established: true, held: held);
        var refusals = a.Refusals.ToHashSet(StringComparer.Ordinal);
        if (head.Id != p.Supersedes) refusals.Add("supersession-stale");
        var previous = ReadAudit(head);
        // Only a recorded challenge permits a replacement; reassess first when context changed.
        // The current member is assessed under the same source lease, never a second one.
        if (invalidations.Length == 0)
        {
            var current = Assess(state, history, sources, owner, previous.Proposal, cancellation, established: true, held: held);
            var applicable = current.Refusals.Length == 0 && previous.Configuration == current.Configuration && previous.Python == current.Python &&
                previous.NativeContext == current.NativeContext && previous.RecoveryContext == current.RecoveryContext && previous.ExclusionContext == current.ExclusionContext;
            refusals.Add(applicable ? "supersession-not-required" : "supersession-challenge-not-recorded");
        }
        // Acknowledging a challenge and restoring the same interpretation is not a new one. Only
        // precautionary fences (an import, recovery decision or source activation that required
        // review) may be answered by the same interpretation, after a full fresh assessment found
        // the evidence it rests on unchanged; a detected change or contradiction never can.
        var fencesOnly = invalidations.Length != 0 && invalidations.All(r => r.EndsWith("-review-required", StringComparison.Ordinal));
        if (!fencesOnly && Interpretation(previous.Proposal) == Interpretation(p.Replacement) && previous.Configuration == a.Configuration &&
            previous.Python == a.Python && previous.NativeContext == a.NativeContext && previous.RecoveryContext == a.RecoveryContext &&
            previous.ExclusionContext == a.ExclusionContext)
            refusals.Add("supersession-identical-interpretation");
        var revision = Hash(new { p, assessment = a.Revision, head = head.Id, head.Digest, invalidations });
        return (a, head, invalidations, refusals.Order(StringComparer.Ordinal).ToArray(), revision);
    }

    internal async Task<object> PreviewSupersession(string owner, SupersessionProposal p, CancellationToken cancellation)
    {
        Validate(p);
        return await Locked(owner, () =>
        {
            var (a, head, invalidations, refusals, revision) = AssessSupersession(owner, p, cancellation);
            return new { revision, refusals, eligible = refusals.Length == 0, supersedes = head.Id, supersededInvalidations = invalidations,
                channels = a.Channels, technicalFindings = a.TechnicalFindings, dependsOnAttestation = a.DependsOnAttestation,
                requiredChannels = a.Expected, technicalSources = Sources(a),
                cutoffSemantics = "acquisitions-strictly-before-cutoff" };
        }, cancellation);
    }

    internal async Task<object> ConfirmSupersession(string owner, SupersessionConfirmation c, CancellationToken cancellation)
    {
        Validate(c.Proposal);
        if (!c.Confirm || !Text(c.RequestId, 128) || !Text(c.Revision, 64)) throw new RecoveryProblem("supersession-confirmation-required", 400);
        return await Locked(owner, () =>
        {
            if (state.BaselineChain(owner, c.Proposal.SeriesId).Select(m => m.Baseline).FirstOrDefault(m => m.RequestId == c.RequestId) is { } done)
            {
                if (done.Original) throw new RecoveryProblem("supersession-request-reused");
                var stored = JsonSerializer.Deserialize<SupersessionAudit>(done.Body, Json)!;
                if (stored.Replacement.ProposalRevision != c.Revision || Hash(stored.Replacement.Proposal) != Hash(c.Proposal.Replacement) ||
                    stored.Supersedes != c.Proposal.Supersedes)
                    throw new RecoveryProblem("supersession-request-reused");
                return new { baselineId = done.Id, repeated = true, supersedes = done.Supersedes };
            }
            using var held = sources.Acquire();
            var (a, head, invalidations, refusals, revision) = AssessSupersession(owner, c.Proposal, cancellation, held);
            if (refusals.Length != 0) throw new RecoveryProblem("supersession-evidence-refused", 422);
            if (revision != c.Revision) throw new RecoveryProblem("supersession-evidence-stale");
            var identity = state.Identity()!;
            var replacement = new BaselineAudit(owner, identity.Installation, identity.LedgerId, identity.StateId, c.Proposal.Replacement,
                a.Names, a.Tasks, a.Configuration, a.Python, a.NativeContext, a.RecoveryContext, a.ExclusionContext, c.Revision,
                TechnicalFindings: a.TechnicalFindings, TechnicalSources: a.TechnicalSources, DependsOnAttestation: a.DependsOnAttestation, Channels: a.Channels);
            var body = JsonSerializer.Serialize(new SupersessionAudit(head.Id, head.Digest, invalidations, c.Proposal.Reason, c.Proposal.Resolution, replacement), Json);
            var record = new BaselineHead("HS" + Hash(new { owner, c.RequestId })[..24], owner, c.Proposal.SeriesId, c.RequestId,
                NativeStateStore.HistoricalDigest(body), body, clock.GetUtcNow(), false, head.Id);
            state.SupersedeBaseline(record, state.ReadEvidenceRevision(owner), cancellation);
            return new { baselineId = record.Id, repeated = false, supersedes = head.Id };
        }, cancellation);
    }

    /// <summary>The caller owns the coordinated boundary (gate, ledger lifetime and this owner's import turn).</summary>
    private void ReassessHeld(string owner, string seriesId, CancellationToken cancellation)
    {
        // An already recorded challenge needs no further record.
        if (history is IReleaseLedger ledger && Applicability(state, ledger, owner, seriesId, cancellation) is { } reason and not "baseline-inapplicable")
            state.InvalidateBaseline(owner, seriesId, reason);
    }

    /// <summary>
    /// Explicit reassessment through the coordinated boundary: no execution, confirmation,
    /// recovery decision, authority operation or import of this owner runs meanwhile. It does
    /// not require pairing, because recording a challenge only ever restricts a baseline.
    /// </summary>
    internal Task<object> Reassess(string owner, string seriesId, CancellationToken cancellation)
    {
        if (!Text(seriesId, 64)) throw new RecoveryProblem("baseline-input-invalid", 400);
        return Locked(owner, () =>
        {
            ReassessHeld(owner, seriesId, cancellation);
            return new { applicable = Applicability(state, (IReleaseLedger)history, owner, seriesId, cancellation) is null };
        }, cancellation, requirePairing: false);
    }

    /// <summary>How long a reassessment after a completed change waits for the boundary before deferring.</summary>
    internal TimeSpan ReassessmentWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Invoked at the existing change notification boundary after a change, never by GET
    /// readers. A caller that already owns the boundary names its owner, and nothing is
    /// acquired again for that owner (the gate is not reentrant). Any other caller acquires
    /// it, waiting at most <see cref="ReassessmentWait"/>. Baselines that cannot be reassessed
    /// now (boundary busy, another owner's import running) are deferred: supported material
    /// mutations have already fenced before mutating, and current context checks still refuse
    /// a changed baseline dynamically.
    /// </summary>
    /// <returns>The number of baselines deferred.</returns>
    internal int ReassessAll(CancellationToken cancellation, string? boundaryOwner = null)
    {
        // Without any baseline there is nothing to reassess and no reason to wait for the boundary.
        if (state.BaselineSubjects().Length == 0) return 0;
        var held = boundaryOwner is not null;
        if (!held && !gate.Semaphore.Wait(ReassessmentWait, cancellation)) return state.BaselineSubjects().Length;
        try
        {
            using var lifetime = held ? null : history.AcquireExecutionLease();
            using var snapshot = HistoricalSnapshot.Open();
            var deferred = 0;
            foreach (var subject in state.BaselineSubjects())
            {
                cancellation.ThrowIfCancellationRequested();
                using var turn = subject.Owner == boundaryOwner ? null : imports.TryHold(subject.Owner);
                if (subject.Owner != boundaryOwner && turn is null) { deferred++; continue; }
                ReassessHeld(subject.Owner, subject.Series, cancellation);
            }
            return deferred;
        }
        finally { if (!held) gate.Semaphore.Release(); }
    }
}

public static class HistoricalBaselineEndpoints
{
    public static void MapHistoricalBaselines(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/management/native-baselines").RequireAuthorization(RecoveryOperators.Policy);
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(ctx); }
            catch (RecoveryProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (OperationCanceledException) { return Results.Json(new { error = "baseline-cancelled" }, statusCode: 408); }
            catch (ExecutionProblem) { return Results.Json(new { error = "baseline-input-invalid" }, statusCode: 400); }
            catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or InvalidOperationException or ArgumentException or JsonException or FormatException)
            { return Results.Json(new { error = "baseline-unavailable" }, statusCode: 503); }
        });
        string Owner(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
        group.MapPost("/preview", async (HttpContext c, HistoricalBaselines service) =>
            Results.Ok(await service.Preview(Owner(c), await ExecutionEndpoints.Read<BaselineProposal>(c, 65536, 16), c.RequestAborted)));
        group.MapPost("/confirm", async (HttpContext c, HistoricalBaselines service) =>
            Results.Ok(await service.Confirm(Owner(c), await ExecutionEndpoints.Read<BaselineConfirmation>(c, 65536, 16), c.RequestAborted)));
        group.MapPost("/supersession/preview", async (HttpContext c, HistoricalBaselines service) =>
            Results.Ok(await service.PreviewSupersession(Owner(c), await ExecutionEndpoints.Read<SupersessionProposal>(c, 65536, 16), c.RequestAborted)));
        group.MapPost("/supersession/confirm", async (HttpContext c, HistoricalBaselines service) =>
            Results.Ok(await service.ConfirmSupersession(Owner(c), await ExecutionEndpoints.Read<SupersessionConfirmation>(c, 65536, 16), c.RequestAborted)));
        group.MapPost("/{id}/reassess", async (string id, HttpContext c, HistoricalBaselines service) =>
            Results.Ok(await service.Reassess(Owner(c), id, c.RequestAborted)));
    }
}
