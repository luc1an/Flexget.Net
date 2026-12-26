using Cronos;
using NodaTime;
using NodaTime.TimeZones;

namespace FlexGet.Scheduling
{
    /// <summary>The outcome of one search for the next occurrence of a cron trigger.</summary>
    internal enum CronSearchOutcome
    {
        /// <summary>An occurrence was found.</summary>
        Found,
        /// <summary>The expression matches no reachable local time after the reference.</summary>
        NoFurtherOccurrence,
        /// <summary>The search reached its bound before it found an occurrence.</summary>
        SearchLimitExceeded,
        /// <summary>The occurrence lies outside the representable range.</summary>
        Overflow,
    }

    /// <summary>
    /// The result of one search for the next occurrence of a cron trigger.
    /// </summary>
    internal readonly record struct CronSearchResult(CronSearchOutcome Outcome, DateTimeOffset Occurrence)
    {
        /// <summary>A result that carries no occurrence.</summary>
        internal static readonly CronSearchResult None = new(CronSearchOutcome.NoFurtherOccurrence, default);
    }

    /// <summary>
    /// Calculates the occurrences of a cron trigger.
    /// <para>
    /// The calculation runs in two steps. The first step finds the next local time that the
    /// expression matches; the second step turns that local time into a UTC instant with the
    /// daylight saving policy of this runtime. The split is deliberate: the library that
    /// matches the expression is the only authority on when the expression fires, and the
    /// timezone database is the only authority on what a local time means.
    /// </para>
    /// <para>
    /// The policy is: a local time that does not exist, because the clock jumped over it, is
    /// skipped and produces no occurrence; a local time that exists twice, because the clock
    /// fell back, produces exactly one occurrence, at the earlier of the two UTC instants.
    /// </para>
    /// <para>
    /// The search is bounded and every step of it is guarded, so that a reference instant at
    /// the edge of the representable range produces a structured refusal instead of an
    /// exception. The arithmetic of the instants is integer arithmetic on ticks, so it cannot
    /// overflow: the offset of a zone is at most a day, and the range of the runtime is far
    /// wider than that.
    /// </para>
    /// </summary>
    internal sealed class CronScheduleCalculator(CronExpression expression, DateTimeZone zone, int maximumSearchSteps)
    {
        /// <summary>The expression that matches the local times of the schedule.</summary>
        private readonly CronExpression expression = expression;

        /// <summary>The explicit timezone of the schedule.</summary>
        private readonly DateTimeZone zone = zone;

        /// <summary>The bound of the candidate search.</summary>
        private readonly int maximumSearchSteps = maximumSearchSteps;

        /// <summary>
        /// The first occurrence that is strictly after the reference instant, or the reason
        /// why there is none.
        /// </summary>
        internal CronSearchResult Next(DateTimeOffset referenceUtc, CancellationToken cancellation)
        {
            // The offset of the zone at the reference instant turns the reference into the
            // local time of the zone, and the search continues from that local time.
            long referenceOffsetTicks = ToOffsetTicks(zone.GetUtcOffset(Instant.FromDateTimeOffset(referenceUtc)));
            long referenceLocalTicks = referenceUtc.UtcTicks + referenceOffsetTicks;
            if (referenceLocalTicks > DateTime.MaxValue.Ticks)
            {
                // The local time of the reference lies beyond the wall clock that the cron
                // library can express. There is no occurrence that this runtime can name.
                return new(CronSearchOutcome.Overflow, default);
            }
            // A local time that lies before the range of the runtime cannot be searched. The
            // search then starts at the first local time that the range can express, and
            // that boundary is itself a candidate: an occurrence that lies exactly on it
            // can still be strictly after the reference instant. A reference that maps to
            // a representable local time keeps the ordinary exclusive semantics.
            bool clampedFromBelow = referenceLocalTicks < DateTime.MinValue.Ticks;
            DateTime wallClock = clampedFromBelow
                ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)
                : new DateTime(referenceLocalTicks, DateTimeKind.Utc);

            DateTime? wall = NextWallClock(wallClock, inclusive: clampedFromBelow, cancellation);
            for (int step = 0; step < maximumSearchSteps && wall is not null; step++)
            {
                cancellation.ThrowIfCancellationRequested();
                ZoneLocalMapping mapping = zone.MapLocal(LocalDateTime.FromDateTime(wall.Value));
                if (mapping.Count == 0)
                {
                    // A local time that the clock jumped over does not exist and produces
                    // nothing. The whole gap is skipped at once, so that a day that the zone
                    // removed costs one candidate and not a whole day of them.
                    wall = ResumeAfter(mapping.LateInterval.IsoLocalStart, cancellation);
                    continue;
                }
                // The offset of the occurrence. A local time that exists twice has two
                // offsets, and the earlier of the two instants is the one with the larger
                // offset.
                long offsetTicks = mapping.Count == 2
                    ? Math.Max(ToOffsetTicks(mapping.EarlyInterval.WallOffset),
                        ToOffsetTicks(mapping.LateInterval.WallOffset))
                    : ToOffsetTicks(mapping.EarlyInterval.WallOffset);
                long instantTicks = wall.Value.Ticks - offsetTicks;
                if (instantTicks < DateTime.MinValue.Ticks)
                {
                    // The occurrence lies before the range that the runtime can represent.
                    // The search resumes at the first local time whose instant is inside the
                    // range, which is the local time of the beginning of the range.
                    wall = NextWallClock(new DateTime(offsetTicks, DateTimeKind.Utc), inclusive: true, cancellation);
                    continue;
                }
                if (instantTicks > DateTime.MaxValue.Ticks)
                {
                    // The occurrence lies after the range that the runtime can represent.
                    return new(CronSearchOutcome.Overflow, default);
                }
                // The occurrence is an instant, and it is carried as a UTC instant. The
                // offset of a zone is a property of the zone and not of the instant, and the
                // historical offsets of the database carry a precision that a timestamp
                // cannot express.
                DateTimeOffset occurrence = new(instantTicks, TimeSpan.Zero);
                if (occurrence > referenceUtc) return new(CronSearchOutcome.Found, occurrence);
                if (mapping.Count == 2)
                {
                    // The occurrence of the repeated hour is already behind the reference. The
                    // whole repeated period is behind it and is skipped at once: the search
                    // resumes at the local time that follows the repeated one, which is the
                    // end of the earlier of the two intervals. The end of the later interval
                    // is the next transition of the zone, which may be months away.
                    wall = ResumeAfter(mapping.EarlyInterval.IsoLocalEnd, cancellation);
                    continue;
                }
                wall = NextWallClock(wall.Value, inclusive: false, cancellation);
            }
            // The bound of the search was reached: the result is not a complete one.
            return wall is null ? CronSearchResult.None : new(CronSearchOutcome.SearchLimitExceeded, default);
        }

        /// <summary>
        /// The next matching wall clock at or after the given local time, or null when the
        /// expression matches no wall clock that the runtime can represent.
        /// </summary>
        private DateTime? NextWallClock(DateTime from, bool inclusive, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (from.Ticks > DateTime.MaxValue.Ticks) return null;
            try
            {
                // The library is given the wall clock as it is: it never sees a timezone, so
                // it never has an opinion about the daylight saving of the zone.
                return expression.GetNextOccurrence(from, inclusive);
            }
            catch (ArgumentOutOfRangeException)
            {
                // The library walked past the end of the representable range. That is a
                // refusal of the range and not a defect of the caller.
                return null;
            }
        }

        /// <summary>The next matching wall clock at or after the given local time.</summary>
        private DateTime? ResumeAfter(LocalDateTime resume, CancellationToken cancellation)
        {
            if (resume.Year < 1 || resume.Year > 9999) return null;
            DateTime wallClock = DateTime.SpecifyKind(resume.ToDateTimeUnspecified(), DateTimeKind.Utc);
            return NextWallClock(wallClock, inclusive: true, cancellation);
        }

        /// <summary>The offset of a zone, in ticks.</summary>
        private static long ToOffsetTicks(Offset offset) =>
            offset.Nanoseconds / 1_000_000_000L * TimeSpan.TicksPerSecond;
    }
}
