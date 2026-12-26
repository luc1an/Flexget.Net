using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.State;
using FlexGet.SeriesParsing;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Series;

internal sealed class RegistrationProblem(string code, int status = 409) : Exception(code)
{
    internal int Status => status;
}

internal sealed record RegistrationRequest(string Name, string ConfigurationDigest, bool Confirm);

/// <summary>Explicit identity-only registration; no historical source, event replay or acquisition.</summary>
internal sealed class NativeSeriesRegistration(ImportedSources sources, NativeStateStore state,
    IExecutionHistoryStore history, StorePairing pairing, ExecutionGate gate, SeriesImportService imports, TimeProvider clock)
{
    private sealed record Configuration(string Digest, IReadOnlyList<ConfiguredSeriesTask> Tasks);

    private Configuration Read(ImportedSources.Lease lease, CancellationToken cancellation)
    {
        if (lease.ConfigurationPath is not { } path || !File.Exists(path) || new FileInfo(path).Length > TaskYamlMetadata.MaximumBytes)
            throw new RegistrationProblem("native-registration-configuration-unavailable", 422);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > TaskYamlMetadata.MaximumBytes) throw new RegistrationProblem("native-registration-configuration-unavailable", 422);
        var yaml = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        if (!ConfigurationEditor.Validate(yaml, cancellation).Valid)
            throw new RegistrationProblem("native-registration-configuration-unavailable", 422);
        var tasks = ConfiguredSeriesTasks.Read(yaml, clock.GetUtcNow(), cancellation);
        if (tasks.Any(t => t.Rules.Count == 0)) throw new RegistrationProblem("native-registration-configuration-unavailable", 422);
        return new(Convert.ToHexStringLower(SHA256.HashData(bytes)), tasks);
    }

    internal object Preview(CancellationToken cancellation)
    {
        using var lease = sources.Acquire();
        var configuration = Read(lease, cancellation);
        return new { configurationDigest = configuration.Digest,
            names = configuration.Tasks.SelectMany(t => t.Rules).Select(r => r.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            // Per configured name: the tasks naming it and the alternate names its rules declare
            // (S9.1 Stage 8, shown before confirmation). Registration itself still decides the
            // final name set, including alternates linked through other rules.
            series = configuration.Tasks.SelectMany(t => t.Rules.Select(r => (Task: t.Name, Rule: r))).GroupBy(r => r.Rule.Name, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new
                {
                    name = g.Key,
                    tasks = g.Select(r => r.Task).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
                    alternateNames = g.SelectMany(r => r.Rule.Options.AlternateNames ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                }),
            establishesHistoricalCompleteness = false };
    }

    internal async Task<object> Register(string owner, RegistrationRequest request, CancellationToken cancellation)
    {
        if (!request.Confirm) throw new RegistrationProblem("native-registration-confirmation-required", 400);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128 || request.Name.Any(char.IsControl) ||
            request.ConfigurationDigest is not { Length: 64 } || request.ConfigurationDigest.Any(c => !char.IsAsciiHexDigit(c)))
            throw new RegistrationProblem("native-registration-input-invalid", 400);
        // Unlike submission, this explicit management operation may wait for its turn. All
        // configuration/identity/authority evidence is read after acquiring the shared gate.
        await gate.Semaphore.WaitAsync(cancellation);
        try
        {
            using var ownership = history.AcquireExecutionLease();
            using var turn = imports.TryHold(owner) ?? throw new RegistrationProblem("series-import-busy");
            return await Task.Run(() => RegisterCore(owner, request, cancellation), cancellation);
        }
        finally { gate.Semaphore.Release(); }
    }

    private object RegisterCore(string owner, RegistrationRequest request, CancellationToken cancellation)
    {
        // This lease must be acquired/disposed on this same thread. No Python DB is read.
        using var lease = sources.Acquire();
        var configuration = Read(lease, cancellation);
        if (configuration.Digest != request.ConfigurationDigest) throw new RegistrationProblem("native-registration-configuration-stale");
        if (!pairing.Inspect().Paired) throw new RegistrationProblem("native-registration-database-unpaired");
        var ledger = (IPairingLedger)history;
        if (ledger.OutstandingSeriesAuthority() is not null) throw new RegistrationProblem("native-registration-authority-protected");
        var normalized = SeriesReader.NormalizeName(request.Name);
        var rules = configuration.Tasks.SelectMany(t => t.Rules.Select(r => (Task: t.Name, Rule: r))).ToArray();
        var selected = rules.Where(r => SeriesReader.NormalizeName(r.Rule.Name) == normalized).ToArray();
        if (selected.Length == 0) throw new RegistrationProblem("native-registration-series-not-configured", 422);
        // Differently spelled canonical declarations that collapse to one name need review.
        if (selected.Select(r => r.Rule.Name).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new RegistrationProblem("native-registration-identity-ambiguous");
        var name = selected[0].Rule.Name;
        var existing = state.ResolveSeries(owner, name, cancellation);
        var names = selected.SelectMany(r => (r.Rule.Options.AlternateNames ?? []).Prepend(r.Rule.Name))
            .Select(SeriesReader.NormalizeName).ToHashSet(StringComparer.Ordinal);
        if (existing is not null)
        {
            names.Add(existing.NormalizedName);
            foreach (var alias in state.SeriesAliases(owner, existing.Id, cancellation)) names.Add(alias.Normalized);
        }
        // Include transitive configured alternate names before checking any ownership.
        int count;
        do
        {
            count = names.Count;
            foreach (var rule in rules.Where(r => (r.Rule.Options.AlternateNames ?? []).Prepend(r.Rule.Name)
                         .Select(SeriesReader.NormalizeName).Any(names.Contains)))
                foreach (var spelling in (rule.Rule.Options.AlternateNames ?? []).Prepend(rule.Rule.Name))
                    names.Add(SeriesReader.NormalizeName(spelling));
        } while (names.Count != count);
        var related = rules.Where(r => (r.Rule.Options.AlternateNames ?? []).Prepend(r.Rule.Name)
            .Select(SeriesReader.NormalizeName).Any(names.Contains)).ToArray();
        foreach (var rule in related)
        {
            if (SeriesReader.NormalizeName(rule.Rule.Name) != normalized &&
                (existing is null || state.ResolveSeries(owner, rule.Rule.Name, cancellation)?.Id != existing.Id))
                throw new RegistrationProblem("native-registration-identity-ambiguous");
            foreach (var spelling in (rule.Rule.Options.AlternateNames ?? []).Prepend(rule.Rule.Name))
            {
                var n = SeriesReader.NormalizeName(spelling);
                if (n.Length == 0 || n.Length > 128) throw new RegistrationProblem("native-registration-identity-ambiguous");
                names.Add(n);
                if (state.ResolveSeries(owner, spelling, cancellation) is { } other && other.Id != existing?.Id)
                    throw new RegistrationProblem("native-registration-identity-ambiguous");
            }
        }
        if (related.Select(r => r.Rule.Options.IdentifiedBy).Where(m => m != SeriesIdentification.Auto).Distinct().Count() > 1 ||
            related.Select(r => r.Rule.Begin).Where(b => b is not null).Distinct(StringComparer.Ordinal).Count() > 1)
            throw new RegistrationProblem("native-registration-configuration-contradictory", 422);
        if (state.FrozenSeries().Any(f =>
            {
                var frozen = state.GetSeries(f.Owner, f.SeriesId, cancellation);
                return frozen is null || names.Contains(frozen.NormalizedName) ||
                    state.SeriesAliases(f.Owner, f.SeriesId, cancellation).Any(a => names.Contains(a.Normalized));
            }))
            throw new RegistrationProblem("native-registration-authority-protected");
        var series = state.RegisterConfiguredSeries(owner, name, names.ToArray(), related.Select(r => r.Task).Distinct(StringComparer.Ordinal).ToArray(), cancellation);
        return new { seriesId = series.Id, reused = existing is not null, lifecycle = series.Lifecycle.ToString().ToLowerInvariant(),
            historyState = series.HistoryState.ToString().ToLowerInvariant(), identification = series.Identification,
            origin = series.Origin, historicalCompletenessChanged = false };
    }
}

public static class NativeSeriesRegistrationEndpoints
{
    public static void MapNativeSeriesRegistration(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/management/native-series/registration").RequireAuthorization(SeriesImportOperators.Policy);
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            if (context.HttpContext.Request.Query.Count != 0) return Results.Json(new { error = "native-registration-input-invalid" }, statusCode: 400);
            try { return await next(context); }
            catch (RegistrationProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (ExecutionProblem) { return Results.Json(new { error = "native-registration-input-invalid" }, statusCode: 400); }
            catch (OperationCanceledException) { return Results.Json(new { error = "native-registration-cancelled" }, statusCode: 408); }
            catch (NativeSeriesFrozenException) { return Results.Json(new { error = "native-registration-authority-protected" }, statusCode: 409); }
            catch (NativeSeriesConflictException) { return Results.Json(new { error = "native-registration-identity-ambiguous" }, statusCode: 409); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                or ArgumentException or KeyNotFoundException or SqliteException or JsonException)
            { return Results.Json(new { error = "native-registration-unavailable" }, statusCode: 503); }
        });
        group.MapGet("", async (NativeSeriesRegistration service, HttpContext context) =>
            Results.Ok(await Task.Run(() => service.Preview(context.RequestAborted), context.RequestAborted)));
        group.MapPost("", async (NativeSeriesRegistration service, HttpContext context) =>
        {
            var input = await ExecutionEndpoints.Read<RegistrationRequest>(context, 1024);
            var owner = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
            return Results.Ok(await service.Register(owner, input, context.RequestAborted));
        });
    }
}
