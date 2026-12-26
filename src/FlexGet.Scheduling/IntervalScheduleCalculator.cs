namespace FlexGet.Scheduling
{
    /// <summary>
    /// Calculates the occurrences of an interval trigger.
    /// <para>
    /// The occurrences are the whole multiples of the interval after the anchor, computed with
    /// integer arithmetic from the anchor itself. The occurrence is therefore never derived from
    /// the completion of an earlier occurrence and the schedule never drifts: a day of downtime
    /// does not move the schedule and a slow occurrence does not postpone the next one.
    /// </para>
    /// </summary>
    internal static class IntervalScheduleCalculator
    {
        /// <summary>
        /// The first occurrence that is strictly after the reference instant, or null when the
        /// occurrence lies outside the representable range.
        /// </summary>
        internal static DateTimeOffset? Next(IntervalTrigger trigger, DateTimeOffset referenceUtc)
        {
            long anchorTicks = trigger.AnchorUtc.UtcTicks;
            long referenceTicks = referenceUtc.UtcTicks;

            // A reference before the anchor has the anchor itself as its first occurrence.
            if (referenceTicks < anchorTicks) return trigger.AnchorUtc;

            long intervalTicks = trigger.IntervalSeconds * TimeSpan.TicksPerSecond;
            // The number of whole intervals that have elapsed since the anchor.
            long elapsed = referenceTicks - anchorTicks;
            long index = elapsed / intervalTicks;
            // The first occurrence strictly after the reference is the next whole multiple.
            // The arithmetic is guarded, so that an extreme anchor and an extreme interval
            // produce a refusal instead of a wrapped number.
            long steps = index + 1;
            if (steps > long.MaxValue / intervalTicks) return null;
            long delta = steps * intervalTicks;
            if (delta > 0 && anchorTicks > long.MaxValue - delta) return null;
            long candidate = anchorTicks + delta;
            if (candidate < DateTime.MinValue.Ticks || candidate > DateTime.MaxValue.Ticks) return null;
            return new DateTimeOffset(candidate, TimeSpan.Zero);
        }
    }
}
