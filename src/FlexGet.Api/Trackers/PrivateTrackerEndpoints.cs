namespace FlexGet.Api.Trackers
{
    public static class PrivateTrackerEndpoints
    {
        public static void MapPrivateTrackers(this RouteGroupBuilder group)
        {
            group.MapGet("/trackers", (PrivateTrackerStore store) => Results.Ok(store.List()));
            group.MapPost("/trackers/save", async (HttpContext context, PrivateTrackerStore store) =>
            {
                var input = await Execution.ExecutionEndpoints.Read<PrivateTrackerInput>(context);
                return Results.Ok(store.Save(input));
            });
            group.MapPost("/trackers/{id}/delete", (string id, PrivateTrackerStore store) =>
            {
                store.Delete(id);
                return Results.Ok(new { deleted = true });
            });
        }
    }
}
