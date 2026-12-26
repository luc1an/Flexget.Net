using FlexGet.TemplateCompiler;

namespace FlexGet.Notifications
{
    /// <summary>
    /// The outcome of one notification delivery attempt. The outcome is explicit: a mechanism
    /// that could not be delivered is never reported as <see cref="Delivered"/>.
    /// </summary>
    public enum NotificationStatus
    {
        /// <summary>The message was handed over to the transport and acknowledged by it.</summary>
        Delivered,
        /// <summary>The transport refused or failed to deliver the message.</summary>
        Failed,
        /// <summary>The transport exceeded its bounded timeout.</summary>
        TimedOut,
        /// <summary>The configuration asked for no message at this point.</summary>
        Skipped,
        /// <summary>The configuration asks for a mechanism or an option this runtime does not deliver.</summary>
        Unsupported,
        /// <summary>
        /// The outcome of the attempt is unknown. The process stopped after the attempt had
        /// begun and before its outcome could be recorded durably. An interrupted attempt is
        /// never reported as delivered and never as definitely failed.
        /// </summary>
        Interrupted
    }

    /// <summary>
    /// The result of one delivery attempt. <paramref name="Code"/> is a stable diagnostic code
    /// that never names a host, an address, a task, a plugin or a credential.
    /// <paramref name="Detail"/> is a short operator-facing explanation; it never carries a
    /// secret, a credential or a release address.
    /// <paramref name="Identity"/> is the stable identity of the notifier the attempt belongs
    /// to. It is derived from the section and the ordinal of the notifier and never contains a
    /// destination, a credential or a token.
    /// </summary>
    public sealed record NotificationOutcome(string Identity, string Mechanism, NotificationStatus Status,
        string? Code = null, string? Detail = null, string? EntryId = null)
    {
        public override string ToString() => "NotificationOutcome";
    }

    /// <summary>
    /// One message to deliver. It never carries a release address or a credential.
    /// <paramref name="Task"/> is the name of the task the message belongs to and
    /// <paramref name="EntryId"/> the identifier of the entry, when the message is about one entry.
    /// </summary>
    public sealed record NotificationRequest(string Title, string Body, bool Html, string? Task = null, string? EntryId = null)
    {
        public override string ToString() => "NotificationRequest";
    }

    /// <summary>The result of one transport delivery.</summary>
    public sealed record NotificationTransportResult(NotificationStatus Status, string? Code = null, string? Detail = null,
        int? StatusCode = null)
    {
        /// <summary>The transport acknowledged the message.</summary>
        public static readonly NotificationTransportResult Delivered = new(NotificationStatus.Delivered);
        public override string ToString() => "NotificationTransportResult";
    }

    /// <summary>
    /// One outbound transport. The transport is created for a single configured notifier and is
    /// used for one message at a time; it never keeps process-global state and never keeps a
    /// connection between deliveries.
    /// </summary>
    public interface INotificationTransport
    {
        /// <summary>The mechanism name of this transport, for example "email".</summary>
        string Mechanism { get; }

        /// <summary>
        /// Delivers one message. The implementation must honor the cancellation token and must
        /// apply its own bounded timeout; it must never throw for an ordinary delivery failure.
        /// </summary>
        Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation);
    }

    /// <summary>
    /// The result of binding one configured notifier to a transport. A binding that cannot be
    /// used keeps an explicit status and a stable code.
    /// </summary>
    public sealed record NotificationTransportBinding(INotificationTransport? Transport, NotificationStatus Status,
        string? Code = null, string? Detail = null)
    {
        /// <summary>True when the binding produced a usable transport.</summary>
        public bool IsUsable => Transport is not null && Status == NotificationStatus.Delivered;
        public override string ToString() => "NotificationTransportBinding";
    }

    /// <summary>
    /// Binds a configured notifier to a transport. The factory is the only place that knows
    /// which mechanisms exist, so an unknown mechanism is rejected in exactly one way.
    /// </summary>
    public interface INotificationTransportFactory
    {
        /// <summary>
        /// Binds the notifier named <paramref name="mechanism"/> with the given configuration.
        /// The configuration values are never inspected for an unknown mechanism.
        /// </summary>
        NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration);
    }

    /// <summary>
    /// One planned notification. A planned notification names the notifier it belongs to, the
    /// message it carries and the outcome of a notifier that carries no message at all.
    /// <para>
    /// A planned notification is the unit of the durable lifecycle: its intent is persisted
    /// before the notifier is contacted, its in-progress state is persisted before the notifier
    /// is contacted, and its outcome is persisted after the delivery.
    /// </para>
    /// </summary>
    public sealed record NotificationPlanItem(string Identity, string Mechanism, string? EntryId,
        NotificationRequest? Request, INotificationTransport? Transport)
    {
        /// <summary>
        /// The outcome of a notifier that carries no message. A planned notification that
        /// carries a message takes the outcome of its delivery instead.
        /// </summary>
        public NotificationStatus Status { get; init; } = NotificationStatus.Delivered;

        /// <summary>The stable diagnostic code of the outcome.</summary>
        public string? Code { get; init; }

        /// <summary>The operator-facing explanation of the outcome.</summary>
        public string? Detail { get; init; }

        /// <summary>True when the planned notification carries a message that can be delivered.</summary>
        public bool IsPrepared => Request is not null && Transport is not null;

        public override string ToString() => "NotificationPlanItem";
    }

    /// <summary>The durable words of the notification statuses.</summary>
    public static class NotificationStatusText
    {
        /// <summary>
        /// The durable word of a status. The word is the value of the status column of the
        /// notification ledger; it never names a host, an address or a credential.
        /// </summary>
        public static string Word(NotificationStatus status) => status switch
        {
            NotificationStatus.Delivered => "delivered",
            NotificationStatus.Failed => "failed",
            NotificationStatus.TimedOut => "timed-out",
            NotificationStatus.Skipped => "skipped",
            NotificationStatus.Unsupported => "unsupported",
            NotificationStatus.Interrupted => "interrupted",
            _ => "failed"
        };
    }

    /// <summary>
    /// The durable intent of one notifier. The intent is persisted before the notifier is
    /// contacted, so a process that stops during the delivery leaves a trace that the attempt
    /// was planned.
    /// </summary>
    public sealed record NotificationIntent(string ExecutionId, string Identity, string Mechanism, string? EntryId,
        DateTimeOffset CreatedAt)
    {
        public override string ToString() => "NotificationIntent";
    }

    /// <summary>
    /// The durable state of one delivery attempt. The status is one of <c>pending</c>,
    /// <c>in-progress</c>, <c>delivered</c>, <c>failed</c>, <c>timed-out</c>, <c>skipped</c>,
    /// <c>unsupported</c> and <c>interrupted</c>. An attempt that is still <c>pending</c> or
    /// <c>in-progress</c> when it is read was interrupted: its outcome is unknown.
    /// </summary>
    public sealed record NotificationAttempt(string ExecutionId, string Identity, string Mechanism, string? EntryId,
        string Status, string? Code = null, string? Detail = null, DateTimeOffset StartedAt = default,
        DateTimeOffset? FinishedAt = null)
    {
        /// <summary>The status of an attempt whose outcome is unknown.</summary>
        public const string InterruptedStatus = "interrupted";
        /// <summary>The status of an attempt that was planned but never begun.</summary>
        public const string PendingStatus = "pending";
        /// <summary>The status of an attempt that was begun and whose outcome is not yet known.</summary>
        public const string InProgressStatus = "in-progress";

        /// <summary>
        /// True when the attempt was interrupted and its outcome is unknown. An attempt that is
        /// still planned or still running was interrupted, and an attempt that was recovered as
        /// <c>interrupted</c> was interrupted as well.
        /// </summary>
        public bool IsInterrupted => Status is PendingStatus or InProgressStatus or InterruptedStatus;

        public override string ToString() => "NotificationAttempt";
    }

    /// <summary>
    /// The durable ledger of the notification attempts of an execution. The ledger is the only
    /// source of truth of a reported outcome: an outcome that was not persisted is never
    /// reported as delivered.
    /// </summary>
    public interface INotificationLedger
    {
        /// <summary>
        /// Persists the intent of one notifier. The intent is persisted before the notifier is
        /// contacted.
        /// </summary>
        void SaveIntent(string owner, NotificationIntent intent);

        /// <summary>
        /// Persists the state of one attempt. The state is written before the notifier is
        /// contacted and again when its outcome is known.
        /// </summary>
        void SaveAttempt(string owner, NotificationAttempt attempt);

        /// <summary>The durable attempts of one execution, in the order they were planned.</summary>
        NotificationAttempt[] Attempts(string owner, string executionId);
    }
}
