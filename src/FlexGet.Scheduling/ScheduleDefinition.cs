namespace FlexGet.Scheduling
{
    /// <summary>
    /// The trigger of a schedule. A trigger is one of the two supported kinds: an interval or a
    /// cron expression. A trigger of any other kind is refused by the evaluator.
    /// </summary>
    public abstract record ScheduleTrigger
    {
        /// <summary>The trigger never discloses its own values in a diagnostic.</summary>
        public override string ToString() => "ScheduleTrigger";
    }

    /// <summary>
    /// A trigger that fires on a fixed interval. The occurrences are the whole multiples of
    /// <see cref="IntervalSeconds"/> after <see cref="AnchorUtc"/>, so the schedule never
    /// drifts and never depends on the completion of an earlier occurrence.
    /// </summary>
    public sealed record IntervalTrigger(long IntervalSeconds, DateTimeOffset AnchorUtc) : ScheduleTrigger
    {
        /// <summary>The trigger never discloses its own values in a diagnostic.</summary>
        public override string ToString() => "IntervalTrigger";
    }

    /// <summary>
    /// A trigger that fires on a five field cron expression. The expression is evaluated in the
    /// explicit IANA timezone of the trigger; the host timezone is never used.
    /// </summary>
    public sealed record CronTrigger(string Expression, string TimeZoneId) : ScheduleTrigger
    {
        /// <summary>The trigger never discloses its own values in a diagnostic.</summary>
        public override string ToString() => "CronTrigger";
    }

    /// <summary>
    /// The definition of one schedule.
    /// <para>
    /// The definition is immutable and carries everything the calculation needs: the stable
    /// identity of the schedule, the exact task it runs, the owner it belongs to, whether it is
    /// enabled, the revision of the definition and its trigger.
    /// </para>
    /// <para>
    /// The definition carries no secret and no configuration of the task: the behavior of the
    /// task stays in its YAML configuration.
    /// </para>
    /// </summary>
    public sealed record ScheduleDefinition(string Id, string Task, string Owner, bool Enabled, long Revision,
        ScheduleTrigger? Trigger)
    {
        /// <summary>The definition never discloses its own values in a diagnostic.</summary>
        public override string ToString() => "ScheduleDefinition";
    }
}
