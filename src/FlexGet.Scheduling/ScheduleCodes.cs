namespace FlexGet.Scheduling
{
    /// <summary>
    /// The stable diagnostic codes of a schedule. A code names a condition; it never names a
    /// value, a host, an address or a credential.
    /// </summary>
    public static class ScheduleCodes
    {
        /// <summary>The definition does not name a task.</summary>
        public const string TaskMissing = "schedule-task-missing";
        /// <summary>The task name of the definition is not usable.</summary>
        public const string TaskInvalid = "schedule-task-invalid";
        /// <summary>The definition does not name an owner.</summary>
        public const string OwnerMissing = "schedule-owner-missing";
        /// <summary>The owner identity of the definition is not usable.</summary>
        public const string OwnerInvalid = "schedule-owner-invalid";
        /// <summary>The schedule identifier is not usable.</summary>
        public const string IdInvalid = "schedule-id-invalid";
        /// <summary>The revision of the definition is not usable.</summary>
        public const string RevisionInvalid = "schedule-revision-invalid";
        /// <summary>The definition has no trigger.</summary>
        public const string TriggerMissing = "schedule-trigger-missing";
        /// <summary>The trigger of the definition is of an unsupported kind.</summary>
        public const string TriggerUnsupported = "schedule-trigger-unsupported";
        /// <summary>The interval of the definition is shorter than the shortest allowed interval.</summary>
        public const string IntervalBelowMinimum = "schedule-interval-below-minimum";
        /// <summary>The interval of the definition is larger than the representable range.</summary>
        public const string IntervalOverflow = "schedule-interval-overflow";
        /// <summary>The UTC anchor of the definition is not usable.</summary>
        public const string AnchorInvalid = "schedule-anchor-invalid";
        /// <summary>The cron expression of the definition is not a five field cron expression.</summary>
        public const string CronExpressionInvalid = "schedule-cron-expression-invalid";
        /// <summary>The cron expression of the definition uses a syntax that is not supported.</summary>
        public const string CronSyntaxUnsupported = "schedule-cron-syntax-unsupported";
        /// <summary>The definition does not name a timezone.</summary>
        public const string TimeZoneMissing = "schedule-timezone-missing";
        /// <summary>The timezone of the definition is not an available IANA timezone.</summary>
        public const string TimeZoneInvalid = "schedule-timezone-invalid";
        /// <summary>The requested number of previewed occurrences is not usable.</summary>
        public const string PreviewCountInvalid = "schedule-preview-count-invalid";
        /// <summary>The schedule is disabled and therefore has no occurrence.</summary>
        public const string Disabled = "schedule-disabled";
        /// <summary>The occurrence of the schedule lies outside the representable range.</summary>
        public const string OccurrenceOverflow = "schedule-occurrence-overflow";
        /// <summary>
        /// The schedule has no occurrence after the reference instant. The condition is named
        /// apart from the condition of an exhausted search, so that a caller can tell an
        /// empty schedule from an unfinished one.
        /// </summary>
        public const string NoFurtherOccurrence = "schedule-no-further-occurrence";
        /// <summary>
        /// The search for the occurrence of the schedule reached its bound before it found an
        /// occurrence. The result would be incomplete, so it is refused instead of being
        /// reported as a complete calculation.
        /// </summary>
        public const string SearchLimitExceeded = "schedule-search-limit-exceeded";
    }
}
