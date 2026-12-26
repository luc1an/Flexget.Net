using Microsoft.Data.Sqlite;
using FlexGet.Api.State;
using System.Security.Claims;

namespace FlexGet.Api.Series
{
    public static class SeriesEndpoints
    {
        public static void MapSeriesReads(this RouteGroupBuilder api)
        {
            api.MapGet("/series", (HttpContext http, SeriesReader series, string? in_config, string? query, int? page, int? per_page, string? order, string? sort_by) =>
            {
                try
                {
                    if (sort_by is not (null or "show_name")) return Results.BadRequest(new { error = "sort_by must be show_name" });
                    var result = series.List(in_config ?? "configured", query, page ?? 1, per_page ?? 20, order ?? "asc", http.RequestAborted, http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");
                    http.Response.Headers["X-Total-Count"] = result.Total.ToString();
                    http.Response.Headers["X-Pagination-Page"] = result.Page.ToString();
                    http.Response.Headers["X-Pagination-Per-Page"] = result.PerPage.ToString();
                    if (result.Total > 0 && result.Items.Count == 0)
                        return Results.NotFound(new { error = "Requested series page does not exist." });
                    return Results.Ok(result.Items.Select(x => new { id = x.Id, name = x.Name, alternate_names = x.AlternateNames, in_tasks = x.InTasks, artwork_url = x.ArtworkUrl, artwork_status = x.ArtworkStatus, metadata = x.Metadata, history_state = x.HistoryState, history_source = x.HistorySource }));
                }
                catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
                catch (FileNotFoundException) { return Results.Problem("Legacy database not found.", statusCode: 503); }
                catch (LegacySeriesSchemaException) { return Results.Problem("Unsupported legacy series database schema.", statusCode: 503); }
                catch (SqliteException) { return Results.Problem("Legacy series database is unavailable or incompatible.", statusCode: 503); }
                catch (NativeHistoryOverflowException) { return Results.Problem("Series history exceeds the supported read limit.", statusCode: 503); }
                catch (InvalidOperationException) { return Results.Problem("Series storage or configuration unavailable.", statusCode: 503); }
            });
            // Existing /api authentication and CSRF middleware protect this cache-only mutation.
            api.MapPost("/series/{id}/artwork/invalidate", (string id, SeriesReader series, HttpContext http) =>
            {
                try { return series.InvalidateArtwork(id, http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", http.RequestAborted) ? Results.NoContent() : Results.NotFound(); }
                catch (Exception e) when (e is IOException or InvalidOperationException or SqliteException or LegacySeriesSchemaException)
                { return Results.Problem("Series artwork cache unavailable.", statusCode: 503); }
            });
            api.MapGet("/series/{id}", (string id, SeriesReader series, HttpContext http) =>
            {
                try
                {
                    var result = series.Get(id, http.RequestAborted, http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");
                    return result is null ? Results.NotFound() : Results.Ok(new { id = result.Id, name = result.Name, alternate_names = result.AlternateNames, in_tasks = result.InTasks, artwork_url = result.ArtworkUrl, artwork_status = result.ArtworkStatus, metadata = result.Metadata, history_state = result.HistoryState, history_source = result.HistorySource, episodes = result.Episodes, seasons = result.Seasons, refusals = result.Refusals });
                }
                catch (FileNotFoundException) { return Results.Problem("Legacy database not found.", statusCode: 503); }
                catch (LegacySeriesSchemaException) { return Results.Problem("Unsupported legacy series database schema.", statusCode: 503); }
                catch (SqliteException) { return Results.Problem("Legacy series database is unavailable or incompatible.", statusCode: 503); }
                catch (NativeHistoryOverflowException) { return Results.Problem("Series history exceeds the supported read limit.", statusCode: 503); }
                catch (InvalidOperationException) { return Results.Problem("Series storage or configuration unavailable.", statusCode: 503); }
            });
        }
    }
}
