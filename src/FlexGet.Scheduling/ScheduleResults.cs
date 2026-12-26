namespace FlexGet.Scheduling
{
    /// <summary>
    /// One diagnostic of a schedule. The message names the condition and nothing else: it never
    /// carries the task name, the owner, the cron expression, the timezone or any other value
    /// of the definition.
    /// </summary>
    public sealed record ScheduleDiagnostic(string Code, string Message)
    {
        /// <summary>The diagnostic never discloses its own message in a diagnostic.</summary>
        public override string ToString() => "ScheduleDiagnostic";
    }

    /// <summary>
    /// The result of the validation of a schedule definition. A definition is valid when it
    /// carries no diagnostic at all.
    /// </summary>
    public sealed record ScheduleValidationResult(bool IsValid, IReadOnlyList<ScheduleDiagnostic> Diagnostics)
    {
        /// <summary>The result never discloses its own diagnostics in a diagnostic.</summary>
        public override string ToString() => "ScheduleValidationResult";

        /// <summary>The result of a definition that carries no diagnostic.</summary>
        public static ScheduleValidationResult Valid { get; } = new(true, []);
    }

    /// <summary>
    /// The result of a calculation. A successful calculation carries the UTC occurrences in
    /// ascending order; a failed calculation carries the diagnostics of the reason and no
    /// occurrence at all.
    /// </summary>
    public sealed record ScheduleCalculationResult(bool IsSuccess, IReadOnlyList<DateTimeOffset> Occurrences,
        IReadOnlyList<ScheduleDiagnostic> Diagnostics)
    {
        /// <summary>The result never discloses its own occurrences in a diagnostic.</summary>
        public override string ToString() => "ScheduleCalculationResult";

        /// <summary>The result of a calculation that produced no occurrence.</summary>
        public static ScheduleCalculationResult Failed(IReadOnlyList<ScheduleDiagnostic> diagnostics) =>
            new(false, [], diagnostics);
    }
}
