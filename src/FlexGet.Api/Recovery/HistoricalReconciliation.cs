using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.SeriesParsing;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery;

/// <summary>
/// One reviewed interpretation of one original source row of the series (S9.1 Stage 5).
/// <c>Interpretation</c>: <c>episode</c> (the row is that canonical episode),
/// <c>not-an-acquisition</c> (the row records no acquisition) or <c>unresolved</c>.
/// </summary>
internal sealed record ReconciliationMapping(long SourceRowId, string Interpretation, string? Episode, string Basis, string[] References);
/// <param name="Cutoff">With <paramref name="Coverage"/>: bounded historical coverage under the approved baseline policy.</param>
internal sealed record ReconciliationProposal(string SeriesId, ReconciliationMapping[] Mappings, string Reason,
    DateTimeOffset? Cutoff = null, CoverageChannel[]? Coverage = null, HistoricalExclusion[]? Exclusions = null);
internal sealed record ReconciliationConfirmation(ReconciliationProposal Proposal, string Revision, string RequestId, bool Confirm);

/// <summary>An original Python release row as read; its title is kept only as a digest.</summary>
internal sealed record SourceReleaseRow(long Id, string? Quality, int? ProperCount, bool? Downloaded, string? TitleDigest);
/// <summary>An original Python episode row as read, with its releases in source order.</summary>
internal sealed record SourceEpisodeRow(long Id, string? Identifier, long? Season, long? Number, string? Type, bool Begin, SourceReleaseRow[] Releases);
/// <summary>The original Python representation of one series, unchanged.</summary>
internal sealed record SourceRepresentation(long PythonSeriesId, string? StoredIdentification, string Identification, long? BeginRow,
    SourceEpisodeRow[] Rows, LegacyDiagnostic[] Diagnostics);

/// <summary>The outcome for one row: what the original row itself supports, never what a classifier or attestation says.</summary>
internal sealed record ReconciledRow(long SourceRowId, string Interpretation, string? Episode, string Outcome, string[] Unknown, string[] Reasons);

internal sealed record ReconciliationAudit(string Operator, string Installation, string Ledger, string State, string SeriesId,
    string[] Names, string? OriginalRun, string? OriginalFingerprint, string? Generation, string? CurrentFingerprint, bool OriginalSourceVerified,
    SourceRepresentation Representation, string RepresentationDigest, ReconciliationProposal Proposal, ReconciledRow[] Rows,
    string[] Outcomes, string Outcome, string[] PresenceEpisodes, string[] ReceiptLimitations, string[] Limitations, string[] Contradictions,
    BaselineAssessment? Coverage, string HistoryEffect, string Revision);

/// <summary>
/// Explicit, audited reconciliation of unsupported or contradicted imported history (S9.1
/// Stage 5). It reads the original source representation read-only and keeps it apart from
/// the reviewed interpretation. It never rewrites imported facts, diagnostics or the history
/// state, never invents Python identities, release rows, attributes or order, and never
/// promotes a partial reconciliation to complete ordered history.
/// </summary>
internal sealed class HistoricalReconciliationService(HistoricalBaselines boundary, NativeStateStore state, IExecutionHistoryStore history,
    ImportedSources sources, TimeProvider clock)
{
    internal const string NotAnAcquisition = "not-an-acquisition";
    private static readonly string[] Strength = ["coverage-established", "ordered-release-evidence", "episode-identity-established", "episode-presence-established"];
    private static bool Text(string? s, int max = 2048) => !string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Any(c => char.IsControl(c) && c is not '\n' and not '\r');

    internal static void Validate(ReconciliationProposal p)
    {
        if (p is null || !Text(p.SeriesId, 64) || p.Mappings is null || p.Mappings.Length > 512 || !Text(p.Reason) ||
            p.Exclusions is { Length: > 256 } || p.Coverage is { Length: > 64 } || p.Cutoff is null != p.Coverage is null)
            throw new RecoveryProblem("reconciliation-input-invalid", 400);
        foreach (var m in p.Mappings)
            if (m is null || m.Interpretation is not ("episode" or NotAnAcquisition or "unresolved") || !Text(m.Basis) || m.References is null ||
                m.References.Length > 32 || m.References.Any(r => !Text(r, 256)) || (m.Interpretation == "episode") != (m.Episode is not null) ||
                m.Episode is not null && !NativeStateStore.IsCanonicalEpisode(m.Episode) && !AcquisitionIdentity.IsSequence(m.Episode))
                throw new RecoveryProblem("reconciliation-input-invalid", 400);
        if (p.Coverage is not null)
            HistoricalBaselines.Validate(new BaselineProposal(p.SeriesId, p.Cutoff!.Value, p.Coverage, p.Exclusions ?? [], p.Reason));
    }

    /// <summary>Reads the original rows of one Python series read-only. Titles are digested, never kept.</summary>
    private static SourceRepresentation Read(string database, LegacySeriesEvidence evidence, CancellationToken cancellation)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using (var q = db.CreateCommand()) { q.CommandText = "PRAGMA query_only=ON"; q.ExecuteNonQuery(); }
        using var tx = db.BeginTransaction(deferred: true);
        string? stored; long? begin;
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = "SELECT identified_by,begin_episode_id FROM series WHERE id=@id";
            c.Parameters.AddWithValue("@id", evidence.SourceId);
            using var r = c.ExecuteReader();
            if (!r.Read()) throw new RecoveryProblem("reconciliation-source-row-missing", 409);
            stored = r.IsDBNull(0) ? null : r.GetValue(0)?.ToString(); begin = r.IsDBNull(1) ? null : r.GetInt64(1);
        }
        var rows = new List<SourceEpisodeRow>();
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "SELECT id,identifier,season,number,identified_by FROM series_episodes WHERE series_id=@id ORDER BY id LIMIT 8193";
            c.Parameters.AddWithValue("@id", evidence.SourceId);
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (rows.Count == 8192) throw new RecoveryProblem("reconciliation-source-limit", 503);
                long? Number(int i) => r.IsDBNull(i) ? null : long.TryParse(r.GetValue(i)?.ToString(), out var v) ? v : null;
                var id = r.GetInt64(0);
                rows.Add(new(id, r.IsDBNull(1) ? null : r.GetValue(1)?.ToString(), Number(2), Number(3), r.IsDBNull(4) ? null : r.GetValue(4)?.ToString(), id == begin, []));
            }
        }
        for (var i = 0; i < rows.Count; i++)
        {
            using var c = db.CreateCommand(); c.Transaction = tx;
            c.CommandText = "SELECT id,quality,proper_count,downloaded,title FROM episode_releases WHERE episode_id=@id ORDER BY id LIMIT 1025";
            c.Parameters.AddWithValue("@id", rows[i].Id);
            using var r = c.ExecuteReader(); var releases = new List<SourceReleaseRow>();
            while (r.Read())
            {
                if (releases.Count == 1024) throw new RecoveryProblem("reconciliation-source-limit", 503);
                int? proper = r.IsDBNull(2) ? null : int.TryParse(r.GetValue(2)?.ToString(), out var p) && p is >= 0 and <= 100 ? p : null;
                bool? downloaded = r.IsDBNull(3) ? null : r.GetValue(3) switch { long l => l != 0, bool b => b, var v => v?.ToString() is "1" or "true" ? true : v?.ToString() is "0" or "false" ? false : null };
                releases.Add(new(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetValue(1)?.ToString(), proper, downloaded,
                    r.IsDBNull(4) ? null : r.GetValue(4) is string title ? ReleaseIdentity.Digest(title) : null));
            }
            rows[i] = rows[i] with { Releases = [.. releases] };
        }
        tx.Commit();
        return new(evidence.SourceId, stored, evidence.Identification, begin, [.. rows], [.. evidence.Diagnostics]);
    }

    private static (int Season, int Episode)? Parse(string episode) =>
        Regex.Match(episode, "^S(\\d{2,4})E(\\d{2,4})$") is { Success: true } m ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;

    /// <summary>What the row's own stored identifier says, when it says a season and episode at all.</summary>
    private static (long Season, long Episode)? Stated(string? identifier)
    {
        if (identifier is null) return null;
        var m = Regex.Match(identifier.Trim(), "^(?:S(\\d{1,4})E(\\d{1,4})|(\\d{1,4})x(\\d{1,4}))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!m.Success) return null;
        return m.Groups[1].Success ? (long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value)) : (long.Parse(m.Groups[3].Value), long.Parse(m.Groups[4].Value));
    }

    /// <summary>The canonical identifier a row states by itself, in every field it has, or null.</summary>
    private static string? Supported(SourceEpisodeRow row) => row.Type switch
    {
        "ep" => Stated(row.Identifier) is { } stated && row.Season == stated.Season && row.Number == stated.Episode
            ? $"S{row.Season:00}E{row.Number:00}" : null,
        "sequence" => SequenceIdentifier.Number(row.Identifier) is { } number && row.Season == 0 && row.Number == number
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
        _ => null
    };

    /// <summary>
    /// Classifies one proposed mapping from the original row alone. Operator references,
    /// manual classifications and attestations are retained as the basis of the proposal but
    /// never make an unsupported row supported.
    /// </summary>
    private static ReconciledRow Classify(ReconciliationMapping m, SourceEpisodeRow row, bool sourceVerified, bool sequence)
    {
        var unknown = new List<string>();
        if (m.Interpretation == "unresolved") return new(row.Id, m.Interpretation, null, "unsupported-retained", [], ["explicitly-unresolved"]);
        if (m.Interpretation == NotAnAcquisition)
        {
            if (row.Releases.Length != 0) return new(row.Id, m.Interpretation, null, "contradictory", [], ["source-row-has-releases"]);
            if (!sourceVerified) return new(row.Id, m.Interpretation, null, "mapping-insufficient", [], ["original-representation-unverified"]);
            return new(row.Id, m.Interpretation, null, "placeholder-accounted", [], ["no-release-rows-in-original-source"]);
        }
        // A number and an episode are never read as each other, whichever of the three says so.
        if (sequence || AcquisitionIdentity.IsSequence(m.Episode) ? !sequence || !AcquisitionIdentity.IsSequence(m.Episode) || row.Type != "sequence" : row.Type is not (null or "ep"))
            return new(row.Id, m.Interpretation, m.Episode, "mapping-insufficient", [], ["source-identification-semantics-differ:" + (row.Type ?? "unknown")]);
        if (row.Season is null || row.Number is null || (sequence ? SequenceIdentifier.Number(row.Identifier) is null : Stated(row.Identifier) is null))
            return new(row.Id, m.Interpretation, m.Episode, "mapping-insufficient", [], ["source-episode-fields-incomplete"]);
        if (sequence ? Supported(row) != m.Episode : Parse(m.Episode!)!.Value is var target && Stated(row.Identifier)!.Value is var stated &&
                (row.Season != target.Season || row.Number != target.Episode || stated.Season != target.Season || stated.Episode != target.Episode))
            return new(row.Id, m.Interpretation, m.Episode, "contradictory", [], ["mapping-contradicts-source-row"]);
        if (!sourceVerified) return new(row.Id, m.Interpretation, m.Episode, "mapping-insufficient", [], ["original-representation-unverified"]);
        if (row.Releases.Length == 0) return new(row.Id, m.Interpretation, m.Episode, "episode-identity-established", ["release-history"], ["no-release-rows"]);
        if (row.Releases.Any(r => r.Quality is null || LegacyHistory.StoredQuality(r.Quality) is null)) unknown.Add("quality");
        if (row.Releases.Any(r => r.ProperCount is null)) unknown.Add("proper-count");
        if (row.Releases.Any(r => r.TitleDigest is null)) unknown.Add("original-title");
        if (row.Releases.Any(r => r.Downloaded is null)) unknown.Add("downloaded");
        // Every attribute the ordered evaluator needs, in the source's own release order.
        return unknown.Count == 0
            ? new(row.Id, m.Interpretation, m.Episode, "ordered-release-evidence", ["acquisition-chronology"], ["original-release-rows-complete"])
            : new(row.Id, m.Interpretation, m.Episode, "episode-identity-established", [.. unknown, "acquisition-chronology"], ["original-release-rows-incomplete"]);
    }

    private sealed record Assessment(string Revision, string Outcome, string[] Outcomes, bool Confirmable, ReconciledRow[] Rows,
        SourceRepresentation Representation, string RepresentationDigest, string[] Names, string? OriginalRun, string? OriginalFingerprint,
        string? Generation, string? CurrentFingerprint, bool OriginalSourceVerified, string[] PresenceEpisodes, string[] ReceiptLimitations,
        string[] Limitations, string[] Contradictions, string[] Refusals, BaselineAssessment? Coverage, long NativeRevision);

    private Assessment Assess(string owner, ReconciliationProposal p, ImportedSources.Lease lease, CancellationToken cancellation)
    {
        Validate(p);
        state.HistoricalIntegrity();
        var series = state.GetSeries(owner, p.SeriesId, cancellation) ?? throw new RecoveryProblem("reconciliation-series-unknown", 404);
        if (history is not IPairingLedger authority || history is not IRecoveryLedger ledger) throw new RecoveryProblem("reconciliation-store-unavailable", 503);
        var names = state.SeriesAliases(owner, p.SeriesId, cancellation).Select(a => a.Normalized).Append(series.NormalizedName).ToHashSet(StringComparer.Ordinal);
        var refusals = new HashSet<string>(StringComparer.Ordinal);
        var limitations = new List<string>();
        if (series.HistoryState is not (NativeHistoryState.Incomplete or NativeHistoryState.Conflicted)) refusals.Add("reconciliation-history-ineligible");
        if (authority.OutstandingSeriesAuthority() is not null ||
            state.FrozenSeries().Any(f => state.GetSeries(f.Owner, f.SeriesId, cancellation) is not { } s || names.Contains(s.NormalizedName)))
            refusals.Add("authority-protected");
        if (lease.DatabasePath is not { } database || !File.Exists(database)) throw new RecoveryProblem("reconciliation-source-unavailable", 503);
        var extraction = LegacySeriesExtractor.Extract(database, cancellation);
        if (extraction.SourceFingerprint is null || !extraction.HistoryRead) throw new RecoveryProblem("reconciliation-source-unreadable", 503);
        var matching = extraction.Series.Where(s => names.Contains(s.NormalizedName) || s.Aliases.Any(a => names.Contains(a.Normalized))).ToArray();
        if (matching.Length != 1) throw new RecoveryProblem(matching.Length == 0 ? "reconciliation-source-identity-missing" : "reconciliation-source-identity-ambiguous", 409);
        var representation = Read(database, matching[0], cancellation);
        var representationDigest = HistoricalBaselines.Hash(representation);
        // The original import that represented this series, and whether the active source is that one.
        var run = state.ImportRunsOf(owner, p.SeriesId, cancellation).FirstOrDefault();
        var verified = run?.SourceFingerprint is { } original && original == extraction.SourceFingerprint;
        if (!verified) limitations.Add(run is null ? "original-import-unknown" : "original-source-not-current");
        var byRow = representation.Rows.ToDictionary(r => r.Id);
        // A sequence series whose history could not be taken over has no verified numbering natively;
        // the source says what its own rows are.
        var sequence = series.Identification == NativeIdentification.Sequence || representation.StoredIdentification == "sequence";
        if (!sequence && p.Mappings.Any(m => m.Episode is not null && !NativeStateStore.IsCanonicalEpisode(m.Episode)))
            throw new RecoveryProblem("reconciliation-input-invalid", 400);
        var rows = new List<ReconciledRow>();
        var contradictions = new List<string>();
        foreach (var m in p.Mappings)
        {
            if (!byRow.TryGetValue(m.SourceRowId, out var row)) { contradictions.Add("mapping-row-unknown:" + m.SourceRowId); continue; }
            rows.Add(Classify(m, row, verified, sequence));
        }
        if (p.Mappings.GroupBy(m => m.SourceRowId).Any(g => g.Count() > 1)) contradictions.Add("mapping-row-repeated");
        // Two rows read as one episode, or a row read as an episode another row already is.
        var supported = representation.Rows.Select(Supported).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var group in p.Mappings.Where(m => m.Episode is not null).GroupBy(m => m.Episode!, StringComparer.Ordinal))
            if (group.Count() > 1 || group.Any(m => byRow.TryGetValue(m.SourceRowId, out var row) && !(row.Type == "ep" ? Stated(row.Identifier) is { } st &&
                    $"S{st.Season:00}E{st.Episode:00}" == group.Key : Supported(row) == group.Key) && supported.Contains(group.Key)))
                contradictions.Add("mapping-conflict:" + group.Key);
        contradictions.AddRange(rows.Where(r => r.Outcome == "contradictory").Select(r => "row-" + r.SourceRowId + ":" + string.Join(',', r.Reasons)));
        foreach (var row in representation.Rows.Where(r => !p.Mappings.Any(m => m.SourceRowId == r.Id)))
            rows.Add(new(row.Id, "unresolved", null, "unsupported-retained", [], ["not-addressed"]));

        // External presence is episode presence only: never a release, quality, proper or order.
        var withdrawn = state.ExternalStatuses(owner, p.SeriesId).Where(s => s.Status is "withdrawn" or "disputed" or "superseded").Select(s => s.EvidenceId).ToHashSet(StringComparer.Ordinal);
        var presence = state.ExternalEvidence(owner, p.SeriesId).Where(e => !withdrawn.Contains(e.Id)).Select(e => e.Episode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Historical manual receipts are classifications associated with a receipt; they are
        // never evidence of what a source row means, nor a release history.
        bool Match(string? n) => n is not null && names.Contains(SeriesReader.NormalizeName(n));
        var receipts = history.ReplayReceipts(owner).SelectMany(r => r.Entries.Where(e => Match(e.Manual?.Series)).Select(e =>
            $"manual-receipt:{r.Id}/{e.Id}:classified-{e.Manual!.SequenceNumber ?? (e.Manual.Season is { } s && e.Manual.Episode is { } ep ? $"S{s:00}E{ep:00}" : "unknown")}:not-history")).Take(32).ToArray();
        if (receipts.Length != 0) limitations.Add("historical-manual-receipts-not-attributed");

        BaselineAssessment? coverage = null;
        var coverageEstablished = false;
        if (p.Coverage is not null)
        {
            coverage = HistoricalBaselines.Assess(state, history, sources, owner,
                new BaselineProposal(p.SeriesId, p.Cutoff!.Value, p.Coverage, p.Exclusions ?? [], p.Reason), cancellation, held: lease, reconciling: true);
            var refused = coverage.Refusals.ToList();
            // Coverage needs every original row accounted for and none recording a download.
            if (rows.Any(r => r.Outcome is not ("placeholder-accounted" or "episode-identity-established" or "ordered-release-evidence")))
                refused.Add("source-rows-unaccounted");
            if (representation.Rows.Any(r => r.Releases.Any(x => x.Downloaded != false))) refused.Add("source-records-acquisition");
            if (presence.Length != 0) refused.Add("external-presence-without-chronology");
            coverageEstablished = refused.Count == 0;
            if (!coverageEstablished) limitations.AddRange(refused.Distinct().Select(r => "coverage-refused:" + r));
        }
        var outcomes = new List<string>();
        if (coverageEstablished) outcomes.Add("coverage-established");
        if (rows.Any(r => r.Outcome == "ordered-release-evidence")) outcomes.Add("ordered-release-evidence");
        if (rows.Any(r => r.Outcome == "episode-identity-established")) outcomes.Add("episode-identity-established");
        if (presence.Length != 0) outcomes.Add("episode-presence-established");
        string outcome = contradictions.Count != 0 ? "contradictory"
            : rows.Any(r => r.Outcome == "mapping-insufficient") ? "mapping-insufficient"
            : Strength.FirstOrDefault(outcomes.Contains) ?? "unsupported-retained";
        if (outcome is "contradictory" or "mapping-insufficient") outcomes.Insert(0, outcome);
        var confirmable = refusals.Count == 0 && Strength.Contains(outcome);
        if (!confirmable && refusals.Count == 0) refusals.Add("reconciliation-" + outcome);
        var nativeRevision = state.ReadEvidenceRevision(owner, cancellation);
        var revision = HistoricalBaselines.Hash(new { p, representationDigest, extraction.SourceFingerprint, run = run?.Id, nativeRevision,
            presence, receipts, coverage = coverage?.Revision, pairing = authority.Pairing() });
        return new(revision, outcome, [.. outcomes.Distinct()], confirmable, [.. rows.OrderBy(r => r.SourceRowId)], representation, representationDigest,
            [.. names.Order(StringComparer.Ordinal)], run?.Id, run?.SourceFingerprint, state.SourceGeneration(owner, cancellation)?.Id, extraction.SourceFingerprint,
            verified, presence, receipts, [.. limitations.Distinct()], [.. contradictions.Distinct()], [.. refusals.Order(StringComparer.Ordinal)], coverage, nativeRevision);
    }

    private static object View(Assessment a) => new
    {
        revision = a.Revision, outcome = a.Outcome, outcomes = a.Outcomes, eligible = a.Confirmable, refusals = a.Refusals,
        rows = a.Rows, originalSourceVerified = a.OriginalSourceVerified, originalRun = a.OriginalRun, generation = a.Generation,
        diagnostics = a.Representation.Diagnostics.Select(d => new { d.Code, d.Kind, d.FirstRowId, d.Occurrences }),
        presenceEpisodes = a.PresenceEpisodes, receiptLimitations = a.ReceiptLimitations, limitations = a.Limitations,
        contradictions = a.Contradictions,
        // The optional bounded coverage, as a baseline preview reports it (S9.1 Stage 8 final R3):
        // the channels the policy requires, the server's technical findings and sources, and
        // whether it depends on attestation. Coverage never changes the history state.
        coverage = a.Coverage is null ? null : new { a.Coverage.Refusals, a.Coverage.Channels, requiredChannels = a.Coverage.Expected,
            a.Coverage.TechnicalFindings, technicalSources = HistoricalBaselines.Sources(a.Coverage), a.Coverage.DependsOnAttestation,
            cutoffSemantics = "acquisitions-strictly-before-cutoff" },
        // A reconciliation never changes completeness: ordered acceptance stays withheld.
        historyEffect = "history-state-unchanged", orderedAcceptance = "unavailable"
    };

    /// <summary>
    /// The original source representation of one series, read-only and unchanged (S9.1 Stage 8):
    /// what an operator reviews before proposing an interpretation. Titles are digests only. It
    /// interprets nothing, takes no turn and writes nothing; the rows are paged.
    /// </summary>
    internal object Representation(string owner, string seriesId, int page, int perPage, CancellationToken cancellation)
    {
        using var lifetime = history.AcquireExecutionLease();
        var series = state.GetSeries(owner, seriesId, cancellation) ?? throw new RecoveryProblem("reconciliation-series-unknown", 404);
        var names = state.SeriesAliases(owner, seriesId, cancellation).Select(a => a.Normalized).Append(series.NormalizedName).ToHashSet(StringComparer.Ordinal);
        // The source lease is thread-affine: acquired and released here, on this thread.
        using var lease = sources.Acquire();
        if (lease.DatabasePath is not { } database || !File.Exists(database)) throw new RecoveryProblem("reconciliation-source-unavailable", 503);
        var extraction = LegacySeriesExtractor.Extract(database, cancellation);
        if (extraction.SourceFingerprint is null || !extraction.HistoryRead) throw new RecoveryProblem("reconciliation-source-unreadable", 503);
        var matching = extraction.Series.Where(s => names.Contains(s.NormalizedName) || s.Aliases.Any(a => names.Contains(a.Normalized))).ToArray();
        if (matching.Length != 1) throw new RecoveryProblem(matching.Length == 0 ? "reconciliation-source-identity-missing" : "reconciliation-source-identity-ambiguous", 409);
        var representation = Read(database, matching[0], cancellation);
        var run = state.ImportRunsOf(owner, seriesId, cancellation).FirstOrDefault();
        return new
        {
            seriesId, historyState = series.HistoryState.ToString().ToLowerInvariant(),
            pythonSeriesId = representation.PythonSeriesId, storedIdentification = representation.StoredIdentification,
            identification = representation.Identification, beginRow = representation.BeginRow,
            diagnostics = representation.Diagnostics.Select(d => new { d.Code, d.Kind, d.FirstRowId, d.Occurrences }),
            originalRun = run?.Id, originalFingerprint = run?.SourceFingerprint, currentFingerprint = extraction.SourceFingerprint,
            originalSourceVerified = run?.SourceFingerprint is { } original && original == extraction.SourceFingerprint,
            generation = state.SourceGeneration(owner, cancellation)?.Id, representationDigest = HistoricalBaselines.Hash(representation),
            totalRows = representation.Rows.Length, releaseRows = representation.Rows.Sum(r => r.Releases.Length), page, perPage,
            rows = representation.Rows.Skip((page - 1) * perPage).Take(perPage),
            // The original rows are evidence as imported; reviewing them changes nothing.
            historyEffect = "history-state-unchanged"
        };
    }

    internal Task<object> Preview(string owner, ReconciliationProposal p, CancellationToken cancellation)
    {
        Validate(p);
        return boundary.Locked(owner, () =>
        {
            using var lease = sources.Acquire();
            return View(Assess(owner, p, lease, cancellation));
        }, cancellation);
    }

    internal Task<object> Confirm(string owner, ReconciliationConfirmation c, CancellationToken cancellation)
    {
        Validate(c.Proposal);
        if (!c.Confirm || !Text(c.RequestId, 128) || !Text(c.Revision, 64)) throw new RecoveryProblem("reconciliation-confirmation-required", 400);
        return boundary.Locked(owner, () =>
        {
            if (state.Reconciliations(owner, c.Proposal.SeriesId).FirstOrDefault(r => r.RequestId == c.RequestId) is { } done)
            {
                var stored = JsonSerializer.Deserialize<ReconciliationAudit>(done.Body, HistoricalBaselines.Json)!;
                if (stored.Revision != c.Revision || HistoricalBaselines.Hash(stored.Proposal) != HistoricalBaselines.Hash(c.Proposal))
                    throw new RecoveryProblem("reconciliation-request-reused");
                return new { reconciliationId = done.Id, repeated = true, outcome = done.Outcome, historyEffect = "history-state-unchanged" };
            }
            using var lease = sources.Acquire();
            var a = Assess(owner, c.Proposal, lease, cancellation);
            if (!a.Confirmable) throw new RecoveryProblem("reconciliation-evidence-refused", 422);
            if (a.Revision != c.Revision) throw new RecoveryProblem("reconciliation-evidence-stale");
            var identity = state.Identity()!;
            var body = JsonSerializer.Serialize(new ReconciliationAudit(owner, identity.Installation, identity.LedgerId, identity.StateId, c.Proposal.SeriesId,
                a.Names, a.OriginalRun, a.OriginalFingerprint, a.Generation, a.CurrentFingerprint, a.OriginalSourceVerified, a.Representation,
                a.RepresentationDigest, c.Proposal, a.Rows, a.Outcomes, a.Outcome, a.PresenceEpisodes, a.ReceiptLimitations, a.Limitations,
                a.Contradictions, a.Coverage, "history-state-unchanged", a.Revision), HistoricalBaselines.Json);
            var record = new HistoricalReconciliation("HR" + HistoricalBaselines.Hash(new { owner, c.RequestId })[..24], owner, c.Proposal.SeriesId,
                c.RequestId, NativeStateStore.HistoricalDigest(body), a.Outcome, body, clock.GetUtcNow());
            state.RecordReconciliation(record, a.NativeRevision, cancellation);
            return new { reconciliationId = record.Id, repeated = false, outcome = a.Outcome, historyEffect = "history-state-unchanged" };
        }, cancellation);
    }
}

public static class HistoricalReconciliationEndpoints
{
    public static void MapHistoricalReconciliation(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/management/historical-reconciliation").RequireAuthorization(RecoveryOperators.Policy);
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(ctx); }
            catch (RecoveryProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (OperationCanceledException) { return Results.Json(new { error = "reconciliation-cancelled" }, statusCode: 408); }
            catch (ExecutionProblem) { return Results.Json(new { error = "reconciliation-input-invalid" }, statusCode: 400); }
            catch (NativeSeriesFrozenException) { return Results.Json(new { error = "reconciliation-series-frozen" }, statusCode: 409); }
            catch (NativeSeriesConflictException e) { return Results.Json(new { error = e.Message.StartsWith("reconciliation-", StringComparison.Ordinal) ? e.Message : "reconciliation-conflict" }, statusCode: 409); }
            catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or InvalidOperationException or ArgumentException or JsonException or FormatException)
            { return Results.Json(new { error = "reconciliation-unavailable" }, statusCode: 503); }
        });
        string Owner(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
        group.MapGet("/{seriesId}/representation", async (string seriesId, HttpContext c, HistoricalReconciliationService service, int? page, int? perPage) =>
            seriesId.Length > 64 || page is < 1 or > 10000 || perPage is < 1 or > 100
                ? Results.Json(new { error = "reconciliation-input-invalid" }, statusCode: 400)
                : Results.Ok(await Task.Run(() => service.Representation(Owner(c), seriesId, page ?? 1, perPage ?? 50, c.RequestAborted), c.RequestAborted)));
        group.MapPost("/preview", async (HttpContext c, HistoricalReconciliationService service) =>
            Results.Ok(await service.Preview(Owner(c), await ExecutionEndpoints.Read<ReconciliationProposal>(c, 65536, 16), c.RequestAborted)));
        group.MapPost("/confirm", async (HttpContext c, HistoricalReconciliationService service) =>
            Results.Ok(await service.Confirm(Owner(c), await ExecutionEndpoints.Read<ReconciliationConfirmation>(c, 65536, 16), c.RequestAborted)));
    }
}
