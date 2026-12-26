using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Series;

/// <summary>
/// One row of the overview: a configured series name, or a native series no configured task
/// names any more. <c>Identity</c>: <c>registered</c>, <c>missing-identity</c>,
/// <c>ambiguous-identity</c> or <c>historical-only</c>. <c>Configured</c> is null when the
/// configuration cannot be read.
/// </summary>
internal sealed record OverviewRow(string Name, string Normalized, bool? Configured, string[] Tasks, string Identity, string? SeriesId,
    string? CanonicalName, string? Lifecycle, string? HistoryState, string? Identification, string? Origin, ReferenceDescriptor? Reference,
    string? ReferenceProblem, string[] Gaps, string NextAction, string[] Categories)
{
    /// <summary>
    /// The configured tasks naming the series that reject what exists on disk: the only
    /// filesystem scopes a bounded inspection may read (by task id, never by path).
    /// </summary>
    public FilesystemScope[] FilesystemScopes { get; init; } = [];
}

internal sealed record FilesystemScope(string Task, string TaskId);

/// <summary>
/// A management overview assembled while one of its inputs moved (S9.1 Stage 8 final R1). It is
/// a temporary refusal: nothing of that reading is returned. <c>Changed</c> names the inputs
/// only: <c>configuration</c>, <c>python-source</c>, <c>native-evidence</c>,
/// <c>historical-references</c>, <c>store-identity</c>, <c>content-read-during-change</c>,
/// <c>reference-read-during-change</c>.
/// </summary>
internal sealed class OverviewChangedProblem(string[] changed) : Exception("overview-evidence-changed")
{
    internal string[] Changed { get; } = changed;
    internal int Status => 409;
}

/// <summary>
/// The Native Series Management overview (S9.1 Stage 8): every configured series name with its
/// native identity and Stage 6 reference, and every native series no longer configured. It is
/// one bounded read of the owner (one reference description per series, as the operational
/// context reads them), writes nothing and keeps nothing between requests. Missing, ambiguous,
/// unsupported, inapplicable and unreadable entries stay in.
/// <para>
/// One coherent reading (S9.1 Stage 8 final R1): the identities of every input (configuration
/// and Python source by content, native evidence revision, material reference revisions, store
/// identities) are read before and again after it is assembled, inside one operation scope that
/// also records every content identity read meanwhile. The configured tasks, the alias index,
/// the reference descriptions and the optional qualification are all read inside that boundary,
/// and the tasks and the qualification use the very configuration bytes the boundary identified.
/// A reading during which any input moved, even one restored before the second identity was
/// read, is refused; a mixed overview is never returned.
/// </para>
/// </summary>
internal sealed class NativeSeriesOverview(NativeStateStore state, IExecutionHistoryStore history,
    HistoricalAssessmentBoundary boundary, Authority.StorePairing pairing)
{
    internal const int MaximumRows = 2000;

    /// <summary>The filters of the overview, by the categories each row carries.</summary>
    internal static readonly string[] Filters =
    [
        "all", "configured", "missing-identity", "ambiguous-identity", "registered-without-reference", "applicable-baseline",
        "imported-reference", "applicable-imported-reference", "inapplicable-imported-reference",
        "verified-import", "unsupported", "reconciled", "inapplicable-reference", "evidence-unavailable",
        "historical-only"
    ];

    /// <summary>
    /// Pairing states in which the state store and the ledger demonstrably do not belong
    /// together: evidence read from both would be mixed, so no overview is assembled.
    /// </summary>
    private static readonly string[] InconsistentStores =
    [
        "installation-mismatch", "ledger-mismatch", "ledger-missing-or-replaced", "ledger-older-than-state", "pairing-evidence-inconsistent",
        "state-mismatch", "state-missing-or-replaced", "state-older-than-ledger"
    ];

    internal sealed record Result(string State, string? Reason, string Configuration, DateTimeOffset AssessedAt,
        IReadOnlyDictionary<string, int?> Summary, OverviewRow[] Rows, string Stores);

    /// <summary>Lets a test change evidence at a step of the assembly. Unused by the application.</summary>
    internal Action<string>? ObserveOverview { get; set; }

    internal Result Read(string owner, DateTimeOffset now, CancellationToken cancellation)
    {
        using var lifetime = history.AcquireExecutionLease();
        // One coherent reading: reference applicability checks reuse its evidence reads, and the
        // scope records every content identity read while it is open.
        using var snapshot = HistoricalSnapshot.Open();
        var stores = pairing.Inspect().State;
        if (InconsistentStores.Contains(stores)) throw new RecoveryProblem("overview-stores-inconsistent", 409);
        var before = boundary.Identity(owner, cancellation);
        // The configured tasks are parsed from the bytes the boundary identifies; an unreadable
        // configuration stays unknown and is never an empty one.
        IReadOnlyList<ConfiguredSeriesTask>? tasks = null;
        if (boundary.Configuration(cancellation) is { Bytes: { } } configuration)
        {
            if (configuration.Digest != before.Configuration) throw new OverviewChangedProblem(["configuration"]);
            try { tasks = ConfiguredSeriesTasks.Read(Encoding.UTF8.GetString(configuration.Bytes!).TrimStart('\uFEFF'), now, cancellation); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or KeyNotFoundException) { }
        }
        ObserveOverview?.Invoke("configuration-read");
        var native = state.ListSeries(owner, cancellation);
        if (native.Count + (tasks?.Sum(t => t.Rules.Count) ?? 0) > MaximumRows) throw new RecoveryProblem("overview-limit", 422);
        var byName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var series in native)
        {
            var names = state.SeriesAliases(owner, series.Id, cancellation).Select(a => a.Normalized).Append(series.NormalizedName)
                .Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (!byName.TryGetValue(name, out var ids)) byName[name] = ids = [];
                ids.Add(series.Id);
            }
        }
        var ledger = (IReleaseLedger)history;
        var described = new Dictionary<string, (ReferenceDescriptor? Reference, string? Problem)>(StringComparer.Ordinal);
        (ReferenceDescriptor? Reference, string? Problem) Describe(string id)
        {
            if (described.TryGetValue(id, out var known)) return known;
            try
            {
                var d = HistoricalReferences.Describe(state, ledger, owner, id, cancellation);
                known = (d, null);
            }
            catch (RecoveryProblem e) { known = (null, e.Message); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or SqliteException or JsonException
                or FormatException or NativeHistoryOverflowException)
            { known = (null, "reference-unavailable"); }
            return described[id] = known;
        }
        var rows = new List<OverviewRow>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        if (tasks is not null)
        {
            var configured = tasks.SelectMany(t => t.Rules.Select(r => (Task: t.Name, r.Name, Scope: t.ExistsSeries ? new FilesystemScope(t.Name, t.TaskId) : null)))
                .GroupBy(r => SeriesReader.NormalizeName(r.Name), StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal);
            foreach (var group in configured)
            {
                cancellation.ThrowIfCancellationRequested();
                var taskNames = group.Select(r => r.Task).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var scopes = group.Select(r => r.Scope).OfType<FilesystemScope>().Distinct().OrderBy(s => s.TaskId, StringComparer.Ordinal).ToArray();
                var ids = byName.GetValueOrDefault(group.Key);
                if (ids is null || ids.Count == 0)
                {
                    rows.Add(Row(group.First().Name, group.Key, true, taskNames, "missing-identity", null, null, null) with { FilesystemScopes = scopes });
                    continue;
                }
                if (ids.Count > 1)
                {
                    rows.Add(Row(group.First().Name, group.Key, true, taskNames, "ambiguous-identity", null, null, null) with { FilesystemScopes = scopes });
                    claimed.UnionWith(ids);
                    continue;
                }
                var id = ids.Single();
                claimed.Add(id);
                var (reference, problem) = Describe(id);
                rows.Add(Row(group.First().Name, group.Key, true, taskNames, "registered", native.First(s => s.Id == id), reference, problem)
                    with { FilesystemScopes = scopes });
            }
        }
        foreach (var series in native.Where(s => !claimed.Contains(s.Id)).OrderBy(s => s.NormalizedName, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            var (reference, problem) = Describe(series.Id);
            // Without a readable configuration it is unknown whether a series is configured.
            rows.Add(Row(series.CanonicalName, series.NormalizedName, tasks is null ? null : false, [], tasks is null ? "registered" : "historical-only",
                series, reference, problem));
        }
        ObserveOverview?.Invoke("references-described");
        var changed = HistoricalAssessmentBoundary.Changed(before, boundary.Identity(owner, cancellation)).ToList();
        // The execution lease only keeps this process's ledger ownership alive; it excludes no
        // pairing change (establishment, adoption, a checkpoint, an older store copy restored
        // under the same identifiers). The pairing is therefore read again: a reading whose
        // stores did not stand in the same pairing throughout is not returned.
        if (pairing.Inspect().State != stores) changed.Add("store-identity");
        // A reference assessment that saw its own inputs move belongs to the same moved reading.
        if (described.Values.Any(d => d.Problem?.EndsWith("-changed-during-assessment", StringComparison.Ordinal) == true))
            changed.Add("reference-read-during-change");
        if (changed.Count != 0) throw new OverviewChangedProblem([.. changed.Distinct(StringComparer.Ordinal)]);
        int Count(string category) => rows.Count(r => r.Categories.Contains(category));
        var summary = new Dictionary<string, int?>
        {
            ["configured"] = tasks is null ? null : rows.Count(r => r.Configured == true),
            ["registered"] = tasks is null ? null : rows.Count(r => r.Configured == true && r.Identity == "registered"),
            ["missingIdentity"] = tasks is null ? null : Count("missing-identity"),
            ["ambiguousIdentity"] = tasks is null ? null : Count("ambiguous-identity"),
            ["historicalOnly"] = tasks is null ? null : Count("historical-only"),
            ["nativeSeries"] = native.Count,
            // Provenance and current applicability apart (S9.1 Stage 8 final R2). The earlier
            // "verifiedImported" stays for compatibility; it is the provenance count, applicable or not.
            ["importedReferences"] = Count("imported-reference"),
            ["applicableImported"] = Count("applicable-imported-reference"),
            ["inapplicableImported"] = Count("inapplicable-imported-reference"),
            ["verifiedImported"] = Count("imported-reference"),
            ["applicableBaselines"] = Count("applicable-baseline"),
            // Rows whose imported history or audited baseline applies now. Disjoint categories.
            ["applicableReferences"] = Count("applicable-imported-reference") + Count("applicable-baseline"),
            ["unsupported"] = Count("unsupported"),
            ["registeredWithoutReference"] = Count("registered-without-reference"),
            // Unsupported imported history or no history established. Disjoint categories.
            ["historyNotEstablished"] = Count("unsupported") + Count("registered-without-reference"),
            ["reconciled"] = Count("reconciled"),
            ["inapplicableReferences"] = Count("inapplicable-reference"),
            ["evidenceUnavailable"] = Count("evidence-unavailable"),
            ["outstandingActions"] = rows.Count(r => !r.NextAction.StartsWith("none", StringComparison.Ordinal))
        };
        return new("assessed", null, tasks is null ? "unavailable" : "readable", now, summary, [.. rows], stores);
    }

    private static OverviewRow Row(string name, string normalized, bool? configured, string[] tasks, string identity, NativeSeriesRecord? series,
        ReferenceDescriptor? reference, string? problem)
    {
        var categories = new List<string>();
        var gaps = new List<string>();
        if (configured == true) categories.Add("configured");
        if (identity is "missing-identity" or "ambiguous-identity" or "historical-only") categories.Add(identity);
        if (identity == "missing-identity") gaps.Add("native-identity-missing");
        if (identity == "ambiguous-identity") gaps.Add("native-identity-ambiguous");
        if (problem is not null) { categories.Add("evidence-unavailable"); gaps.Add(problem); }
        if (reference is not null)
        {
            var applicable = reference.Applicability == "applicable";
            switch (reference.Kind)
            {
                // Imported provenance and current applicability are separate categories (S9.1
                // Stage 8 final R2). "verified-import" is kept as the compatible name of the
                // provenance category, applicable or not; it never says the import applies now.
                case "verified-python-import":
                    categories.Add("imported-reference");
                    categories.Add(applicable ? "applicable-imported-reference" : "inapplicable-imported-reference");
                    categories.Add("verified-import");
                    break;
                case "audited-native-baseline": categories.Add("applicable-baseline"); break;
                case "reviewed-reconciliation": categories.Add("reconciled"); break;
                case "unsupported": categories.Add("unsupported"); break;
                case "incomplete": categories.Add("registered-without-reference"); break;
            }
            // A reference that exists and does not apply now: an invalidated or changed baseline,
            // a reconciliation no longer applicable, an imported history whose source contradicts it.
            if (!applicable && reference.Kind is "inapplicable" or "reviewed-reconciliation" or "verified-python-import")
                categories.Add("inapplicable-reference");
            if (reference.Applicability.Contains("unavailable", StringComparison.Ordinal) && reference.Kind != "incomplete" ||
                reference.Applicability.StartsWith("unverified:", StringComparison.Ordinal))
                categories.Add("evidence-unavailable");
            if (reference.Refusal is not null) gaps.Add(reference.Refusal);
            if (!applicable && reference.Applicability is not ("unsupported" or "unavailable")) gaps.Add(reference.Applicability);
        }
        return new(name, normalized, configured, tasks, identity, series?.Id, series?.CanonicalName,
            series?.Lifecycle.ToString().ToLowerInvariant(), series?.HistoryState.ToString().ToLowerInvariant(), series?.Identification, series?.Origin,
            reference, problem, [.. gaps.Distinct()], NextAction(identity, configured, reference, problem), [.. categories.Distinct()]);
    }

    /// <summary>
    /// The next supported action, from the typed fields above only (documented in
    /// docs/native-series-management-ui.md). It is guidance: every action is still decided by
    /// its own endpoint, which may refuse it. No action activates anything.
    /// </summary>
    internal static string NextAction(string identity, bool? configured, ReferenceDescriptor? reference, string? problem)
    {
        if (identity == "missing-identity") return "register-identity";
        if (identity == "ambiguous-identity") return "resolve-configured-identity";
        if (problem is not null) return "evidence-unavailable";
        if (reference is null) return "evidence-unavailable";
        var a = reference.Applicability;
        var action = reference.Kind switch
        {
            "incomplete" => "establish-history",
            "unsupported" => "review-unsupported-history",
            "inapplicable" => a switch
            {
                "baseline-inapplicable" => "supersede-baseline",
                "baseline-context-changed" => "reassess-baseline",
                _ => "evidence-unavailable"
            },
            "reviewed-reconciliation" => a == "applicable" ? "none-reviewed-history"
                : a.StartsWith("outdated:", StringComparison.Ordinal) || a.StartsWith("contradictory:", StringComparison.Ordinal) ? "review-reconciliation"
                : "evidence-unavailable",
            "verified-python-import" or "audited-native-baseline" => a != "applicable" ? "review-source-evidence"
                : reference.Refusal == "external-episode-evidence-unordered" ? "review-external-evidence"
                : "none-history-established",
            _ => "evidence-unavailable"
        };
        // A series no task names any more needs nothing to keep running.
        return configured == false && action is "review-qualification-evidence" or "establish-history" ? "none-not-configured" : action;
    }
}

public static class NativeSeriesManagementEndpoints
{
    /// <summary>
    /// The management capabilities of the caller: which operator policies admit them. It says
    /// nothing about anyone else, and grants nothing: every endpoint still enforces its own policy.
    /// </summary>
    public static void MapNativeSeriesManagement(this RouteGroupBuilder api)
    {
        api.MapGet("/management/native-series/capabilities", async (HttpContext context, IAuthorizationService authorization) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            async Task<bool> Admitted(string policy) => (await authorization.AuthorizeAsync(context.User, policy)).Succeeded;
            return Results.Ok(new
            {
                recoveryOperator = await Admitted(RecoveryOperators.Policy),
                seriesImportOperator = await Admitted(SeriesImportOperators.Policy),
                installationOperator = await Admitted(InstallationOperators.Policy)
            });
        });

        api.MapGet("/management/native-series/references", async (HttpContext context, NativeSeriesOverview overview, TimeProvider clock,
            int? page, int? perPage, string? filter, string? query) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (page is < 1 or > 10000 || perPage is < 1 or > 100 || filter is not null && !NativeSeriesOverview.Filters.Contains(filter) ||
                query is { Length: > 128 } || query?.Any(char.IsControl) == true)
                return Results.Json(new { error = "overview-query-invalid" }, statusCode: 400);
            var owner = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
            NativeSeriesOverview.Result result;
            try { result = await Task.Run(() => overview.Read(owner, clock.GetUtcNow(), context.RequestAborted), context.RequestAborted); }
            // A reading during which an input moved: which inputs, by name only. Nothing of it is returned.
            catch (OverviewChangedProblem e) { return Results.Json(new { error = e.Message, changed = e.Changed }, statusCode: e.Status); }
            catch (RecoveryProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (OperationCanceledException) { return Results.Json(new { error = "overview-cancelled" }, statusCode: 408); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or SqliteException or JsonException or FormatException)
            { return Results.Json(new { error = "overview-unavailable" }, statusCode: 503); }
            var selected = filter is null or "all" ? result.Rows : result.Rows.Where(r => r.Categories.Contains(filter)).ToArray();
            var needle = query?.Trim();
            if (!string.IsNullOrEmpty(needle))
            {
                var normalized = SeriesReader.NormalizeName(needle);
                selected = [.. selected.Where(r => r.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) || r.Normalized.Contains(normalized, StringComparison.Ordinal) ||
                    r.CanonicalName?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true)];
            }
            int number = page ?? 1, size = perPage ?? 25;
            return Results.Ok(new
            {
                result.State, result.Reason, result.Configuration, result.AssessedAt, result.Summary, stores = result.Stores,
                total = result.Rows.Length, filtered = selected.Length, filter = filter ?? "all", page = number, perPage = size,
                items = selected.Skip((number - 1) * size).Take(size)
            });
        }).RequireAuthorization(RecoveryOperators.Policy);
    }
}
