using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.ConfigurationPreview;
using FlexGet.SeriesParsing;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery;

internal sealed record ExternalEpisodeProposal(string SeriesId, string Episode, string Kind, string Source,
    string Statement, string Reason, string? Fingerprint = null, string? Quality = null, int? ProperCount = null, DateTimeOffset? Acquired = null);
internal sealed record ExternalEpisodeConfirmation(ExternalEpisodeProposal Proposal, string Revision, string RequestId, bool Confirm);
internal sealed record FilesystemEvidenceProposal(string SeriesId, string TaskId);
internal sealed record FilesystemEvidenceConfirmation(FilesystemEvidenceProposal Proposal, string Revision, string RequestId, bool Confirm);
internal sealed record ExternalStatusProposal(string SeriesId, string EvidenceId, string Status, string? SupersededBy,
    string Reason, string Revision, string RequestId, bool Confirm);

internal sealed class ExternalEvidenceService(HistoricalBaselines boundary, NativeStateStore state, IExecutionHistoryStore history,
    ImportedSources sources, IConfiguration configuration, TimeProvider clock)
{
    private sealed record Scope(string Configuration, string[] Names, ConfiguredSeriesTask[] Tasks, string Yaml, long Revision, IReadOnlyList<ConfiguredSeriesTask> Configured);
    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string code = "external-evidence-input-invalid", int status = 400)
    { if (!condition) throw new RecoveryProblem(code, status); }
    private static bool Text(string? s, int size) => !string.IsNullOrWhiteSpace(s) && s.Length <= size && !s.Any(char.IsControl);
    private static bool Opaque(string? s) => s is not null && Regex.IsMatch(s, "^[A-Za-z0-9_.:-]{1,128}$", RegexOptions.CultureInvariant);

    private Scope ReadScope(string owner, string seriesId, ImportedSources.Lease lease, CancellationToken cancellation)
    {
        var series = state.GetSeries(owner, seriesId, cancellation) ?? throw new RecoveryProblem("external-series-unknown", 404);
        var names = state.SeriesAliases(owner, seriesId, cancellation).Select(a => a.Normalized).Append(series.NormalizedName).ToHashSet(StringComparer.Ordinal);
        Require(((IPairingLedger)history).OutstandingSeriesAuthority() is null &&
            !state.FrozenSeries().Any(f => state.GetSeries(f.Owner, f.SeriesId, cancellation) is not { } frozen || names.Contains(frozen.NormalizedName)), "external-authority-protected", 409);
        Require(lease.ConfigurationPath is { } && File.Exists(lease.ConfigurationPath) && new FileInfo(lease.ConfigurationPath).Length <= TaskYamlMetadata.MaximumBytes,
            "external-configuration-unavailable", 503);
        var bytes = File.ReadAllBytes(lease.ConfigurationPath!);
        Require(bytes.Length <= TaskYamlMetadata.MaximumBytes, "external-configuration-unavailable", 503);
        var yaml = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        Require(ConfigurationEditor.Validate(yaml, cancellation).Valid, "external-configuration-unavailable", 422);
        var tasks = ConfiguredSeriesTasks.Read(yaml, clock.GetUtcNow(), cancellation);
        Require(!tasks.Any(t => t.Rules.Count == 0), "external-configuration-unavailable", 422);
        var association = state.Associations(owner);
        int previous;
        do
        {
            previous = names.Count;
            foreach (var rule in tasks.SelectMany(t => t.Rules).Where(r => (r.Options.AlternateNames ?? []).Prepend(r.Name).Select(SeriesReader.NormalizeName).Any(names.Contains)))
                foreach (var spelling in (rule.Options.AlternateNames ?? []).Prepend(rule.Name)) names.Add(SeriesReader.NormalizeName(spelling));
        } while (previous != names.Count);
        var selected = tasks.Where(t => t.Rules.Any(r => (r.Options.AlternateNames ?? []).Prepend(r.Name).Select(SeriesReader.NormalizeName).Any(names.Contains))).ToArray();
        Require(selected.Length != 0, "external-series-not-configured", 422);
        foreach (var t in selected)
            foreach (var r in t.Rules.Where(r => (r.Options.AlternateNames ?? []).Prepend(r.Name).Select(SeriesReader.NormalizeName).Any(names.Contains)))
            {
                Require(association.Resolve(null, r.Name, null, historical: false).Is(seriesId), "external-identity-ambiguous", 409);
                foreach (var spelling in r.Options.AlternateNames ?? [])
                {
                    var result = association.Resolve(null, spelling, null, historical: false);
                    Require(result.Kind == "unbound" || result.Is(seriesId), "external-identity-ambiguous", 409);
                }
            }
        state.HistoricalIntegrity();
        return new(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), names.Order(StringComparer.Ordinal).ToArray(), selected, yaml, state.ReadEvidenceRevision(owner), tasks);
    }

    private static void Validate(ExternalEpisodeProposal p)
    {
        Require(p is not null && Text(p.SeriesId, 64) && (NativeStateStore.IsCanonicalEpisode(p.Episode) || AcquisitionIdentity.IsSequence(p.Episode)) &&
            p.Kind is "operator-acquisition" or "operator-presence" && Opaque(p.Source) && Text(p.Statement, 2048) && Text(p.Reason, 2048));
        Require(p.Fingerprint is null || p.Fingerprint.Length == 64 && p.Fingerprint.All(char.IsAsciiHexDigit));
        Require(p.ProperCount is null or >= 0 and <= 100);
        Require(p.Quality is null || p.Quality.Length <= 128 && LegacyHistory.StoredQuality(p.Quality) is not null);
        // A claimed timestamp, document label or filesystem mtime is not an independently
        // verified chronology source. Keep the storage slot nullable for such a later source.
        Require(p.Acquired is null, "external-acquisition-time-unverified", 422);
    }

    /// <summary>An episode says nothing about a sequence series, nor a number about an episodic one.</summary>
    private void RequireNumbering(string owner, ExternalEpisodeProposal p) => Require(
        state.GetSeries(owner, p.SeriesId) is { } series && !AcquisitionIdentity.Contradicts(series.Identification, p.Episode), "external-identification-mismatch", 422);

    private static string Revision(object proposal, Scope scope, object? inventory = null) => HistoricalBaselines.Hash(new
    { proposal, scope.Configuration, scope.Names, scope.Revision, inventory });

    internal Task<object> Preview(string owner, ExternalEpisodeProposal p, CancellationToken cancellation)
    {
        Validate(p);
        return boundary.Locked(owner, () =>
        {
            using var lease = sources.Acquire(); var scope = ReadScope(owner, p.SeriesId, lease, cancellation);
            RequireNumbering(owner, p);
            return new { revision = Revision(p, scope), basis = "operator-attested", acquisitionTime = "unknown", historicalCompletenessChanged = false };
        }, cancellation);
    }

    internal Task<object> Confirm(string owner, ExternalEpisodeConfirmation c, CancellationToken cancellation)
    {
        Validate(c.Proposal); Require(c.Proposal is not null && c.Confirm && Opaque(c.RequestId) && Text(c.Revision, 64));
        return boundary.Locked(owner, () =>
        {
            var digest = HistoricalBaselines.Hash(new { c.Proposal, c.Revision });
            var previous = Previous(owner, c.Proposal.SeriesId, c.RequestId, digest);
            if (previous.Length != 0) return Result(previous);
            using var lease = sources.Acquire(); var scope = ReadScope(owner, c.Proposal.SeriesId, lease, cancellation);
            RequireNumbering(owner, c.Proposal);
            Require(c.Revision == Revision(c.Proposal, scope), "external-evidence-stale", 409);
            var p = c.Proposal;
            var record = new ExternalEpisodeEvidence("XE" + HistoricalBaselines.Hash(new { owner, c.RequestId, p.Episode })[..24],
                owner, p.SeriesId, p.Episode, p.Kind, p.Source, p.Fingerprint, clock.GetUtcNow(), null, p.Quality, p.ProperCount,
                owner, p.Reason, p.Statement, c.RequestId, digest, JsonSerializer.Serialize(new { p, scope.Configuration,
                    scope.Names, basis = "operator-attested", fingerprintBasis = "operator-supplied-reference", c.Revision }, HistoricalBaselines.Json));
            state.RecordExternalEvidence(owner, p.SeriesId, [record], scope.Revision, cancellation);
            return Result([record]);
        }, cancellation);
    }

    private ExternalEpisodeEvidence[] Previous(string owner, string series, string request, string digest)
    {
        var rows = state.ExternalEvidence(owner, series).Where(e => e.RequestId == request).ToArray();
        Require(rows.All(e => e.RequestDigest == digest), "external-request-reused", 409); return rows;
    }
    private static object Result(ExternalEpisodeEvidence[] rows) => new { evidenceIds = rows.Select(e => e.Id).ToArray(),
        historicalCompletenessChanged = false };

    private (Scope Scope, string Fingerprint, string[] Episodes, string[] Gaps, string Provenance) Scan(
        string owner, FilesystemEvidenceProposal p, ImportedSources.Lease lease, CancellationToken cancellation)
    {
        Require(p is not null && Text(p.SeriesId, 64) && Text(p.TaskId, 32));
        var scope = ReadScope(owner, p.SeriesId, lease, cancellation);
        var task = scope.Tasks.SingleOrDefault(t => t.TaskId == p.TaskId);
        Require(task is not null && task.ExistsSeries, "external-filesystem-scope-invalid", 422);
        var expanded = TaskPreviewReader.Select(scope.Yaml, p.TaskId, cancellation).Expansion.Configuration;
        var mappings = JsonSerializer.Deserialize<Dictionary<string,string>>(configuration["FLEXGET_SERIES_MOUNTS"] ?? "{}") ?? [];
        bool Traversal(string text) => text.Split('/', '\\').Any(part => part is "." or "..");
        Require(!mappings.Any(pair => Traversal(pair.Key) || Traversal(pair.Value)), "external-filesystem-path-invalid", 422);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var scanned = MountedSeriesInventory.Inspect(expanded, configuration, cancellation);
        if (scanned.Inventory is null) throw new RecoveryProblem("external-filesystem-" + scanned.Reason, 422);
        var episodes = new HashSet<string>(StringComparer.Ordinal); var gaps = new HashSet<string>(StringComparer.Ordinal);
        var candidates = Competitors(owner, scope);
        var sequence = state.GetSeries(owner, p.SeriesId, cancellation)!.Identification == NativeIdentification.Sequence;
        Require(task!.Rules.Any(r => candidates.Any(c => c.Name == r.Name && c.Identity.Is(p.SeriesId))), "external-identity-ambiguous", 409);
        foreach (var name in scanned.Inventory.MediaFiles)
        {
            cancellation.ThrowIfCancellationRequested();
            Require(timer.Elapsed <= InventoryLimits.Default.EffectiveTimeout, "external-filesystem-resource-limit", 422);
            var title = Compact(name);
            var parsed = candidates.Where(c => c.Spellings.Any(s => MayName(title, s)))
                .Select(c => (c.Identity, Result: OfflineSeriesParser.Parse(name, c.Name, c.Options, cancellation: cancellation))).ToArray();
            cancellation.ThrowIfCancellationRequested();
            if (parsed.Any(r => r.Result.Status is not (SeriesParseStatus.Success or SeriesParseStatus.NoMatch)))
            { gaps.Add("media-parse-unavailable"); continue; }
            var matched = parsed.Where(r => r.Result.Status == SeriesParseStatus.Success && r.Result.Value is not null).ToArray();
            // A file that no identity concerning the target parses belongs to others; not a gap here.
            if (!matched.Any(r => r.Identity.Concerns(p.SeriesId))) continue;
            // Presence is recorded only for a unique identity, never chosen because it was requested.
            if (!matched.All(r => r.Identity.Is(p.SeriesId))) { gaps.Add("ambiguous-media-identity"); continue; }
            var values = matched.Select(r => r.Result.Value!).ToArray();
            if (values.Any(r => r.IdType != (sequence ? "sequence" : "ep") || r.SeasonPack || r.Special || r.Episodes != 1) ||
                values.SelectMany(r => r.Identifiers).Distinct().Count() != 1 || !(sequence ? AcquisitionIdentity.IsSequence(values[0].Identifiers[0]) : NativeStateStore.IsCanonicalEpisode(values[0].Identifiers[0])))
            { gaps.Add("ambiguous-media-identification"); continue; }
            episodes.Add(values[0].Identifiers[0]);
        }
        return (scope, HistoricalBaselines.Hash(new { metadata = Convert.ToHexStringLower(scanned.Inventory.Fingerprint), mappings = configuration["FLEXGET_SERIES_MOUNTS"], p.TaskId }), episodes.Order(StringComparer.Ordinal).ToArray(),
            gaps.Order(StringComparer.Ordinal).ToArray(), scanned.Provenance);
    }

    private sealed record Competitor(string Name, SeriesParseOptions Options, string[] Spellings, EvidenceAssociation Identity);

    /// <summary>
    /// Every identity that could claim a media file in a configured filesystem scope: each rule
    /// of every configured task (a media directory can be shared across tasks and series) and
    /// each registered native name, resolved through the shared association contract. A rule
    /// whose name is not registered is an unknown competing identity, never the target. A series
    /// that is verified to be numbered is read by its numbers, as an execution reads it.
    /// </summary>
    private Competitor[] Competitors(string owner, Scope scope)
    {
        var resolver = state.Associations(owner);
        SeriesParseOptions Numbered(SeriesParseOptions options, EvidenceAssociation identity) =>
            identity.SeriesId is { } id && state.GetSeries(owner, id)?.Identification == NativeIdentification.Sequence && options.IdentifiedBy == SeriesIdentification.Auto
                ? options with { IdentifiedBy = SeriesIdentification.Sequence } : options;
        var configured = scope.Configured.SelectMany(t => t.Rules).Select(r => new Competitor(r.Name, r.Options,
            [.. (r.Options.AlternateNames ?? []).Prepend(r.Name)], resolver.Resolve(null, r.Name, null, historical: false)));
        var registered = resolver.Claims.Where(c => c.Exists).Select(c => new Competitor(c.Normalized, new SeriesParseOptions(),
            [c.Normalized], resolver.Resolve(null, c.Normalized, null, historical: false)));
        return [.. configured.Concat(registered).Select(c => c with { Options = Numbered(c.Options, c.Identity) }).DistinctBy(c => (c.Name, c.Options, c.Identity.Kind, c.Identity.SeriesId))];
    }

    /// <summary>Letters, digits and ampersands only, in lower case: what a parser name pattern can span.</summary>
    private static string Compact(string text) =>
        new([.. text.Where(c => char.IsLetterOrDigit(c) || c == '&').Select(char.ToLowerInvariant)]);

    /// <summary>
    /// A conservative necessary condition for the parser to find this spelling: its name pattern
    /// spans the spelling's letters and digits in order, with only optional separators between
    /// them. Spellings the pattern treats specially (non-ASCII text, an ampersand or "and") are
    /// always parsed.
    /// </summary>
    private static bool MayName(string compactTitle, string spelling)
    {
        if (spelling.Any(c => c > 127 || c == '&') || Regex.IsMatch(spelling, @"\band\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
        if (spelling.EndsWith(')') && spelling.LastIndexOf('(') is var open and >= 0) spelling = open == 0 ? spelling[..^1] : spelling[..open];
        var compact = Compact(spelling);
        return compact.Length == 0 || compactTitle.Contains(compact, StringComparison.Ordinal);
    }

    internal Task<object> PreviewFilesystem(string owner, FilesystemEvidenceProposal p, CancellationToken cancellation) => boundary.Locked(owner, () =>
    {
        using var lease = sources.Acquire(); var scan = Scan(owner, p, lease, cancellation);
        return new { revision = Revision(p, scan.Scope, new { scan.Fingerprint, scan.Episodes, scan.Gaps }),
            episodes = scan.Episodes, gaps = scan.Gaps, provenance = scan.Provenance, canRecord = scan.Episodes.Length != 0,
            historicalAbsenceEstablished = false };
    }, cancellation);

    internal Task<object> ConfirmFilesystem(string owner, FilesystemEvidenceConfirmation c, CancellationToken cancellation)
    {
        Require(c.Proposal is not null && c.Confirm && Opaque(c.RequestId) && Text(c.Revision, 64));
        return boundary.Locked(owner, () =>
        {
            var digest = HistoricalBaselines.Hash(new { c.Proposal, c.Revision });
            var previous = Previous(owner, c.Proposal.SeriesId, c.RequestId, digest);
            if (previous.Length != 0) return Result(previous);
            using var lease = sources.Acquire(); var scan = Scan(owner, c.Proposal, lease, cancellation);
            Require(c.Revision == Revision(c.Proposal, scan.Scope, new { scan.Fingerprint, scan.Episodes, scan.Gaps }), "external-evidence-stale", 409);
            Require(scan.Episodes.Length != 0, "external-no-unambiguous-episodes", 422);
            var records = scan.Episodes.Select(episode => new ExternalEpisodeEvidence("XE" + HistoricalBaselines.Hash(new { owner, c.RequestId, episode })[..24],
                owner, c.Proposal.SeriesId, episode, "filesystem-presence", "configured-media-inventory", scan.Fingerprint,
                clock.GetUtcNow(), null, null, null, owner, "Explicitly scoped read-only media observation", "Episode presence observed; acquisition attributes unknown",
                c.RequestId, digest, JsonSerializer.Serialize(new { c.Proposal, scan.Scope.Configuration, scan.Gaps, c.Revision,
                    basis = "filesystem-observation-not-acquisition" }, HistoricalBaselines.Json))).ToArray();
            state.RecordExternalEvidence(owner, c.Proposal.SeriesId, records, scan.Scope.Revision, cancellation);
            return Result(records);
        }, cancellation);
    }

    internal Task<object> ChangeStatus(string owner, ExternalStatusProposal p, CancellationToken cancellation)
    {
        Require(p.Confirm && Opaque(p.RequestId) && Text(p.Reason, 2048) && p.Status is "disputed" or "withdrawn" or "superseded");
        return boundary.Locked(owner, () =>
        {
            var records = state.ExternalEvidence(owner, p.SeriesId);
            var record = records.SingleOrDefault(r => r.Id == p.EvidenceId) ?? throw new RecoveryProblem("external-evidence-unknown", 404);
            var digest = HistoricalBaselines.Hash(p);
            var statuses = state.ExternalStatuses(owner, p.SeriesId);
            if (statuses.FirstOrDefault(s => s.RequestId == p.RequestId) is { } old)
            { Require(old.Digest == digest, "external-request-reused", 409); return new { statusId = old.Id }; }
            using var lease = sources.Acquire(); _ = ReadScope(owner, p.SeriesId, lease, cancellation);
            Require(p.Revision == HistoricalBaselines.Hash(new { record, statuses }), "external-evidence-stale", 409);
            Require(p.Status != "superseded" || records.Any(r => r.Id == p.SupersededBy && r.Id != record.Id && r.Episode == record.Episode), "external-supersession-invalid", 422);
            var status = new ExternalEvidenceStatus("XS" + HistoricalBaselines.Hash(new { owner, p.RequestId })[..24], owner, record.Id,
                p.Status, p.SupersededBy, owner, p.Reason, p.RequestId, digest, clock.GetUtcNow());
            state.RecordExternalStatus(p.SeriesId, status, cancellation); return new { statusId = status.Id };
        }, cancellation);
    }
}

public static class ExternalEpisodeEvidenceEndpoints
{
    public static void MapExternalEpisodeEvidence(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/management/external-episode-evidence").RequireAuthorization(RecoveryOperators.Policy);
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(ctx); }
            catch (RecoveryProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (ExecutionProblem) { return Results.Json(new { error = "external-input-invalid" }, statusCode: 400); }
            catch (OperationCanceledException) { return Results.Json(new { error = "external-evidence-cancelled" }, statusCode: 408); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or SqliteException or JsonException or ArgumentException or FormatException)
            { return Results.Json(new { error = "external-evidence-unavailable" }, statusCode: 503); }
        });
        string Owner(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        group.MapPost("/preview", async (HttpContext c, ExternalEvidenceService s) => Results.Ok(await s.Preview(Owner(c), await ExecutionEndpoints.Read<ExternalEpisodeProposal>(c, 16384, 12), c.RequestAborted)));
        group.MapPost("/confirm", async (HttpContext c, ExternalEvidenceService s) => Results.Ok(await s.Confirm(Owner(c), await ExecutionEndpoints.Read<ExternalEpisodeConfirmation>(c, 16384, 12), c.RequestAborted)));
        group.MapPost("/filesystem/preview", async (HttpContext c, ExternalEvidenceService s) => Results.Ok(await s.PreviewFilesystem(Owner(c), await ExecutionEndpoints.Read<FilesystemEvidenceProposal>(c), c.RequestAborted)));
        group.MapPost("/filesystem/confirm", async (HttpContext c, ExternalEvidenceService s) => Results.Ok(await s.ConfirmFilesystem(Owner(c), await ExecutionEndpoints.Read<FilesystemEvidenceConfirmation>(c), c.RequestAborted)));
        group.MapPost("/status", async (HttpContext c, ExternalEvidenceService s) => Results.Ok(await s.ChangeStatus(Owner(c), await ExecutionEndpoints.Read<ExternalStatusProposal>(c, 8192), c.RequestAborted)));
    }
}
