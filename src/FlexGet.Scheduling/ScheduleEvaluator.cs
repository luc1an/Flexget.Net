using Cronos;
using NodaTime;

namespace FlexGet.Scheduling
{
    /// <summary>
    /// The evaluator of a schedule.
    /// <para>
    /// The evaluator is pure and deterministic: the same definition and the same reference
    /// instant always produce the same occurrences, on every machine and in every process. It
    /// depends on no database, no file, no socket and no host configuration, and it never reads
    /// the host clock unless the caller asks for the current instant.
    /// </para>
    /// <para>
    /// A malformed definition never throws. Every refusal is a stable code, so a scheduler can
    /// report a broken schedule and keep running.
    /// </para>
    /// </summary>
    public sealed class ScheduleEvaluator : IScheduleEvaluator
    {
        /// <summary>The clock of the evaluator. The host clock is only read on request.</summary>
        private readonly TimeProvider clock;

        /// <summary>The bound of the candidate search of a cron trigger.</summary>
        private readonly int maximumCronSearchSteps;

        /// <summary>Creates an evaluator that reads the clock of the host on request.</summary>
        public ScheduleEvaluator(TimeProvider? timeProvider = null)
            : this(timeProvider, ScheduleLimits.MaximumCronSearchSteps)
        {
        }

        /// <summary>Creates an evaluator with an explicit bound of the candidate search.</summary>
        internal ScheduleEvaluator(TimeProvider? timeProvider, int maximumCronSearchSteps)
        {
            clock = timeProvider ?? TimeProvider.System;
            this.maximumCronSearchSteps = maximumCronSearchSteps;
        }

        /// <inheritdoc />
        public ScheduleValidationResult Validate(ScheduleDefinition definition)
        {
            var diagnostics = new List<ScheduleDiagnostic>();
            if (definition is null)
                return new(false, [new(ScheduleCodes.IdInvalid, "The schedule definition is missing.")]);

            if (!IsValidScheduleId(definition.Id))
                diagnostics.Add(new(ScheduleCodes.IdInvalid, "The identifier of the schedule is not usable."));
            if (string.IsNullOrWhiteSpace(definition.Task))
                diagnostics.Add(new(ScheduleCodes.TaskMissing, "The schedule does not name a task."));
            else if (definition.Task.Length > ScheduleLimits.MaximumTaskNameLength || HasControl(definition.Task))
                diagnostics.Add(new(ScheduleCodes.TaskInvalid, "The task name of the schedule is not usable."));
            if (string.IsNullOrWhiteSpace(definition.Owner))
                diagnostics.Add(new(ScheduleCodes.OwnerMissing, "The schedule does not name an owner."));
            else if (definition.Owner.Length > ScheduleLimits.MaximumOwnerLength || HasControl(definition.Owner))
                diagnostics.Add(new(ScheduleCodes.OwnerInvalid, "The owner identity of the schedule is not usable."));
            if (definition.Revision < 0)
                diagnostics.Add(new(ScheduleCodes.RevisionInvalid, "The revision of the schedule is not usable."));

            switch (definition.Trigger)
            {
                case null:
                    diagnostics.Add(new(ScheduleCodes.TriggerMissing, "The schedule does not carry a trigger."));
                    break;
                case IntervalTrigger interval:
                    ValidateInterval(interval, diagnostics);
                    break;
                case CronTrigger cron:
                    ValidateCron(cron, diagnostics);
                    break;
                default:
                    diagnostics.Add(new(ScheduleCodes.TriggerUnsupported,
                        "The trigger of the schedule is of an unsupported kind."));
                    break;
            }
            return new(diagnostics.Count == 0, diagnostics);
        }

        /// <inheritdoc />
        public ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition, DateTimeOffset referenceUtc,
            CancellationToken cancellation = default) =>
            Calculate(definition, referenceUtc, 1, cancellation);

        /// <inheritdoc />
        public ScheduleCalculationResult GetNextOccurrence(ScheduleDefinition definition,
            CancellationToken cancellation = default) =>
            Calculate(definition, clock.GetUtcNow(), 1, cancellation);

        /// <inheritdoc />
        public ScheduleCalculationResult GetUpcomingOccurrences(ScheduleDefinition definition, DateTimeOffset referenceUtc,
            int count, CancellationToken cancellation = default)
        {
            if (count < 1 || count > ScheduleLimits.MaximumPreviewCount)
                return ScheduleCalculationResult.Failed([new(ScheduleCodes.PreviewCountInvalid,
                    "The number of previewed occurrences is outside the allowed range.")]);
            return Calculate(definition, referenceUtc, count, cancellation);
        }

        /// <summary>Calculates the occurrences of a definition.</summary>
        private ScheduleCalculationResult Calculate(ScheduleDefinition definition, DateTimeOffset referenceUtc, int count,
            CancellationToken cancellation)
        {
            if (definition is null)
                return ScheduleCalculationResult.Failed([new(ScheduleCodes.IdInvalid,
                    "The schedule definition is missing.")]);
            ScheduleValidationResult validation = Validate(definition);
            if (!validation.IsValid) return ScheduleCalculationResult.Failed(validation.Diagnostics);
            if (!definition.Enabled)
                return ScheduleCalculationResult.Failed([new(ScheduleCodes.Disabled,
                    "The schedule is disabled and therefore has no occurrence.")]);

            switch (definition.Trigger)
            {
                case IntervalTrigger interval:
                    return IntervalOccurrences(interval, referenceUtc, count, cancellation);
                case CronTrigger cron:
                    return CronOccurrences(cron, referenceUtc, count, cancellation);
                default:
                    return ScheduleCalculationResult.Failed([new(ScheduleCodes.TriggerUnsupported,
                        "The trigger of the schedule is of an unsupported kind.")]);
            }
        }

        /// <summary>The occurrences of an interval trigger.</summary>
        private static ScheduleCalculationResult IntervalOccurrences(IntervalTrigger trigger, DateTimeOffset referenceUtc,
            int count, CancellationToken cancellation)
        {
            var occurrences = new List<DateTimeOffset>(count);
            DateTimeOffset current = referenceUtc;
            for (int index = 0; index < count; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                DateTimeOffset? next = IntervalScheduleCalculator.Next(trigger, current);
                if (next is null)
                    // The representable range ended the search. The occurrences that were
                    // found are kept, exactly as the cron trigger keeps them: a preview that
                    // stops at the end of the range is shorter, not wrong.
                    return CompletedPreview(occurrences, ScheduleCodes.OccurrenceOverflow,
                        "The occurrence of the schedule lies outside the representable range.");
                occurrences.Add(next.Value);
                current = next.Value;
            }
            return new(true, occurrences, []);
        }

        /// <summary>The occurrences of a cron trigger.</summary>
        private ScheduleCalculationResult CronOccurrences(CronTrigger trigger, DateTimeOffset referenceUtc, int count,
            CancellationToken cancellation)
        {
            CronExpression expression;
            try { expression = CronExpression.Parse(trigger.Expression, CronFormat.Standard); }
            catch (CronFormatException)
            {
                return ScheduleCalculationResult.Failed([new(ScheduleCodes.CronExpressionInvalid,
                    "The cron expression of the schedule is not a usable cron expression.")]);
            }
            DateTimeZone? zone = TimeZoneResolver.Resolve(trigger.TimeZoneId);
            if (zone is null)
                return ScheduleCalculationResult.Failed([new(ScheduleCodes.TimeZoneInvalid,
                    "The timezone of the schedule is not an available IANA timezone.")]);

            var calculator = new CronScheduleCalculator(expression, zone, maximumCronSearchSteps);
            var occurrences = new List<DateTimeOffset>(count);
            DateTimeOffset current = referenceUtc;
            for (int index = 0; index < count; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                CronSearchResult search = calculator.Next(current, cancellation);
                switch (search.Outcome)
                {
                    case CronSearchOutcome.Found:
                        occurrences.Add(search.Occurrence);
                        current = search.Occurrence;
                        continue;
                    case CronSearchOutcome.NoFurtherOccurrence:
                        // The calendar of the expression is exhausted: it matches no local
                        // time that the runtime can reach after the reference. The
                        // occurrences that were found are kept, because a preview may be
                        // shorter than the number that was asked for. A preview that found
                        // nothing has no answer either, and says so.
                        return CompletedPreview(occurrences, ScheduleCodes.NoFurtherOccurrence,
                            "The schedule has no occurrence after the reference instant.");
                    case CronSearchOutcome.SearchLimitExceeded:
                        // The search did not finish. The result would be incomplete, so it is
                        // refused instead of being reported as a complete preview. A search
                        // that stopped at its bound never yields a partial success.
                        return ScheduleCalculationResult.Failed([new(ScheduleCodes.SearchLimitExceeded,
                            "The search for the occurrence of the schedule reached its bound.")]);
                    default:
                        // The occurrence lies outside the representable range. The
                        // occurrences that were found are kept, exactly as the exhausted
                        // calendar keeps them: a preview that stops at the end of the
                        // range is shorter, not wrong.
                        return CompletedPreview(occurrences, ScheduleCodes.OccurrenceOverflow,
                            "The occurrence of the schedule lies outside the representable range.");
                }
            }
            return new(true, occurrences, []);
        }

        /// <summary>
        /// Completes a preview whose search was ended by a condition of the range or of the
        /// calendar.
        /// <para>
        /// A preview may be shorter than the number of occurrences that was asked for: the
        /// occurrences that were found are valid and are kept. A search that found nothing has
        /// no answer to give, and it is refused with the diagnostic of the condition that
        /// ended it.
        /// </para>
        /// </summary>
        private static ScheduleCalculationResult CompletedPreview(List<DateTimeOffset> occurrences, string code,
            string message)
        {
            if (occurrences.Count == 0)
                return ScheduleCalculationResult.Failed([new(code, message)]);
            return new(true, occurrences, []);
        }

        /// <summary>Validates the trigger of an interval schedule.</summary>
        private static void ValidateInterval(IntervalTrigger trigger, List<ScheduleDiagnostic> diagnostics)
        {
            if (trigger.IntervalSeconds < ScheduleLimits.MinimumIntervalSeconds)
                diagnostics.Add(new(ScheduleCodes.IntervalBelowMinimum,
                    "The interval of the schedule is shorter than the shortest allowed interval."));
            else if (trigger.IntervalSeconds > ScheduleLimits.MaximumIntervalSeconds)
                diagnostics.Add(new(ScheduleCodes.IntervalOverflow,
                    "The interval of the schedule is longer than the largest interval that the representable range allows."));
            // The anchor is a UTC instant. An anchor that is expressed with another offset is
            // refused, so that the stored definition of a schedule is unambiguous.
            if (trigger.AnchorUtc.Offset != TimeSpan.Zero)
                diagnostics.Add(new(ScheduleCodes.AnchorInvalid, "The anchor of the schedule is not a UTC instant."));
            else if (!HasForwardRoom(trigger.AnchorUtc, trigger.IntervalSeconds))
                diagnostics.Add(new(ScheduleCodes.AnchorInvalid,
                    "The anchor of the schedule leaves no room for an occurrence."));
        }

        /// <summary>Validates the trigger of a cron schedule.</summary>
        private static void ValidateCron(CronTrigger trigger, List<ScheduleDiagnostic> diagnostics)
        {
            CronSyntax syntax = CronSyntaxValidator.Validate(trigger.Expression);
            if (syntax == CronSyntax.Invalid)
                diagnostics.Add(new(ScheduleCodes.CronExpressionInvalid,
                    "The cron expression of the schedule is not a five field cron expression."));
            else if (syntax == CronSyntax.Unsupported)
                diagnostics.Add(new(ScheduleCodes.CronSyntaxUnsupported,
                    "The cron expression of the schedule uses a syntax that is not supported."));
            else
            {
                try { CronExpression.Parse(trigger.Expression, CronFormat.Standard); }
                catch (CronFormatException)
                {
                    diagnostics.Add(new(ScheduleCodes.CronExpressionInvalid,
                        "The cron expression of the schedule is not a usable cron expression."));
                }
            }
            if (string.IsNullOrWhiteSpace(trigger.TimeZoneId))
                diagnostics.Add(new(ScheduleCodes.TimeZoneMissing, "The schedule does not name a timezone."));
            else if (!TimeZoneResolver.IsAvailable(trigger.TimeZoneId))
                diagnostics.Add(new(ScheduleCodes.TimeZoneInvalid,
                    "The timezone of the schedule is not an available IANA timezone."));
        }

        /// <summary>
        /// True when the identifier is usable: it is not empty, it is bounded, it starts with an
        /// alphanumeric character and it carries no character that could not be stored safely.
        /// </summary>
        private static bool IsValidScheduleId(string? id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > ScheduleLimits.MaximumScheduleIdLength) return false;
            if (!char.IsAsciiLetterOrDigit(id[0])) return false;
            return id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');
        }

        /// <summary>True when the value carries a control character.</summary>
        private static bool HasControl(string value) => value.Any(char.IsControl);

        /// <summary>
        /// True when the anchor leaves room for at least one forward occurrence. Only the
        /// forward direction matters: an anchor at the very beginning of the representable
        /// range is a usable anchor, and a reference before the anchor yields the anchor
        /// itself.
        /// </summary>
        private static bool HasForwardRoom(DateTimeOffset anchor, long intervalSeconds)
        {
            long intervalTicks = intervalSeconds * TimeSpan.TicksPerSecond;
            return anchor.UtcTicks <= DateTime.MaxValue.Ticks - intervalTicks;
        }
    }
}
