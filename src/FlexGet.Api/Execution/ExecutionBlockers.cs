namespace FlexGet.Api.Execution
{
    /// <summary>
    /// Stable reason codes that block a confirmed execution. They are part of the API contract:
    /// a code never names a file, a task, a plugin, a value or a credential.
    /// </summary>
    public static class ExecutionBlockers
    {
        /// <summary>
        /// The current authoritative task configuration cannot be used: it is missing, unreadable,
        /// malformed, does not contain the task, or the task cannot be expanded.
        /// </summary>
        public const string ConfigurationUnavailable = "execution-configuration-unavailable";

        /// <summary>
        /// The task requires notifications that this runtime does not deliver.
        /// <para>
        /// The code is retained for the callers of the API contract. A notification is a secondary
        /// effect of an execution: it is delivered after a confirmed execution and its outcome is
        /// recorded separately, so it never blocks an execution and the code is no longer emitted.
        /// </para>
        /// </summary>
        public const string NotificationsUnsupported = "execution-notifications-unsupported";

        /// <summary>
        /// The task connects to a different Transmission origin than the operator approves.
        /// The eligibility preview stays complete; the confirmed execution is rejected.
        /// </summary>
        public const string TransmissionOriginNotApproved = "transmission-origin-not-approved";
    }
}
