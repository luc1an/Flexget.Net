namespace FlexGet.Api.Execution;

internal sealed record ScheduleIdentity(string Id, string Owner);

/// <summary>Host-only bounded discovery. This does not grant execution or expose cross-owner HTTP reads.</summary>
internal interface IScheduleDiscovery
{
    IReadOnlyList<ScheduleIdentity> ListScheduleIdentities(string? afterId, int limit, CancellationToken cancellation);
}

public sealed partial class ExecutionHistoryStore : IScheduleDiscovery
{
    IReadOnlyList<ScheduleIdentity> IScheduleDiscovery.ListScheduleIdentities(string? afterId, int limit, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidatePage(limit);
        using var db = OpenSchedule();
        // Include disabled definitions and tombstones in pagination. Each page examines at most
        // limit primary-key rows; a damaged revision cannot prevent discovery of other identities.
        using var read = ScheduleCommand(db, null,
            "SELECT id,owner FROM schedule_definitions WHERE id>@after ORDER BY id LIMIT @limit",
            ("@after", afterId ?? ""), ("@limit", limit));
        using var rows = read.ExecuteReader();
        var result = new List<ScheduleIdentity>(limit);
        while (rows.Read()) { cancellation.ThrowIfCancellationRequested(); result.Add(new(rows.GetString(0), rows.GetString(1))); }
        return result;
    }
}
