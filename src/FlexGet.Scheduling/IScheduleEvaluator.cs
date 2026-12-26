namespace FlexGet.Scheduling
{
    /// <summary>
    /// The calculation API of a schedule.
    /// <para>
    /// The evaluator is pure: it depends on nothing but its definition and the reference
    /// instant. It never touches a database, a file, a socket or the host configuration, and it
    /// never reads the host clock unless the caller asks for the current instant.
    /// </para>
    /// <para>
    /// Every method returns a structured result. A malformed definition is reported with a
    /// stable code and never throws, so a scheduler can never be stopped by a bad definition.
    /// </para>
    /// </summary>
    public interface IScheduleEvaluator
    {
        /// <summary>
        /// Validates a schedule definition. The result reports every condition that makes the
        /// definition unusable.
        /// </summary>
        ScheduleValidationResult Validate(ScheduleDefinition definition);

        /// <summary>
        /// The first occurrence of the schedule that is strictly after the reference instant.
        /// The result carries exactly one occurrence or the diagnostics of the reason.
        /// </summary>
        ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition, DateTimeOffset referenceUtc,
            CancellationToken cancellation = default);

        /// <summary>
        /// The first occurrence of the schedule that is strictly after the reference instant,
        /// measured against the current clock of the evaluator.
        /// </summary>
        ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition,
            CancellationToken cancellation = default);

        /// <summary>
        /// A bounded number of upcoming occurrences of the schedule, in ascending UTC order.
        /// The count is bounded by <see cref="ScheduleLimits.MaximumPreviewCount"/>.
        /// </summary>
        ScheduleCalculationResult GetUpcomingOccurrences(ScheduleDefinition definition, DateTimeOffset referenceUtc,
            int count, CancellationToken cancellation = default);
    }
}
