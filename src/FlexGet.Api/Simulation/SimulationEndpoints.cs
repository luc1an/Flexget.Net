using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlexGet.Api.Simulation
{
    public static class SimulationEndpoints
    {
        public static void MapRssSimulation(this RouteGroupBuilder api)
        {
            var group = api.MapGroup("/simulation");
            group.AddEndpointFilter(async (context, next) => { context.HttpContext.Response.Headers.CacheControl = "no-store"; return await next(context); });
            string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
            group.MapGet("/runs", (HttpContext context, RssSimulations simulations) => Results.Ok(new
            {
                mode = "simulation",
                nonDurable = true,
                effectsEnabled = false,
                capacity = 10,
                items = simulations.List(Owner(context)).Select(r => new { r.SimulationId, r.Task, r.SimulationTime, r.Status, r.Summary, r.SourceGeneration })
            }));
            group.MapGet("/runs/{id}", (HttpContext context, string id, RssSimulations simulations) =>
                simulations.Find(Owner(context), id) is { } record ? Results.Ok(record) : Results.NotFound());
            group.MapPost("/run", async (HttpContext context, RssSimulations simulations, ILogger<RssSimulations> logger) =>
            {
                using var slot = simulations.TryRun();
                if (slot is null) return Results.Conflict(new { error = "simulation-busy" });
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    if (!context.Request.HasJsonContentType()) return Results.BadRequest(new { error = "json-request-required" });
                    using var buffer = new MemoryStream(); var chunk = new byte[16384]; int read;
                    while ((read = await context.Request.Body.ReadAsync(chunk, deadline.Token)) != 0)
                    {
                        if (buffer.Length + read > RssSimulations.MaxRequestBytes) return Results.Problem("simulation-request-size-limit", statusCode: 413);
                        await buffer.WriteAsync(chunk.AsMemory(0, read), deadline.Token);
                    }
                    var payload = buffer.ToArray();
                    using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
                    if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("simulationTime", out var time) && time.ValueKind != JsonValueKind.Null &&
                        (time.ValueKind != JsonValueKind.String || !System.Text.RegularExpressions.Regex.IsMatch(time.GetString()!, "(?:Z|[+-][0-9]{2}:[0-9]{2})$")))
                        return Results.BadRequest(new { error = "simulation-time-requires-explicit-offset" });
                    var request = JsonSerializer.Deserialize<SimulationInput>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true, MaxDepth = 8 });
                    if (request is null) return Results.BadRequest(new { error = "invalid-simulation-request" });
                    if (request.FetchConfiguredRss) deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    logger.LogInformation("RSS simulation started (effects disabled)");
                    var owner = Owner(context);
                    var result = await Task.Run(() => simulations.Run(owner, request, deadline.Token), deadline.Token);
                    return Results.Ok(result);
                }
                catch (SimulationProblem e) { logger.LogWarning("RSS simulation rejected (effects disabled)"); return Results.Json(new { error = e.Message, diagnostics = e.Diagnostics }, statusCode: e.Status); }
                catch (OperationCanceledException) { logger.LogWarning("RSS simulation cancelled (effects disabled)"); return Results.Json(new { error = "simulation-cancelled-or-time-limit" }, statusCode: 408); }
                catch (Exception e) when (e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                { logger.LogWarning("RSS simulation rejected (effects disabled)"); return Results.UnprocessableEntity(new { error = "simulation-input-or-sources-unavailable" }); }
            }).WithName("CapturedRssSimulation");
        }
    }
}
