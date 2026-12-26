using FlexGet.Api.Execution;
using FlexGet.Scheduling;

namespace FlexGet.Api.IntegrationTests;

internal static class ScheduleGrantFixture
{
    internal static ScheduleGrant Authorize(ExecutionHistoryStore store, string owner, string scheduleId)
    {
        var schedule = store.GetSchedule(owner, scheduleId)!;
        var authority = store.GetScheduleAuthority(owner, scheduleId);
        return store.CreateScheduleGrant(owner, scheduleId, schedule.Definition.Revision, schedule.ConfigurationFingerprint,
            authority.Version, Guid.NewGuid().ToString("N"));
    }
}
