using System.Security.Claims;
using FlexGet.Api.Execution;
using FlexGet.Api.State;

namespace FlexGet.Api.Simulation;

public static class MetadataEndpoints
{
    private sealed record Selection(long TmdbId, long Version);
    private sealed record Revision(long Version);
    private sealed record Bulk(string[] Keys);
    public static void MapMetadata(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/metadata");
        static string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
        static MetadataAssociation Existing(NativeStateStore state, HttpContext context, string key) => state.Metadata(Owner(context), key) ?? throw new MetadataProblem("metadata-not-found", 404);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext; http.Response.Headers.CacheControl = "no-store";
            try
            {
                if (http.Request.RouteValues.TryGetValue("key", out var value) && (value?.ToString() is not { Length: 64 } key || key.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c))))
                    return Results.BadRequest(new { error = "metadata-key-invalid" });
                return await next(context);
            }
            catch (MetadataProblem e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (ExecutionProblem e) { return Results.Json(new { error = "metadata-input-invalid" }, statusCode: e.Status); }
            catch (OperationCanceledException) { return Results.Json(new { error = "metadata-timeout" }, statusCode: 408); }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or ArgumentException)
            { return Results.Json(new { error = "metadata-unavailable" }, statusCode: 503); }
        });
        group.MapGet("/{key}", (HttpContext http, NativeStateStore state, string key) => Results.Ok(Existing(state, http, key)));
        // Optional presentation only: never search for an identity or change a saved selection.
        // Older saved metadata has no backdrop field; read one known TMDb identity without a write.
        group.MapGet("/{key}/backdrop", (HttpContext http, NativeStateStore state, TmdbSeriesArtwork provider, string key) =>
        {
            var before = Existing(state, http, key);
            if (before.Kind != "tv" || before.Selection is not ("manual" or "automatic") || before.TmdbId is not { } id)
                return Results.Ok(new { url = (string?)null });
            var url = before.Information?.BackdropUrl ?? provider.Information("tv", id, http.RequestAborted).Information?.BackdropUrl;
            var current = Existing(state, http, key);
            if (current.Version != before.Version || current.Selection != before.Selection || current.TmdbId != id) url = null;
            // Validate stored bodies too; a URL is never accepted as an arbitrary provider host.
            var prefix = "https://image.tmdb.org/t/p/w1280";
            if (url is null || !url.StartsWith(prefix, StringComparison.Ordinal) || MediaArtwork.BackdropUrl(url[prefix.Length..]) != url) url = null;
            return Results.Ok(new { url });
        });
        group.MapGet("/{key}/candidates", (HttpContext http, NativeStateStore state, TmdbSeriesArtwork provider, string key, string? query, int? page) =>
        {
            var existing = Existing(state, http, key);
            return Results.Ok(provider.Candidates(existing.Kind, query ?? existing.Name, page ?? 1, http.RequestAborted));
        });
        group.MapPut("/{key}", async (HttpContext http, NativeStateStore state, TmdbSeriesArtwork provider, string key) =>
        {
            Existing(state, http, key); var input = await ExecutionEndpoints.Read<Selection>(http);
            if (input.TmdbId <= 0 || input.Version < 0) return Results.BadRequest(new { error = "metadata-input-invalid" });
            return Results.Ok(provider.SelectMetadata(Owner(http), key, input.TmdbId, input.Version, http.RequestAborted));
        });
        group.MapPost("/{key}/refresh", async (HttpContext http, NativeStateStore state, TmdbSeriesArtwork provider, string key) =>
        {
            Existing(state, http, key); var input = await ExecutionEndpoints.Read<Revision>(http);
            if (input.Version < 0) return Results.BadRequest(new { error = "metadata-input-invalid" });
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted); deadline.CancelAfter(TimeSpan.FromSeconds(10));
            return Results.Ok(provider.RefreshMetadata(Owner(http), key, input.Version, deadline.Token));
        });
        group.MapDelete("/{key}", async (HttpContext http, NativeStateStore state, string key) =>
        {
            Existing(state, http, key); var input = await ExecutionEndpoints.Read<Revision>(http);
            if (input.Version < 0) return Results.BadRequest(new { error = "metadata-input-invalid" });
            return Results.Ok(state.ClearMetadata(Owner(http), key, input.Version));
        });
        group.MapPost("/refresh-missing", async (HttpContext http, NativeStateStore state, TmdbSeriesArtwork provider) =>
        {
            var input = await ExecutionEndpoints.Read<Bulk>(http);
            if (input.Keys is null || input.Keys.Length is < 1 or > 20 || input.Keys.Any(key => key is not { Length: 64 } || key.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c))))
                return Results.BadRequest(new { error = "metadata-bulk-invalid" });
            var keys = input.Keys.Distinct(StringComparer.Ordinal).ToArray(); var owner = Owner(http);
            var existing = keys.Select(key => Existing(state, http, key)).ToArray();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted); budget.CancelAfter(TimeSpan.FromSeconds(10));
            var results = new string[keys.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, keys.Length), new ParallelOptions { MaxDegreeOfParallelism = 2 }, (index, _) =>
            {
                var before = existing[index];
                if (before.Selection == "cleared" || before.Information?.PosterUrl is not null) { results[index] = "skipped"; return ValueTask.CompletedTask; }
                if (budget.IsCancellationRequested) { results[index] = "timeout"; return ValueTask.CompletedTask; }
                try
                {
                    var after = provider.RefreshMetadata(owner, before.Key, before.Version, budget.Token);
                    results[index] = after.Information is not null && after.Version > before.Version ? "updated" : after.Status;
                }
                catch (OperationCanceledException) { results[index] = "timeout"; }
                catch (MetadataProblem) { results[index] = "conflict"; }
                return ValueTask.CompletedTask;
            });
            return Results.Ok(new
            {
                total = keys.Length,
                updated = results.Count(status => status == "updated"),
                skipped = results.Count(status => status == "skipped"),
                failed = results.Count(status => status is not ("updated" or "skipped")),
                results = keys.Select((key, index) => new { key, status = results[index], metadata = state.Metadata(owner, key) })
            });
        });
    }
}
