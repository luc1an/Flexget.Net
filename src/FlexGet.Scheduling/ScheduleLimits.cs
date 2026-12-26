namespace FlexGet.Scheduling
{
    /// <summary>
    /// The bounds of a schedule definition and of its calculation.
    /// <para>
    /// Every bound is part of the contract of the scheduler: a definition that exceeds one of
    /// them is refused with a stable code instead of being silently truncated.
    /// </para>
    /// </summary>
    public static class ScheduleLimits
    {
        /// <summary>The shortest interval a schedule may use, in seconds.</summary>
        public const int MinimumIntervalSeconds = 60;

        /// <summary>
        /// The longest interval a schedule may use, in seconds. The bound is derived from the
        /// range that a <see cref="System.DateTimeOffset"/> can express: the whole span from
        /// the earliest to the latest representable instant, counted in whole seconds. An
        /// interval that is longer cannot have both of its ends inside the range, so no
        /// occurrence of it can ever be represented.
        /// </summary>
        public const long MaximumIntervalSeconds = 315_537_897_599;

        /// <summary>The longest task name a schedule may name.</summary>
        public const int MaximumTaskNameLength = 256;

        /// <summary>The longest owner identity a schedule may carry.</summary>
        public const int MaximumOwnerLength = 256;

        /// <summary>The longest schedule identifier a schedule may carry.</summary>
        public const int MaximumScheduleIdLength = 64;

        /// <summary>The longest cron expression a schedule may carry.</summary>
        public const int MaximumCronExpressionLength = 256;

        /// <summary>The longest IANA timezone identifier a schedule may carry.</summary>
        public const int MaximumTimeZoneIdLength = 64;

        /// <summary>The largest number of occurrences one preview may return.</summary>
        public const int MaximumPreviewCount = 100;

        /// <summary>
        /// The largest number of candidate local times one occurrence search may examine.
        /// <para>
        /// One candidate is one local time that the expression matches. The search skips a
        /// whole gap or a whole repeated period in a single candidate, so a schedule whose
        /// local time does not exist costs one candidate and not a day of them. A thousand
        /// candidates therefore cover every schedule that a real definition can express, and
        /// the bound still makes the search of an unsatisfiable schedule finite.
        /// </para>
        /// </summary>
        public const int MaximumCronSearchSteps = 1_000;
    }
}
