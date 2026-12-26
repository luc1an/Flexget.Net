using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Recovery
{
    /// <summary>
    /// Conflict review and recovery decisions. Every route requires a listed recovery
    /// operator, and an operator sees only their own owner's evidence. Antiforgery is enforced
    /// by the application for every post.
    /// </summary>
    public static class RecoveryEndpoints
    {
        public static void MapRecovery(this RouteGroupBuilder api)
        {
            var group = api.MapGroup("/management/recovery").RequireAuthorization(RecoveryOperators.Policy);
            group.AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try { return await next(context); }
                catch (RecoveryProblem e) { return Error(e.Message, e.Status); }
                catch (ExecutionProblem e) when (e.Message == "execution-input-invalid") { return Error("recovery-input-invalid", 400); }
                catch (ExecutionProblem) { return Error("recovery-unavailable", 503); }
                catch (OperationCanceledException) { return Error("recovery-cancelled", 408); }
                // Codes only: a message can carry a path or a connection.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                    or InvalidOperationException or SqliteException or ArgumentException or JsonException or NativeHistoryOverflowException)
                { return Error("recovery-unavailable", 503); }
            });

            group.MapGet("/conflicts", async (HttpContext context, RecoveryService recovery) =>
            {
                if (!Paging(context, out var page, out var perPage)) return Error("recovery-input-invalid", 400);
                var owner = Owner(context);
                var inventory = await Task.Run(() => recovery.Inventory(owner, context.RequestAborted));
                // Unresolved first, in a stable order.
                var ordered = inventory.Conflicts.OrderBy(c => c.Resolved).ThenBy(c => c.Key, StringComparer.Ordinal).ToArray();
                return Results.Ok(new
                {
                    total = ordered.Length, unresolved = ordered.Count(c => !c.Resolved), inventory.Truncated, page, perPage,
                    items = ordered.Skip((page - 1) * perPage).Take(perPage).Select(View)
                });
            });

            group.MapGet("/dispositions", (HttpContext context, RecoveryService recovery) =>
            {
                if (!Paging(context, out var page, out var perPage)) return Error("recovery-input-invalid", 400);
                var all = recovery.Dispositions(Owner(context), context.RequestAborted);
                return Results.Ok(new { total = all.Count, page, perPage, items = all.Skip((page - 1) * perPage).Take(perPage) });
            });

            group.MapGet("/generations", async (HttpContext context, RecoveryService recovery) =>
            {
                if (!Paging(context, out var page, out var perPage)) return Error("recovery-input-invalid", 400);
                var owner = Owner(context);
                // Each is verified when read, so few at a time.
                var size = Math.Min(perPage, 10);
                var (items, total) = await Task.Run(() => recovery.Generations(owner, page, size, context.RequestAborted));
                return Results.Ok(new { total, page, perPage = size, items });
            });

            group.MapPost("/dispositions", async (HttpContext context, RecoveryService recovery) =>
            {
                var request = await ExecutionEndpoints.Read<RecoveryRequest>(context, 4096);
                var owner = Owner(context);
                var recorded = await recovery.Decide(owner, owner, request, context.RequestAborted);
                return Results.Ok(recovery.Dispositions(owner, context.RequestAborted).Single(d => d.Id == recorded.Id));
            });

            group.MapPost("/dispositions/{id}/apply", async (string id, HttpContext context, RecoveryService recovery) =>
            {
                if (id.Length > 64) return Error("recovery-disposition-unknown", 404);
                var all = await recovery.Retry(Owner(context), id, context.RequestAborted);
                return Results.Ok(all.First(d => d.Id == id));
            });
        }

        private static object View(Conflict conflict) => new
        {
            conflict.Key, conflict.Type, series = conflict.Series, conflict.SeriesName, conflict.Episode, conflict.Revision,
            conflict.Evidence, options = conflict.Options.Select(option => new
            {
                disposition = option, consequences = RecoveryService.Consequences(conflict.Type, option, conflict.Restoration)
            }),
            conflict.Procedure, conflict.Resolved, conflict.Stale,
            disposition = conflict.Disposition is { } d ? new { d.Id, d.Disposition, d.Created } : null
        };

        private static IResult Error(string code, int status) => Results.Json(new { error = code }, statusCode: status);

        private static string Owner(HttpContext context) =>
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();

        private static bool Paging(HttpContext context, out int page, out int perPage)
        {
            page = 1; perPage = 50;
            foreach (var (name, values) in context.Request.Query)
            {
                if (name is not ("page" or "perPage") || values.Count != 1 ||
                    !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 10000)
                    return false;
                if (name == "page") page = number; else perPage = Math.Min(number, 100);
            }
            return true;
        }
    }
}
