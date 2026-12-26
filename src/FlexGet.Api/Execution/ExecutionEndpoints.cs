using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;

namespace FlexGet.Api.Execution
{
    public static class ExecutionEndpoints
    {
        public static void MapControlledExecution(this RouteGroupBuilder api)
        {
            var group = api.MapGroup("/execution");
            group.AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (MetadataProblem e)
                {
                    return Results.Json(new { error = e.Message }, statusCode: e.Status);
                }
                catch (ExecutionProblem e)
                {
                    return Results.Json(new { error = e.Message }, statusCode: e.Status);
                }
                catch (SimulationProblem e)
                {
                    return Results.Json(new { error = e.Message }, statusCode: e.Status);
                }
                catch (OperationCanceledException)
                {
                    return Results.Json(new { error = "execution-cancelled" }, statusCode: 408);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or JsonException or ArgumentException)
                {
                    return Results.Json(new { error = "execution-service-unavailable" }, statusCode: 503);
                }
            });
            FlexGet.Api.Trackers.PrivateTrackerEndpoints.MapPrivateTrackers(group);
            static string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
            group.MapGet("/status", (IConfiguration config) => new { enabled = TransmissionSettings.Enabled(config), schedulerEnabled = true, requiresStandingAuthorization = true, learning = "not-implemented-legacy-read-only" });
            group.MapGet("/history/{id}/schedule-recovery", (string id, HttpContext context, IScheduleRecoveryRepository recovery) =>
            {
                var item = recovery.GetExecutionRecovery(Owner(context), id, context.RequestAborted);
                return item is null ? Results.NotFound(new { error = "scheduled-recovery-not-found" }) : ScheduleManagementEndpoints.Json(item);
            });
            group.MapPost("/connection-test", async (IConfiguration config, ITransmissionClient client, HttpContext context) =>
            {
                var session = await client.Verify(TransmissionSettings.Read(config), context.RequestAborted);
                return Results.Ok(new { status = "connected", rpcVersion = session.RpcVersion });
            });
            group.MapPost("/plan", async (HttpContext context, ITaskExecutionCoordinator coordinator) =>
            {
                var input = await Read<PlanInput>(context);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                return Results.Ok(await Task.Run(() => coordinator.Plan(Owner(context), input.Task ?? "", input.OrderingMode, limit.Token), limit.Token));
            });
            group.MapPost("/confirm", async (HttpContext context, ITaskExecutionCoordinator coordinator) =>
            {
                var input = await Read<Confirmation>(context);
                if (!input.Confirm || !Valid(input.PlanId))
                    return Results.BadRequest(new { error = "explicit-execution-confirmation-required" });
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                return Results.Ok(await coordinator.Execute(Owner(context), input.PlanId, limit.Token));
            });
            group.MapGet("/manual/destinations", (IConfiguration config) => Results.Ok(ManualDestinations.Read(config)));
            group.MapPost("/manual/inspect", async (HttpContext context, ManualTorrentCoordinator coordinator) =>
            {
                var input = await Read<ManualInspectInput>(context, 16384);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                return Results.Ok(await Task.Run(() => coordinator.Inspect(Owner(context), input.Url ?? "", limit.Token), limit.Token));
            });
            group.MapPost("/manual/inspect-simulation", async (HttpContext context, ManualTorrentCoordinator coordinator, RssSimulations simulations) =>
            {
                var input = await Read<SimulationEntryInput>(context);
                if (input.SimulationId is null || !System.Text.RegularExpressions.Regex.IsMatch(input.SimulationId, "^sim-[a-f0-9]{32}$") ||
                    input.EntryId is null || !System.Text.RegularExpressions.Regex.IsMatch(input.EntryId, "^E[1-9][0-9]{0,2}$"))
                    throw new ExecutionProblem("execution-input-invalid", 400);
                var owner = Owner(context);
                var entry = simulations.FindEntry(owner, input.SimulationId, input.EntryId) ?? throw new ExecutionProblem("simulation-entry-unavailable", 404);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                return Results.Ok(await Task.Run(() => coordinator.Inspect(owner, entry.Url, limit.Token, entry.Sequence), limit.Token));
            });
            group.MapPost("/manual/inspect-file", async (HttpContext context, ManualTorrentCoordinator coordinator) =>
            {
                var contentType = context.Request.ContentType?.Split(';')[0].Trim();
                if (contentType is not ("application/x-bittorrent" or "application/octet-stream"))
                    return Results.Json(new { error = "manual-file-content-type" }, statusCode: 415);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                using var buffer = new MemoryStream(); var chunk = new byte[16384]; int read;
                try
                {
                    while ((read = await context.Request.Body.ReadAsync(chunk, limit.Token)) != 0)
                    {
                        if (buffer.Length + read > ManualTorrentCoordinator.MaximumUploadBytes)
                            return Results.Json(new { error = "manual-file-size-limit" }, statusCode: 413);
                        await buffer.WriteAsync(chunk.AsMemory(0, read), limit.Token);
                    }
                }
                catch (BadHttpRequestException e) when (e.StatusCode == 413)
                { return Results.Json(new { error = "manual-file-size-limit" }, statusCode: 413); }
                var bytes = buffer.ToArray();
                return Results.Ok(await Task.Run(() => coordinator.InspectFile(Owner(context), bytes, limit.Token), limit.Token));
            }).WithName("InspectManualTorrentFile");
            group.MapPost("/manual/selection", async (HttpContext context, ManualTorrentCoordinator coordinator) =>
            {
                var input = await Read<ManualSelection>(context);
                if (!Valid(input.PlanId))
                    return Results.BadRequest(new { error = "manual-plan-unavailable" });
                return Results.Ok(coordinator.Select(Owner(context), input.PlanId, input.Kind ?? "", context.RequestAborted));
            });
            group.MapPost("/manual/confirm", async (HttpContext context, ManualTorrentCoordinator coordinator) =>
            {
                var input = await Read<Confirmation>(context);
                if (!input.Confirm || !Valid(input.PlanId))
                    return Results.BadRequest(new { error = "explicit-execution-confirmation-required" });
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromMinutes(1));
                return Results.Ok(await coordinator.Confirm(Owner(context), input.PlanId, limit.Token));
            });
            group.MapDelete("/history/{id}", async (HttpContext context, IExecutionHistoryStore history, ExecutionGate gate, string id) =>
            {
                if (!Valid(id)) return Results.BadRequest(new { error = "history-record-id-invalid" });
                if (!await gate.Semaphore.WaitAsync(0, context.RequestAborted))
                    return Results.Conflict(new { error = "execution-busy" });
                try { history.Remove(Owner(context), id); return Results.NoContent(); }
                finally { gate.Semaphore.Release(); }
            });
            group.MapGet("/history", (HttpContext context, IExecutionHistoryStore history, NativeStateStore state) =>
            {
                var owner = Owner(context); var shared = state.SubmissionSeriesArtworkForOwner(owner);
                return Results.Ok(history.List(owner).Select(record => Artwork(state, owner, history.DescribeRemoval(owner, record), shared)));
            });
            group.MapGet("/history/{id}", (HttpContext context, IExecutionHistoryStore history, NativeStateStore state, string id) => history.Get(Owner(context), id) is { } record ? Results.Ok(Artwork(state, Owner(context), history.DescribeRemoval(Owner(context), record))) : Results.NotFound());
            group.MapPost("/history/{id}/entries/{entryId}/artwork", async (HttpContext context, IExecutionHistoryStore history, NativeStateStore state, string id, string entryId) =>
            {
                if (!Valid(id) || !System.Text.RegularExpressions.Regex.IsMatch(entryId, "^E[1-9][0-9]{0,2}$")) return Results.BadRequest(new { error = "metadata-input-invalid" });
                var owner = Owner(context);
                var entry = history.Get(owner, id)?.Entries.FirstOrDefault(entry => entry.Id == entryId);
                if (entry is null) return Results.NotFound(new { error = "metadata-not-found" });
                var input = await Read<ArtworkInput>(context);
                if (input.Kind is not ("tv" or "movie")) return Results.BadRequest(new { error = "metadata-input-invalid" });
                var name = entry.Manual is { } manual ? (input.Kind == "tv" ? manual.Series ?? manual.Title : manual.Title) : entry.Title;
                name = RssSimulations.ReleaseTitle(name);
                if (name.Length > 128) name = name[..128];
                if (!SeriesMetadataNames.Safe(name)) name = "Submission artwork";
                var target = new MetadataTarget(input.Kind, "submission:" + id, entryId + ":" + input.Kind, name, entry.Manual?.Year);
                var series = input.Kind == "tv" ? SubmissionSeriesArtwork.Target(entry) : null;
                var association = series is null ? state.RegisterMetadata(owner, target) : state.RegisterSubmissionSeriesArtwork(owner, series);
                state.SetSubmissionArtwork(owner, id, entryId, association.Key);
                return Results.Ok(association);
            });
            group.MapPost("/history/{id}/reconcile", async (HttpContext context, ExecutionReconciliationService coordinator, NativeStateStore state, string id) =>
            {
                if (!Valid(id))
                    return Results.BadRequest();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                return Results.Ok(Artwork(state, Owner(context), await coordinator.Reconcile(Owner(context), id, limit.Token)));
            });
        }

        private static ExecutionRecord Artwork(NativeStateStore state, string owner, ExecutionRecord record, IReadOnlyDictionary<string, MetadataAssociation>? shared = null)
        {
            var artwork = state.SubmissionArtwork(owner, record.Id);
            shared ??= state.SubmissionSeriesArtworkForOwner(owner);
            return record with { Entries = record.Entries.Select(entry =>
            {
                artwork.TryGetValue(entry.Id, out var association);
                // An explicit movie association wins over TV inference for this entry.
                if (shared.Count > 0 && association?.Kind != "movie" && SubmissionSeriesArtwork.Target(entry) is { } series && shared.TryGetValue(series.Identity, out var inherited)
                    && (inherited.Selection != "none" || association is null))
                    association = inherited;
                return association is null ? entry : entry with { Metadata = MetadataReference.From(association), MetadataKind = association.Kind };
            }).ToArray() };
        }
        private sealed record ArtworkInput(string Kind);
        private static bool Valid(string? id) => id is { Length: 37 } && id.StartsWith("exec-", StringComparison.Ordinal) && id.AsSpan(5).IndexOfAnyExcept("0123456789abcdef") < 0;
        private sealed record PlanInput(string? Task, string? OrderingMode = null);
        private sealed record ManualInspectInput(string? Url)
        {
            public override string ToString() => "ManualInspectInput";
        }

        private sealed record ManualSelection(string PlanId, string? Kind);
        private sealed record SimulationEntryInput(string SimulationId, string EntryId);
        private sealed record Confirmation(string PlanId, bool Confirm);
        internal static async Task<T> Read<T>(HttpContext context, int maximumBytes = 4096, int maximumDepth = 4)
        {
            if (!context.Request.HasJsonContentType() || context.Request.ContentLength > maximumBytes)
                throw new ExecutionProblem("execution-input-invalid", 400);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[1024];
            int n;
            while ((n = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) != 0)
            {
                if (buffer.Length + n > maximumBytes)
                    throw new ExecutionProblem("execution-input-invalid", 400);
                buffer.Write(chunk, 0, n);
            }

            try
            {
                return JsonSerializer.Deserialize<T>(buffer.ToArray(), new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true, MaxDepth = maximumDepth }) ?? throw new ExecutionProblem("execution-input-invalid", 400);
            }
            catch (JsonException)
            {
                throw new ExecutionProblem("execution-input-invalid", 400);
            }
        }
    }
}
