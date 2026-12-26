using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Import
{
    /// <summary>
    /// The management surface of series imports. Every route requires an explicitly listed
    /// operator, see <see cref="SeriesImportOperators"/>; an operator still sees only their own
    /// state. Antiforgery is enforced by the application for the import.
    /// </summary>
    public static class SeriesImportEndpoints
    {
        private const int MaximumPerPage = 100;
        private const int MaximumSeriesIdLength = 64;

        public static void MapSeriesImport(this RouteGroupBuilder api)
        {
            // On the group, so that every route of it is covered before any handler runs.
            var group = api.MapGroup("/management/series-import").RequireAuthorization(SeriesImportOperators.Policy);
            group.AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try { return await next(context); }
                catch (SeriesImportProblem e) { return Error(e.Message, e.Status); }
                catch (ExecutionProblem e)
                {
                    return Error(e.Message == "execution-input-invalid" ? "series-import-input-invalid" : "series-import-unavailable",
                        e.Message == "execution-input-invalid" ? 400 : 503);
                }
                catch (OperationCanceledException) { return Error("series-import-cancelled", 408); }
                // Codes only: a message can carry a path or a connection.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                    or InvalidOperationException or SqliteException or ArgumentException or JsonException
                    or NativeHistoryOverflowException)
                {
                    return Error("series-import-unavailable", 503);
                }
            });

            group.MapPost("", async (HttpContext context, SeriesImportService imports) =>
            {
                if (context.Request.Query.Count > 0) return Error("series-import-input-invalid", 400);
                var input = await ExecutionEndpoints.Read<SeriesImportInput>(context, 256);
                if (!input.Confirm) return Error("series-import-confirmation-required", 400);
                var owner = Owner(context);
                // One worker thread for the whole import, which holds a thread affine source lease.
                // Not cancelled here: a cancelled request must still record how it ended.
                var result = await Task.Run(() => imports.Import(owner, context.RequestAborted), CancellationToken.None);
                Observability.OperationalLog.Write(context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("FlexGet.Api.Import.SeriesImport"),
                    Observability.OperationalEvents.ImportCompleted, ("Outcome", result.Import.State.ToString()));
                var status = result.Import.State switch
                {
                    // A partial import is a finished one; the body says it is not complete.
                    SeriesImportState.Completed or SeriesImportState.Partial => 200,
                    SeriesImportState.SourceRejected => 422,
                    SeriesImportState.Superseded => 409,
                    SeriesImportState.Cancelled => 408,
                    _ => 503
                };
                return Results.Json(result, statusCode: status);
            });

            group.MapGet("", (HttpContext context, SeriesImportService imports) =>
                context.Request.Query.Count > 0
                    ? Error("series-import-input-invalid", 400)
                    : Results.Ok(imports.Status(Owner(context), context.RequestAborted)));

            group.MapGet("/runs", (HttpContext context, SeriesImportService imports) =>
                Paging(context, out var page, out var perPage, out _, "page", "perPage")
                    ? Results.Ok(imports.History(Owner(context), page, perPage))
                    : Error("series-import-input-invalid", 400));

            group.MapGet("/series", async (HttpContext context, SeriesImportService imports) =>
            {
                if (!Paging(context, out var page, out var perPage, out var compare, "page", "perPage", "compare"))
                    return Error("series-import-input-invalid", 400);
                var owner = Owner(context);
                return Results.Ok(await Task.Run(() => imports.Series(owner, page, perPage, compare, context.RequestAborted)));
            });

            group.MapGet("/series/{id}", async (string id, HttpContext context, SeriesImportService imports) =>
            {
                if (!Paging(context, out _, out _, out var compare, "compare"))
                    return Error("series-import-input-invalid", 400);
                var owner = Owner(context);
                var found = id.Length > MaximumSeriesIdLength || id.Any(char.IsControl) ? null
                    : await Task.Run(() => imports.One(owner, id, compare, context.RequestAborted));
                return found is null ? Error("series-import-series-not-found", 404) : Results.Ok(found);
            });
        }

        private static IResult Error(string code, int status) => Results.Json(new { error = code }, statusCode: status);

        private static string Owner(HttpContext context) =>
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();

        /// <summary>Only the named query parameters, once each. Anything else is refused.</summary>
        private static bool Paging(HttpContext context, out int page, out int perPage, out bool compare, params string[] allowed)
        {
            page = 1;
            perPage = 20;
            compare = false;
            foreach (var (name, values) in context.Request.Query)
            {
                if (!allowed.Contains(name, StringComparer.Ordinal) || values.Count != 1) return false;
                if (name == "compare")
                {
                    if (!bool.TryParse(values[0], out compare)) return false;
                    continue;
                }
                if (!int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
                    return false;
                if (name == "page") page = number;
                else perPage = Math.Min(number, MaximumPerPage);
            }
            return true;
        }
    }
}
