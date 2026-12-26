namespace FlexGet.Notifications
{
    /// <summary>
    /// The bounds of the notification contract of one execution. The bounds are enforced by the
    /// server before it plans the notifications of an execution, and the client of the contract
    /// uses the same numbers, so a receipt that the server produces is always a receipt that the
    /// client accepts.
    /// </summary>
    public static class NotificationLimits
    {
        /// <summary>
        /// The maximum number of notifiers in one notification section. The upstream schema of the
        /// notification configuration is read with the same bound.
        /// </summary>
        public const int MaximumNotifiersPerSection = 8;

        /// <summary>
        /// The maximum number of entries one execution can carry. The parser of a feed produces
        /// at most this many entries (RssLimits.FeedEntries).
        /// </summary>
        public const int MaximumEntriesPerExecution = 500;

        /// <summary>
        /// The maximum number of notification outcomes one execution can carry.
        /// <para>
        /// The entry section produces one outcome per selected entry and per notifier of the
        /// section, and the task section and the abort section produce one outcome per notifier.
        /// The bound is the sum of those two products, so it is derived from the bounds above and
        /// it is never a round number that was chosen to make a receipt fit.
        /// </para>
        /// </summary>
        public const int MaximumOutcomes = MaximumEntriesPerExecution * MaximumNotifiersPerSection +
            2 * MaximumNotifiersPerSection;
    }
}
