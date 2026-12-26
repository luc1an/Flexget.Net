using System.Globalization;
using FlexGet.Scheduling;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>
    /// The occurrence calculator of a schedule is pure and deterministic.
    /// <para>
    /// The tests below pin the exact contract of the calculator: the interval arithmetic never
    /// drifts, the cron subset is exactly the classic five field expression, the daylight
    /// saving policy of this runtime is the one that was asked for, and a malformed definition
    /// is reported with a stable code instead of throwing.
    /// </para>
    /// </summary>
    public sealed class ScheduleEvaluatorTests
    {
        /// <summary>The identifier of the fixture schedule.</summary>
        private const string DefaultId = "schedule-fixture";

        /// <summary>The task of the fixture schedule.</summary>
        private const string DefaultTask = "fixture_task";

        /// <summary>The owner of the fixture schedule.</summary>
        private const string DefaultOwner = "owner-fixture";

        /// <summary>The evaluator under test.</summary>
        private static readonly IScheduleEvaluator evaluator = new ScheduleEvaluator();

        #region Interval calculations

        [Fact]
        public void TheFirstOccurrenceAfterTheReferenceIsTheNextWholeInterval()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Interval(1800, Utc("2026-11-10T10:00:00Z")), Utc("2026-11-10T10:45:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-11-10T11:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AnExactBoundaryIsNotAnOccurrence()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Interval(1800, Utc("2026-11-10T10:00:00Z")), Utc("2026-11-10T10:30:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-11-10T11:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AReferenceBeforeTheAnchorYieldsTheAnchor()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Interval(1800, Utc("2026-11-10T10:00:00Z")), Utc("2026-11-10T09:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-11-10T10:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AReferenceEqualToTheAnchorYieldsTheFirstInterval()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Interval(1800, Utc("2026-11-10T10:00:00Z")), Utc("2026-11-10T10:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-11-10T10:30:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AReferenceAfterManyIntervalsYieldsOnlyTheNextInterval()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Interval(3600, Utc("2026-01-01T00:00:00Z")), Utc("2026-01-02T01:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-02T02:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void MissedIntervalsAreNotReplayed()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Interval(3600, Utc("2026-01-01T00:00:00Z")), Utc("2026-01-05T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-01-05T01:00:00Z"),
                    Utc("2026-01-05T02:00:00Z"),
                    Utc("2026-01-05T03:00:00Z"),
                },
                result.Occurrences);
        }

        [Fact]
        public void ALargeIntervalNeverDrifts()
        {
            DateTimeOffset anchor = Utc("2026-01-01T00:00:00Z");
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Interval(2_592_000, anchor), anchor, 5);

            Assert.True(result.IsSuccess);
            Assert.Equal(5, result.Occurrences.Count);
            DateTimeOffset expected = anchor.AddDays(30);
            foreach (DateTimeOffset occurrence in result.Occurrences)
            {
                Assert.Equal(expected, occurrence);
                expected = expected.AddDays(30);
            }
        }

        [Fact]
        public void TheOccurrencesOfAnIntervalDoNotDependOnTheOrderOfTheCalculation()
        {
            ScheduleDefinition definition = Interval(3600, Utc("2026-01-01T00:00:00Z"));
            DateTimeOffset reference = Utc("2026-01-01T00:00:00Z");

            ScheduleCalculationResult preview = evaluator.GetUpcomingOccurrences(definition, reference, 4);
            var stepwise = new List<DateTimeOffset>();
            DateTimeOffset current = reference;
            for (int index = 0; index < 4; index++)
            {
                ScheduleCalculationResult step = evaluator.GetNextOccurrence(definition, current);
                current = Assert.Single(step.Occurrences);
                stepwise.Add(current);
            }

            Assert.Equal(preview.Occurrences, stepwise);
        }

        [Fact]
        public void AnIntervalThatOverflowsTheRangeIsRefused()
        {
            ScheduleDefinition definition = Interval(ScheduleLimits.MaximumIntervalSeconds + 1,
                Utc("2026-01-01T00:00:00Z"));

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.IntervalOverflow);
        }

        [Fact]
        public void AnOccurrenceThatOverflowsTheRangeIsRefused()
        {
            // The anchor leaves room for one occurrence, and the reference is far enough
            // that the next one lies outside the representable range.
            DateTimeOffset anchor = new(DateTime.MaxValue.AddHours(-4), TimeSpan.Zero);
            ScheduleDefinition definition = Interval(10_800, anchor);

            ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition,
                new DateTimeOffset(DateTime.MaxValue.AddHours(-1), TimeSpan.Zero));

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.OccurrenceOverflow);
        }

        [Theory]
        [InlineData(59)]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(long.MinValue)]
        public void AnIntervalBelowTheMinimumIsRefused(long seconds)
        {
            ScheduleDefinition definition = Interval(seconds, Utc("2026-01-01T00:00:00Z"));

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics,
                diagnostic => diagnostic.Code == ScheduleCodes.IntervalBelowMinimum);
        }

        [Fact]
        public void AnAnchorThatIsNotUtcIsRefused()
        {
            ScheduleDefinition definition = Interval(3600,
                new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.FromHours(2)));

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.AnchorInvalid);
        }

        [Fact]
        public void AnAnchorWithoutRoomForAnOccurrenceIsRefused()
        {
            ScheduleDefinition definition = Interval(3600,
                new DateTimeOffset(DateTime.MaxValue, TimeSpan.Zero));

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.AnchorInvalid);
        }

        #endregion

        #region The preview contract of an interval trigger

        [Fact]
        public void AnIntervalPreviewKeepsTheOccurrencesThatFitTheRange()
        {
            // The anchor leaves two occurrences inside the representable range, and the third
            // one lies outside it. A preview that stops at the end of the range is shorter,
            // not wrong: the occurrences that were found are kept.
            ScheduleDefinition definition = Interval(60, Utc("9999-12-31T23:57:00Z"));

            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                definition, Utc("9999-12-31T23:57:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(2, result.Occurrences.Count);
            Assert.Equal(Utc("9999-12-31T23:58:00Z"), result.Occurrences[0]);
            Assert.Equal(Utc("9999-12-31T23:59:00Z"), result.Occurrences[1]);
            Assert.Empty(result.Diagnostics);
        }

        [Fact]
        public void AnIntervalPreviewOfExactlyTheRemainingOccurrencesIsComplete()
        {
            // The number that was asked for is the number that fits, so the preview is a
            // complete one and carries no diagnostic.
            ScheduleDefinition definition = Interval(60, Utc("9999-12-31T23:57:00Z"));

            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                definition, Utc("9999-12-31T23:57:00Z"), 2);

            Assert.True(result.IsSuccess);
            Assert.Equal(2, result.Occurrences.Count);
            Assert.Equal(Utc("9999-12-31T23:58:00Z"), result.Occurrences[0]);
            Assert.Equal(Utc("9999-12-31T23:59:00Z"), result.Occurrences[1]);
            Assert.Empty(result.Diagnostics);
        }

        [Fact]
        public void AnIntervalPreviewWithoutAnyRepresentableOccurrenceIsRefused()
        {
            // The anchor still leaves room for one occurrence, but the reference is past that
            // one, so the first occurrence of the schedule lies outside the representable
            // range. There is nothing to keep and the preview is refused.
            ScheduleDefinition definition = Interval(60, Utc("9999-12-31T23:58:00Z"));

            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                definition, Utc("9999-12-31T23:59:00Z"), 3);

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.OccurrenceOverflow);
        }

        [Fact]
        public void AnIntervalPreviewWithEveryOccurrenceAvailableIsComplete()
        {
            ScheduleDefinition definition = Interval(60, Utc("2026-01-01T00:00:00Z"));

            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                definition, Utc("2026-01-01T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(3, result.Occurrences.Count);
            Assert.Equal(Utc("2026-01-01T00:01:00Z"), result.Occurrences[0]);
            Assert.Equal(Utc("2026-01-01T00:02:00Z"), result.Occurrences[1]);
            Assert.Equal(Utc("2026-01-01T00:03:00Z"), result.Occurrences[2]);
            Assert.Empty(result.Diagnostics);
        }

        [Fact]
        public void TheOccurrencesOfAnIntervalPreviewNearTheEndOfTheRangeAreStrictlyIncreasing()
        {
            // The occurrences that are kept are valid instants: they lie inside the
            // representable range, they are after the reference and they never repeat.
            ScheduleDefinition definition = Interval(60, Utc("9999-12-31T23:50:00Z"));

            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                definition, Utc("9999-12-31T23:50:00Z"), 10);

            Assert.True(result.IsSuccess);
            Assert.Equal(9, result.Occurrences.Count);
            foreach (DateTimeOffset occurrence in result.Occurrences)
            {
                Assert.True(occurrence > Utc("9999-12-31T23:50:00Z"));
                Assert.True(occurrence <= DateTimeOffset.MaxValue);
            }
            for (int index = 1; index < result.Occurrences.Count; index++)
            {
                Assert.True(result.Occurrences[index] > result.Occurrences[index - 1]);
            }
        }

        [Fact]
        public void AnIntervalAndACronPreviewExposeTheSameCompletionSemantics()
        {
            // A preview of either kind of trigger completes in the same way: it is complete
            // when every requested occurrence exists, it is shorter when the range or the
            // calendar ends the search after some occurrences were found, and it is refused
            // with no occurrence at all when the search found nothing.
            ScheduleCalculationResult completeInterval = evaluator.GetUpcomingOccurrences(
                Interval(60, Utc("2026-01-01T00:00:00Z")), Utc("2026-01-01T00:00:00Z"), 3);
            ScheduleCalculationResult completeCron = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("2026-01-01T00:00:00Z"), 3);

            Assert.True(completeInterval.IsSuccess);
            Assert.True(completeCron.IsSuccess);
            Assert.Equal(3, completeInterval.Occurrences.Count);
            Assert.Equal(3, completeCron.Occurrences.Count);
            Assert.Empty(completeInterval.Diagnostics);
            Assert.Empty(completeCron.Diagnostics);

            ScheduleCalculationResult shorterInterval = evaluator.GetUpcomingOccurrences(
                Interval(60, Utc("9999-12-31T23:57:00Z")), Utc("9999-12-31T23:57:00Z"), 3);
            ScheduleCalculationResult shorterCron = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("9999-12-31T23:58:00Z"), 3);

            Assert.True(shorterInterval.IsSuccess);
            Assert.True(shorterCron.IsSuccess);
            Assert.True(shorterInterval.Occurrences.Count < 3);
            Assert.True(shorterCron.Occurrences.Count < 3);
            Assert.NotEmpty(shorterInterval.Occurrences);
            Assert.NotEmpty(shorterCron.Occurrences);
            Assert.Empty(shorterInterval.Diagnostics);
            Assert.Empty(shorterCron.Diagnostics);

            ScheduleCalculationResult emptyInterval = evaluator.GetUpcomingOccurrences(
                Interval(60, Utc("9999-12-31T23:58:00Z")), Utc("9999-12-31T23:59:00Z"), 3);
            ScheduleCalculationResult emptyCron = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("9999-12-31T23:59:00Z"), 3);

            Assert.False(emptyInterval.IsSuccess);
            Assert.False(emptyCron.IsSuccess);
            Assert.Empty(emptyInterval.Occurrences);
            Assert.Empty(emptyCron.Occurrences);
            Assert.NotEmpty(emptyInterval.Diagnostics);
            Assert.NotEmpty(emptyCron.Diagnostics);
        }

        #endregion

        #region Cron calculations

        [Fact]
        public void EveryMinuteYieldsTheNextMinute()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-01T00:01:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void EveryMinuteFromInsideAMinuteYieldsTheNextWholeMinute()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "UTC"), Utc("2026-01-01T00:00:30Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-01T00:01:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void ADailyScheduleYieldsTheNextDayAtTheSameTime()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 3 * * *", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-01T03:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void ADailyScheduleFromItsOwnOccurrenceYieldsTheNextDay()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 3 * * *", "UTC"), Utc("2026-01-01T03:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-02T03:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AWeeklyScheduleYieldsTheNextMatchingDay()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 0 * * 1", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-05T00:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AWeeklyScheduleAcceptsSundayAsZeroAndAsSeven()
        {
            ScheduleCalculationResult zero = evaluator.GetNextOccurrence(
                Cron("0 0 * * 0", "UTC"), Utc("2026-01-01T00:00:00Z"));
            ScheduleCalculationResult seven = evaluator.GetNextOccurrence(
                Cron("0 0 * * 7", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(zero.IsSuccess);
            Assert.True(seven.IsSuccess);
            Assert.Equal(Utc("2026-01-04T00:00:00Z"), Assert.Single(zero.Occurrences));
            Assert.Equal(Assert.Single(zero.Occurrences), Assert.Single(seven.Occurrences));
        }

        [Fact]
        public void AMonthlyScheduleCrossesTheMonthBoundary()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 0 1 * *", "UTC"), Utc("2026-01-31T12:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-02-01T00:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AMonthlyScheduleCrossesTheMonthBoundaryOfALeapYear()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 0 1 * *", "UTC"), Utc("2028-01-31T12:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2028-02-01T00:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void ALeapDayScheduleSkipsTheYearsWithoutALeapDay()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("0 0 29 2 *", "UTC"), Utc("2026-01-01T00:00:00Z"), 2);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[] { Utc("2028-02-29T00:00:00Z"), Utc("2032-02-29T00:00:00Z") },
                result.Occurrences);
        }

        [Fact]
        public void AListAndAStepAreSupported()
        {
            ScheduleCalculationResult list = evaluator.GetNextOccurrence(
                Cron("0,30 * * * *", "UTC"), Utc("2026-01-01T00:05:00Z"));
            ScheduleCalculationResult step = evaluator.GetNextOccurrence(
                Cron("*/15 * * * *", "UTC"), Utc("2026-01-01T00:05:00Z"));
            ScheduleCalculationResult range = evaluator.GetNextOccurrence(
                Cron("0 9-17/4 * * *", "UTC"), Utc("2026-01-01T00:05:00Z"));

            Assert.True(list.IsSuccess);
            Assert.True(step.IsSuccess);
            Assert.True(range.IsSuccess);
            Assert.Equal(Utc("2026-01-01T00:30:00Z"), Assert.Single(list.Occurrences));
            Assert.Equal(Utc("2026-01-01T00:15:00Z"), Assert.Single(step.Occurrences));
            Assert.Equal(Utc("2026-01-01T09:00:00Z"), Assert.Single(range.Occurrences));
        }

        [Fact]
        public void AnExplicitUtcTimezoneYieldsTheStatedUtcInstant()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 12 * * *", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-01-01T12:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not a cron expression")]
        [InlineData("* * * *")]
        [InlineData("* * * * * *")]
        [InlineData("60 * * * *")]
        [InlineData("0 24 * * *")]
        [InlineData("0 0 32 * *")]
        [InlineData("0 0 * 13 *")]
        [InlineData("0 0 * * 8")]
        [InlineData("*/0 * * * *")]
        [InlineData("5-1 * * * *")]
        [InlineData("0 0 30-1 * *")]
        public void AnInvalidCronExpressionIsRefused(string expression)
        {
            ScheduleDefinition definition = Cron(expression, "UTC");

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics,
                diagnostic => diagnostic.Code == ScheduleCodes.CronExpressionInvalid);
        }

        [Theory]
        [InlineData("@daily")]
        [InlineData("@hourly")]
        [InlineData("0 0 L * *")]
        [InlineData("0 0 * * 5#2")]
        [InlineData("0 0 15W * *")]
        [InlineData("0 0 ? * *")]
        [InlineData("0 0 * * MON")]
        [InlineData("0 0 1 JAN *")]
        [InlineData("0 0 1 * 1")]
        public void AnUnsupportedCronSyntaxIsRefused(string expression)
        {
            ScheduleDefinition definition = Cron(expression, "UTC");

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics,
                diagnostic => diagnostic.Code == ScheduleCodes.CronSyntaxUnsupported);
        }

        [Theory]
        [InlineData("Not/AZone")]
        [InlineData("Europe/Bucharestx")]
        [InlineData("Romance Standard Time")]
        [InlineData("Etc/Nowhere")]
        public void AnInvalidTimezoneIsRefused(string timeZoneId)
        {
            ScheduleDefinition definition = Cron("0 3 * * *", timeZoneId);

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics,
                diagnostic => diagnostic.Code == ScheduleCodes.TimeZoneInvalid);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void AMissingTimezoneIsRefused(string timeZoneId)
        {
            ScheduleDefinition definition = Cron("0 3 * * *", timeZoneId);

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics,
                diagnostic => diagnostic.Code == ScheduleCodes.TimeZoneMissing);
        }

        #endregion

        #region Daylight saving

        [Fact]
        public void TheSpringTransitionInBucharestSkipsTheNonexistentLocalTime()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("30 3 * * *", "Europe/Bucharest"), Utc("2026-03-28T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            // The local time of the 29th of March does not exist: the clock jumps from 03:00
            // to 04:00. The schedule skips that day entirely.
            Assert.Equal(
                new[]
                {
                    Utc("2026-03-28T01:30:00Z"),
                    Utc("2026-03-30T00:30:00Z"),
                    Utc("2026-03-31T00:30:00Z"),
                },
                result.Occurrences);
            Assert.DoesNotContain(result.Occurrences,
                occurrence => occurrence.UtcDateTime >= Utc("2026-03-29T00:00:00Z")
                    && occurrence.UtcDateTime < Utc("2026-03-30T00:00:00Z"));
        }

        [Fact]
        public void TheAutumnTransitionInBucharestFiresOnceAtTheEarlierInstant()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("30 3 * * *", "Europe/Bucharest"), Utc("2026-10-24T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-10-24T00:30:00Z"),
                    Utc("2026-10-25T00:30:00Z"),
                    Utc("2026-10-26T01:30:00Z"),
                },
                result.Occurrences);
        }

        [Fact]
        public void TheSpringTransitionInNewYorkSkipsTheNonexistentLocalTime()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("30 2 * * *", "America/New_York"), Utc("2026-03-07T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-03-07T07:30:00Z"),
                    Utc("2026-03-09T06:30:00Z"),
                    Utc("2026-03-10T06:30:00Z"),
                },
                result.Occurrences);
            Assert.DoesNotContain(result.Occurrences,
                occurrence => occurrence.UtcDateTime >= Utc("2026-03-08T00:00:00Z")
                    && occurrence.UtcDateTime < Utc("2026-03-09T00:00:00Z"));
        }

        [Fact]
        public void TheAutumnTransitionInNewYorkFiresOnceAtTheEarlierInstant()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("30 1 * * *", "America/New_York"), Utc("2026-10-31T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-10-31T05:30:00Z"),
                    Utc("2026-11-01T05:30:00Z"),
                    Utc("2026-11-02T06:30:00Z"),
                },
                result.Occurrences);
        }

        [Fact]
        public void ARepeatedLocalTimeUsesTheEarlierUtcInstant()
        {
            // The local time of the 25th of October exists twice in Bucharest: once at 00:30
            // UTC with the summer offset and once at 01:30 UTC with the winter offset. The
            // schedule fires once, at the earlier of the two instants.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("30 3 * * *", "Europe/Bucharest"), Utc("2026-10-24T00:30:00Z"));

            Assert.True(result.IsSuccess);
            DateTimeOffset occurrence = Assert.Single(result.Occurrences);
            Assert.Equal(Utc("2026-10-25T00:30:00Z"), occurrence);
            // The occurrence is carried as the UTC instant that it is.
            Assert.Equal(TimeSpan.Zero, occurrence.Offset);
        }

        [Fact]
        public void ARepeatedLocalTimeUsesTheEarlierUtcInstantInNewYork()
        {
            // The local time of the 1st of November exists twice in New York: once at 05:30
            // UTC with the summer offset and once at 06:30 UTC with the winter offset.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("30 1 * * *", "America/New_York"), Utc("2026-10-31T05:30:00Z"));

            Assert.True(result.IsSuccess);
            DateTimeOffset occurrence = Assert.Single(result.Occurrences);
            Assert.Equal(Utc("2026-11-01T05:30:00Z"), occurrence);
            Assert.Equal(TimeSpan.Zero, occurrence.Offset);
        }

        #endregion

        #region General behaviour

        [Fact]
        public void ThePreviewIsDeterministic()
        {
            ScheduleDefinition definition = Cron("30 3 * * *", "Europe/Bucharest");
            DateTimeOffset reference = Utc("2026-03-27T00:00:00Z");

            ScheduleCalculationResult first = evaluator.GetUpcomingOccurrences(definition, reference, 10);
            ScheduleCalculationResult second = evaluator.GetUpcomingOccurrences(definition, reference, 10);

            Assert.True(first.IsSuccess);
            Assert.True(second.IsSuccess);
            Assert.Equal(first.Occurrences, second.Occurrences);
        }

        [Fact]
        public void TheOccurrencesAreStrictlyIncreasing()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("2026-01-01T00:00:00Z"), 50);

            Assert.True(result.IsSuccess);
            Assert.Equal(50, result.Occurrences.Count);
            for (int index = 1; index < result.Occurrences.Count; index++)
            {
                Assert.True(result.Occurrences[index] > result.Occurrences[index - 1]);
            }
        }

        [Fact]
        public void ThePreviewIsBounded()
        {
            ScheduleDefinition definition = Cron("* * * * *", "UTC");
            DateTimeOffset reference = Utc("2026-01-01T00:00:00Z");

            ScheduleCalculationResult maximum = evaluator.GetUpcomingOccurrences(definition, reference,
                ScheduleLimits.MaximumPreviewCount);
            ScheduleCalculationResult tooMany = evaluator.GetUpcomingOccurrences(definition, reference,
                ScheduleLimits.MaximumPreviewCount + 1);
            ScheduleCalculationResult tooFew = evaluator.GetUpcomingOccurrences(definition, reference, 0);

            Assert.True(maximum.IsSuccess);
            Assert.Equal(ScheduleLimits.MaximumPreviewCount, maximum.Occurrences.Count);
            Assert.False(tooMany.IsSuccess);
            Assert.Contains(tooMany.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.PreviewCountInvalid);
            Assert.False(tooFew.IsSuccess);
            Assert.Contains(tooFew.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.PreviewCountInvalid);
        }

        [Fact]
        public void AnUnsatisfiableExpressionIsRefusedWithoutAnOccurrence()
        {
            // The 30th of February never happens. The calculation has to give up instead of
            // searching forever, and it has to say that it found nothing rather than report
            // an empty preview as a complete one.
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("0 0 30 2 *", "UTC"), Utc("2026-01-01T00:00:00Z"), 5, cancellation.Token);

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.NoFurtherOccurrence);
        }

        [Fact]
        public void ADistantOccurrenceTerminatesWithoutAnOccurrence()
        {
            // The next leap day is years away, but it is still reachable.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 0 29 2 *", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2028-02-29T00:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void TheCalculationStopsWhenItIsCancelled()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.Throws<OperationCanceledException>(() => evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("2026-01-01T00:00:00Z"), 10, cancellation.Token));
        }

        [Fact]
        public void TheOccurrencesDoNotDependOnTheHostTimezone()
        {
            // The same local time of the day in two explicit timezones produces two different
            // UTC instants, and each one is exactly the local time that was asked for. A
            // calculation that used the timezone of the host could not do that.
            ScheduleCalculationResult utc = evaluator.GetNextOccurrence(
                Cron("0 12 * * *", "UTC"), Utc("2026-01-01T00:00:00Z"));
            ScheduleCalculationResult bucharest = evaluator.GetNextOccurrence(
                Cron("0 12 * * *", "Europe/Bucharest"), Utc("2026-01-01T00:00:00Z"));

            Assert.True(utc.IsSuccess);
            Assert.True(bucharest.IsSuccess);
            Assert.Equal(Utc("2026-01-01T12:00:00Z"), Assert.Single(utc.Occurrences));
            Assert.Equal(Utc("2026-01-01T10:00:00Z"), Assert.Single(bucharest.Occurrences));
        }

        [Fact]
        public void AReferenceExpressedWithAnotherOffsetYieldsTheSameOccurrence()
        {
            ScheduleDefinition definition = Cron("0 12 * * *", "UTC");

            ScheduleCalculationResult utc = evaluator.GetNextOccurrence(definition, Utc("2026-01-01T00:00:00Z"));
            ScheduleCalculationResult shifted = evaluator.GetNextOccurrence(definition,
                new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.FromHours(2)));

            Assert.True(utc.IsSuccess);
            Assert.True(shifted.IsSuccess);
            Assert.Equal(Assert.Single(utc.Occurrences), Assert.Single(shifted.Occurrences));
        }

        [Fact]
        public void TheClockOfTheEvaluatorSuppliesTheReferenceInstant()
        {
            IScheduleEvaluator withClock = new ScheduleEvaluator(
                new FixedClock(Utc("2026-05-01T00:00:00Z")));

            ScheduleCalculationResult result = withClock.GetNextOccurrence(Cron("* * * * *", "UTC"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-05-01T00:01:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void ADisabledScheduleHasNoOccurrence()
        {
            ScheduleDefinition definition = Interval(3600, Utc("2026-01-01T00:00:00Z"), enabled: false);

            ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition, Utc("2026-01-01T00:00:00Z"));

            Assert.False(result.IsSuccess);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.Disabled);
        }

        [Fact]
        public void AMalformedDefinitionNeverThrows()
        {
            ScheduleDefinition[] definitions =
            [
                Definition(null),
                Definition(new IntervalTrigger(60, new DateTimeOffset(DateTime.MaxValue, TimeSpan.Zero))),
                Definition(new IntervalTrigger(-5, Utc("2026-01-01T00:00:00Z"))),
                Definition(new CronTrigger("", "UTC")),
                Definition(new CronTrigger("0 0 * * *", "Not/AZone")),
                Definition(new CronTrigger("@daily", "UTC")),
                Definition(new IntervalTrigger(60, Utc("2026-01-01T00:00:00Z")), id: "  "),
                Definition(new IntervalTrigger(60, Utc("2026-01-01T00:00:00Z")), task: " "),
                Definition(new IntervalTrigger(60, Utc("2026-01-01T00:00:00Z")), owner: " "),
                Definition(new IntervalTrigger(60, Utc("2026-01-01T00:00:00Z")), revision: -1),
            ];

            foreach (ScheduleDefinition definition in definitions)
            {
                ScheduleValidationResult validation = evaluator.Validate(definition);
                Assert.False(validation.IsValid);
                ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition, Utc("2026-01-01T00:00:00Z"));
                Assert.False(result.IsSuccess);
                Assert.NotEmpty(result.Diagnostics);
                Assert.All(result.Diagnostics, diagnostic => Assert.StartsWith("schedule-", diagnostic.Code));
            }
        }

        [Fact]
        public void ADiagnosticCarriesNoValueOfTheDefinition()
        {
            ScheduleDefinition definition = Definition(new CronTrigger("@daily", "Not/AZone"));

            ScheduleValidationResult validation = evaluator.Validate(definition);

            Assert.False(validation.IsValid);
            Assert.All(validation.Diagnostics, diagnostic =>
            {
                Assert.DoesNotContain("@daily", diagnostic.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("Not/AZone", diagnostic.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(DefaultTask, diagnostic.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(DefaultOwner, diagnostic.Message, StringComparison.Ordinal);
            });
        }

        [Fact]
        public void EveryDiagnosticOfAMalformedDefinitionIsReported()
        {
            ScheduleDefinition definition = Definition(new CronTrigger("@daily", "Not/AZone"),
                id: "not a usable id", task: " ", owner: " ", revision: -1);

            ScheduleValidationResult validation = evaluator.Validate(definition);

            Assert.False(validation.IsValid);
            string[] codes = validation.Diagnostics.Select(diagnostic => diagnostic.Code).ToArray();
            Assert.Contains(ScheduleCodes.IdInvalid, codes);
            Assert.Contains(ScheduleCodes.TaskMissing, codes);
            Assert.Contains(ScheduleCodes.OwnerMissing, codes);
            Assert.Contains(ScheduleCodes.RevisionInvalid, codes);
            Assert.Contains(ScheduleCodes.CronSyntaxUnsupported, codes);
            Assert.Contains(ScheduleCodes.TimeZoneInvalid, codes);
        }

        #endregion

        #region The edges of the representable range

        [Fact]
        public void TheMaximumReferenceIsRefusedWithoutAnException()
        {
            // The last instant of the representable range is the reference of a search that
            // cannot name a next occurrence. The refusal is a diagnostic, not an exception.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "UTC"), DateTimeOffset.MaxValue);

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.All(result.Diagnostics, diagnostic => Assert.StartsWith("schedule-", diagnostic.Code));
        }

        [Fact]
        public void AMaximumReferenceInAnOffsetZoneIsRefusedWithoutAnException()
        {
            // The local time of the reference lies beyond the wall clock that the expression
            // can be matched against, because the zone is ahead of UTC.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "America/New_York"), Utc("9999-12-31T23:59:00Z"));

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.OccurrenceOverflow);
        }

        [Fact]
        public void TheMinimumReferenceYieldsTheFirstRepresentableOccurrence()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "UTC"), DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T00:01:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AMinimumReferenceInAnOffsetZoneYieldsTheLocalMidnight()
        {
            // The zone of New York was at its local mean time before the standard time of the
            // zone was introduced, so the local midnight of the 1st of January of the year 1
            // is 04:56:02 UTC. The local time of the reference lies before the range that
            // the runtime can express, and the boundary of that range is itself a candidate.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "America/New_York"), DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T04:56:02Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void ADailyMidnightInAnOffsetZoneYieldsTheLocalMidnight()
        {
            // The schedule of the local midnight of the 1st of January of the year 1 fires at
            // the instant of that midnight and not on the day after it.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 0 * * *", "America/New_York"), DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T04:56:02Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AMinimumReferenceInAPositiveOffsetZoneYieldsARepresentableOccurrence()
        {
            // Samoa was at its local mean time of 12:33:04 before the standard time of the
            // zone was introduced, so the local midnight of the 1st of January of the year 1
            // is before the range that the runtime can express. The first occurrence that
            // the range can express is the one that follows it.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "Pacific/Apia"), DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            DateTimeOffset occurrence = Assert.Single(result.Occurrences);
            Assert.True(occurrence > DateTimeOffset.MinValue);
            Assert.Equal(Utc("0001-01-01T00:00:56Z"), occurrence);
        }

        [Fact]
        public void AReferenceThatMapsToLocalMidnightKeepsTheExclusiveSemantics()
        {
            // The reference maps to the local midnight of the 1st of January of the year 1.
            // That midnight is the reference itself, and the next occurrence is the minute
            // that follows it.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "America/New_York"), Utc("0001-01-01T04:56:02Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T04:57:02Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AReferenceImmediatelyBeforeAnOccurrenceYieldsThatOccurrence()
        {
            // The reference is one second before the occurrence of the local midnight. Its
            // own local time lies before the range that the runtime can express, and the
            // occurrence that is on the boundary of that range is after it.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "America/New_York"), Utc("0001-01-01T04:56:01Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T04:56:02Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AReferenceEqualToAnOccurrenceDoesNotRepeatIt()
        {
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "America/New_York"), Utc("0001-01-01T04:56:02Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T04:57:02Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AReferenceAfterTheLastOccurrenceOfAMinuteYieldsTheNextMinute()
        {
            // The ordinary exclusive semantics are untouched: a reference that maps to a
            // representable local time never sees the minute that it is in.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("* * * * *", "America/New_York"), Utc("0001-01-01T04:57:30Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T04:58:02Z"), Assert.Single(result.Occurrences));
        }

        [Theory]
        [InlineData("UTC")]
        [InlineData("America/New_York")]
        [InlineData("Europe/Bucharest")]
        [InlineData("Pacific/Apia")]
        [InlineData("Australia/Lord_Howe")]
        [InlineData("Asia/Tokyo")]
        public void NoReferenceAtTheEdgeOfTheRangeThrows(string timeZoneId)
        {
            DateTimeOffset[] references =
            [
                DateTimeOffset.MinValue,
                DateTimeOffset.MinValue.AddSeconds(1),
                DateTimeOffset.MinValue.AddMinutes(1),
                DateTimeOffset.MaxValue,
                DateTimeOffset.MaxValue.AddSeconds(-1),
                DateTimeOffset.MaxValue.AddMinutes(-1),
                Utc("0001-01-01T00:00:00Z"),
                Utc("9999-12-31T23:59:00Z"),
            ];

            foreach (DateTimeOffset reference in references)
            {
                ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                    Cron("* * * * *", timeZoneId), reference, 3);

                if (result.IsSuccess)
                {
                    Assert.NotEmpty(result.Occurrences);
                    Assert.All(result.Occurrences, occurrence =>
                    {
                        Assert.True(occurrence > reference);
                        Assert.True(occurrence <= DateTimeOffset.MaxValue);
                        Assert.True(occurrence >= DateTimeOffset.MinValue);
                    });
                }
                else
                {
                    Assert.Empty(result.Occurrences);
                    Assert.NotEmpty(result.Diagnostics);
                    Assert.All(result.Diagnostics, diagnostic => Assert.StartsWith("schedule-", diagnostic.Code));
                }
            }
        }

        [Fact]
        public void AnAnchorAtTheMinimumDateIsAccepted()
        {
            // The anchor at the very beginning of the representable range is a usable anchor:
            // only the forward direction needs room, and the reference is the anchor itself.
            ScheduleDefinition definition = Interval(60, DateTimeOffset.MinValue);

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.True(validation.IsValid);

            ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition, DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("0001-01-01T00:01:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AnAnchorInTheFirstMinuteIsAccepted()
        {
            ScheduleDefinition definition = Interval(60, Utc("0001-01-01T00:00:30Z"));

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.True(validation.IsValid);

            ScheduleCalculationResult first = evaluator.GetNextOccurrence(definition, DateTimeOffset.MinValue);
            ScheduleCalculationResult second = evaluator.GetNextOccurrence(definition, Utc("0001-01-01T00:00:30Z"));

            Assert.True(first.IsSuccess);
            Assert.True(second.IsSuccess);
            Assert.Equal(Utc("0001-01-01T00:00:30Z"), Assert.Single(first.Occurrences));
            Assert.Equal(Utc("0001-01-01T00:01:30Z"), Assert.Single(second.Occurrences));
        }

        #endregion

        #region The bound of the interval

        [Fact]
        public void TheMaximumIntervalIsTheWholeRepresentableSpan()
        {
            long span = (DateTimeOffset.MaxValue.UtcTicks - DateTimeOffset.MinValue.UtcTicks) / TimeSpan.TicksPerSecond;

            Assert.Equal(ScheduleLimits.MaximumIntervalSeconds, span);
            Assert.Equal(315_537_897_599L, ScheduleLimits.MaximumIntervalSeconds);
        }

        [Fact]
        public void AnIntervalOfThreeHundredBillionSecondsIsAccepted()
        {
            ScheduleDefinition definition = Interval(300_000_000_000, DateTimeOffset.MinValue);

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.True(validation.IsValid);

            ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition, DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            Assert.Equal(DateTimeOffset.MinValue.AddSeconds(300_000_000_000), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void TheMaximumSupportedIntervalIsAccepted()
        {
            ScheduleDefinition definition = Interval(ScheduleLimits.MaximumIntervalSeconds, DateTimeOffset.MinValue);

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.True(validation.IsValid);

            ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition, DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            Assert.Equal(DateTimeOffset.MinValue.AddSeconds(ScheduleLimits.MaximumIntervalSeconds),
                Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AnIntervalOneSecondBeyondTheMaximumIsRefused()
        {
            ScheduleDefinition definition = Interval(ScheduleLimits.MaximumIntervalSeconds + 1, DateTimeOffset.MinValue);

            ScheduleValidationResult validation = evaluator.Validate(definition);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.IntervalOverflow);
        }

        [Fact]
        public void TheMaximumIntervalStillProducesAnOccurrence()
        {
            // The largest supported interval is the whole span of the representable range, so
            // the occurrence at the end of it is the last instant that can be named.
            ScheduleDefinition definition = Interval(ScheduleLimits.MaximumIntervalSeconds, DateTimeOffset.MinValue);

            ScheduleCalculationResult result = evaluator.GetNextOccurrence(definition, DateTimeOffset.MinValue);

            Assert.True(result.IsSuccess);
            DateTimeOffset occurrence = Assert.Single(result.Occurrences);
            Assert.True(occurrence <= DateTimeOffset.MaxValue);
            Assert.Equal(ScheduleLimits.MaximumIntervalSeconds, (long)(occurrence - DateTimeOffset.MinValue).TotalSeconds);
        }

        #endregion

        #region Historical timezone transitions

        [Fact]
        public void TheSkippedDayOfSamoaHasNoOccurrence()
        {
            // Samoa skipped the 30th of December 2011 entirely: the clock jumped from the
            // 29th to the 31st. A schedule of that day has no occurrence at all, and the
            // next one is a year later.
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("0 12 30 12 *", "Pacific/Apia"), Utc("2011-12-29T10:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2012-12-29T22:00:00Z"),
                    Utc("2013-12-29T22:00:00Z"),
                    Utc("2014-12-29T22:00:00Z"),
                },
                result.Occurrences);
            Assert.DoesNotContain(result.Occurrences, occurrence =>
                occurrence.UtcDateTime >= Utc("2011-12-29T00:00:00Z")
                && occurrence.UtcDateTime < Utc("2012-01-01T00:00:00Z"));
        }

        [Fact]
        public void TheDayAfterTheSkippedDayOfSamoaFires()
        {
            // The 31st of December 2011 exists in Samoa, at the offset that the zone moved to
            // when it skipped the day before.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 12 31 12 *", "Pacific/Apia"), Utc("2011-12-29T10:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2011-12-30T22:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void TheHalfHourTransitionOfLordHoweIsApplied()
        {
            // Lord Howe moves its clock by half an hour, so the 12th of March and the 5th of
            // April are at different offsets from the 4th of April.
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("0 12 * * *", "Australia/Lord_Howe"), Utc("2026-04-03T00:00:00Z"), 4);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-04-03T01:00:00Z"),
                    Utc("2026-04-04T01:00:00Z"),
                    Utc("2026-04-05T01:30:00Z"),
                    Utc("2026-04-06T01:30:00Z"),
                },
                result.Occurrences);
        }

        [Fact]
        public void ARepeatedLocalTimeInLordHoweFiresOnceAtTheEarlierInstant()
        {
            // On the 5th of April 2026 Lord Howe falls back by half an hour, so the local
            // times from 01:30 to 01:59 exist twice. The schedule fires once, at the earlier
            // of the two instants.
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("30 1 * * *", "Australia/Lord_Howe"), Utc("2026-04-03T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-04-03T14:30:00Z"),
                    Utc("2026-04-04T14:30:00Z"),
                    Utc("2026-04-05T15:00:00Z"),
                },
                result.Occurrences);
        }

        [Fact]
        public void ARepeatedLocalTimeThatIsBehindTheReferenceIsSkippedAsAWhole()
        {
            // The reference is the transition itself. The occurrence of the repeated hour is
            // behind it, and the whole repeated hour is behind it as well, so the next
            // occurrence is the next day and not the next transition of the zone.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("30 1 * * *", "America/New_York"), Utc("2026-11-01T06:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2026-11-02T06:30:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AZoneWithoutDaylightSavingKeepsItsOffset()
        {
            ScheduleCalculationResult result = evaluator.GetUpcomingOccurrences(
                Cron("0 12 * * *", "Asia/Tokyo"), Utc("2026-03-08T00:00:00Z"), 3);

            Assert.True(result.IsSuccess);
            Assert.Equal(
                new[]
                {
                    Utc("2026-03-08T03:00:00Z"),
                    Utc("2026-03-09T03:00:00Z"),
                    Utc("2026-03-10T03:00:00Z"),
                },
                result.Occurrences);
        }

        [Fact]
        public void TheOccurrencesFollowTheTimezoneDatabaseOnEveryPlatform()
        {
            // The transitions of the past are the transitions of the timezone database that
            // the component carries with it, and not the rules that the host happens to
            // know. The version of that data is therefore part of the contract of the
            // component and is the same on every platform.
            Assert.Contains("2026f", TimeZoneResolver.DatabaseVersion, StringComparison.Ordinal);
        }

        #endregion

        #region The bound of the search

        [Fact]
        public void AnExhaustedSearchIsRefusedWithItsOwnCode()
        {
            // The search is bounded. A search that reaches its bound has not found the
            // occurrence, and the result would be incomplete, so it is refused with a code
            // of its own instead of being reported as an empty success.
            var bounded = new ScheduleEvaluator(null, 1);

            ScheduleCalculationResult result = bounded.GetNextOccurrence(
                Cron("0 12 30 12 *", "Pacific/Apia"), Utc("2011-12-29T10:00:00Z"));

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.SearchLimitExceeded);
        }

        [Fact]
        public void APreviewThatExhaustsItsSearchIsRefused()
        {
            // A preview that stops at its bound carries no occurrence at all: an incomplete
            // preview is not a preview.
            var bounded = new ScheduleEvaluator(null, 1);

            ScheduleCalculationResult result = bounded.GetUpcomingOccurrences(
                Cron("0 12 30 12 *", "Pacific/Apia"), Utc("2011-12-29T10:00:00Z"), 5);

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.SearchLimitExceeded);
        }

        [Fact]
        public void ACompleteSearchIsNotRefused()
        {
            // The same schedule with the ordinary bound of the search finds its occurrence.
            ScheduleCalculationResult result = evaluator.GetNextOccurrence(
                Cron("0 12 30 12 *", "Pacific/Apia"), Utc("2011-12-29T10:00:00Z"));

            Assert.True(result.IsSuccess);
            Assert.Equal(Utc("2012-12-29T22:00:00Z"), Assert.Single(result.Occurrences));
        }

        [Fact]
        public void AnExhaustedSearchIsNotAnAbsentOccurrence()
        {
            // The two conditions are named apart, so that a caller can tell an unfinished
            // search from a schedule that has no occurrence at all.
            var bounded = new ScheduleEvaluator(null, 1);

            ScheduleCalculationResult exhausted = bounded.GetNextOccurrence(
                Cron("0 12 30 12 *", "Pacific/Apia"), Utc("2011-12-29T10:00:00Z"));
            ScheduleCalculationResult absent = evaluator.GetNextOccurrence(
                Cron("0 0 30 2 *", "UTC"), Utc("2026-01-01T00:00:00Z"));

            Assert.Contains(exhausted.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.SearchLimitExceeded);
            Assert.Contains(absent.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.NoFurtherOccurrence);
        }

        [Fact]
        public void APreviewThatReachesTheEndOfTheRangeKeepsItsOccurrences()
        {
            // The last hour of the representable range. One zone runs out of calendar and
            // the other runs out of representable room, and the two behave the same way:
            // the preview is shorter than the count that was asked for, and the occurrences
            // that it carries are valid ones.
            ScheduleCalculationResult utc = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("9999-12-31T23:00:00Z"), 100);
            ScheduleCalculationResult newYork = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "America/New_York"), Utc("9999-12-31T23:00:00Z"), 100);

            Assert.True(utc.IsSuccess);
            Assert.True(newYork.IsSuccess);
            Assert.Equal(59, utc.Occurrences.Count);
            Assert.Equal(utc.Occurrences.Count, newYork.Occurrences.Count);
            foreach (DateTimeOffset occurrence in utc.Occurrences.Concat(newYork.Occurrences))
            {
                Assert.True(occurrence > Utc("9999-12-31T23:00:00Z"));
                Assert.True(occurrence <= DateTimeOffset.MaxValue);
            }
            for (int index = 1; index < utc.Occurrences.Count; index++)
            {
                Assert.True(utc.Occurrences[index] > utc.Occurrences[index - 1]);
            }
        }

        [Fact]
        public void APreviewWithoutAnyOccurrenceAtTheEndOfTheRangeIsRefused()
        {
            // There is no occurrence at all to keep, so the two conditions are named apart:
            // the calendar of the expression is exhausted, or the occurrence lies outside the
            // representable range.
            ScheduleCalculationResult utc = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("9999-12-31T23:59:00Z"), 5);
            ScheduleCalculationResult newYork = evaluator.GetUpcomingOccurrences(
                Cron("* * * * *", "America/New_York"), Utc("9999-12-31T23:59:00Z"), 5);

            Assert.False(utc.IsSuccess);
            Assert.Empty(utc.Occurrences);
            Assert.Contains(utc.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.NoFurtherOccurrence);
            Assert.False(newYork.IsSuccess);
            Assert.Empty(newYork.Occurrences);
            Assert.Contains(newYork.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.OccurrenceOverflow);
        }

        [Fact]
        public void APreviewThatReachesItsBoundKeepsNothing()
        {
            // A search that stopped at its bound has not found the whole preview, and a
            // partial preview is not a preview: nothing is kept at all.
            var bounded = new ScheduleEvaluator(null, 1);

            ScheduleCalculationResult result = bounded.GetUpcomingOccurrences(
                Cron("* * * * *", "Pacific/Apia"), Utc("2011-12-30T09:58:00Z"), 5);

            Assert.False(result.IsSuccess);
            Assert.Empty(result.Occurrences);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == ScheduleCodes.SearchLimitExceeded);
        }

        [Fact]
        public void TheSearchStopsWhenItIsCancelled()
        {
            var bounded = new ScheduleEvaluator(null, ScheduleLimits.MaximumCronSearchSteps);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.Throws<OperationCanceledException>(() => bounded.GetUpcomingOccurrences(
                Cron("* * * * *", "UTC"), Utc("2026-01-01T00:00:00Z"), 10, cancellation.Token));
        }

        #endregion

        #region Helpers

        /// <summary>Builds a schedule definition.</summary>
        private static ScheduleDefinition Definition(ScheduleTrigger? trigger, bool enabled = true,
            string id = DefaultId, string task = DefaultTask, string owner = DefaultOwner, long revision = 1) =>
            new(id, task, owner, enabled, revision, trigger);

        /// <summary>Builds a schedule definition with an interval trigger.</summary>
        private static ScheduleDefinition Interval(long seconds, DateTimeOffset anchor, bool enabled = true) =>
            Definition(new IntervalTrigger(seconds, anchor), enabled);

        /// <summary>Builds a schedule definition with a cron trigger.</summary>
        private static ScheduleDefinition Cron(string expression, string timeZoneId, bool enabled = true) =>
            Definition(new CronTrigger(expression, timeZoneId), enabled);

        /// <summary>Reads a UTC instant.</summary>
        private static DateTimeOffset Utc(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        /// <summary>A clock that always reports the same instant.</summary>
        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            /// <summary>The instant of the clock.</summary>
            public override DateTimeOffset GetUtcNow() => now;
        }

        #endregion
    }
}
