using FlexGet.TemplateCompiler;

namespace FlexGet.Notifications
{
    /// <summary>
    /// Binds a configured notifier to a transport. The factory is the only place that decides
    /// which mechanisms exist: the upstream <c>email</c> notifier and the native
    /// <c>flexget_webhook</c> extension. Every other upstream notifier is reported as
    /// unsupported, never as delivered.
    /// </summary>
    public sealed class NotificationTransportFactory : INotificationTransportFactory
    {
        /// <summary>
        /// The mechanisms this runtime delivers. Every other mechanism of the upstream notification
        /// framework is reported as unsupported and is never counted as delivered.
        /// </summary>
        public static readonly string[] SupportedMechanisms =
            [EmailNotificationReader.Mechanism, WebhookNotificationReader.Mechanism];

        /// <summary>True when the runtime can deliver the named mechanism.</summary>
        public static bool IsSupported(string mechanism) =>
            SupportedMechanisms.Contains(mechanism, StringComparer.Ordinal);

        /// <inheritdoc />
        public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration)
        {
            if (mechanism == EmailNotificationReader.Mechanism)
            {
                if (!EmailNotificationReader.TryRead(configuration, out var settings, out string code))
                    return new(null, NotificationStatus.Unsupported, code);
                return new(new SmtpNotificationTransport(settings), NotificationStatus.Delivered);
            }
            if (mechanism == WebhookNotificationReader.Mechanism)
            {
                if (!WebhookNotificationReader.TryRead(configuration, out var settings, out string code))
                    return new(null, NotificationStatus.Unsupported, code);
                return new(new WebhookNotificationTransport(settings), NotificationStatus.Delivered);
            }
            // The values of an unknown notifier are never inspected, so a configuration of an
            // unsupported mechanism can never leak into a diagnostic.
            return new(null, NotificationStatus.Unsupported, "notification-mechanism-unsupported");
        }
    }
}
