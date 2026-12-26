using FlexGet.TemplateCompiler;

namespace FlexGet.Notifications
{
    /// <summary>
    /// The SMTP settings of one upstream <c>email</c> notifier. The options and their defaults
    /// are the ones of the upstream FlexGet 3.22.6 email notifier.
    /// </summary>
    public sealed record EmailNotificationSettings(string[] To, string From, string Host, int Port,
        string? Username, string? Password, bool StartTls, bool ImplicitTls, bool Html)
    {
        /// <summary>The upstream default sender address.</summary>
        public const string DefaultFrom = "flexget_notifer@flexget.com";
        /// <summary>The upstream default SMTP host.</summary>
        public const string DefaultHost = "localhost";
        /// <summary>The upstream default SMTP port.</summary>
        public const int DefaultPort = 25;

        /// <summary>
        /// The redactor of the secrets of this configuration. The password and the user name are
        /// never part of a diagnostic, a log line or a receipt.
        /// </summary>
        public SecretRedactor Redactor => new([Password, Username]);
        public override string ToString() => "EmailNotificationSettings";
    }

    /// <summary>
    /// Reads the configuration of the upstream <c>email</c> notifier. The closed option set, the
    /// defaults and the dependent options of the upstream schema are reproduced exactly.
    /// </summary>
    public static class EmailNotificationReader
    {
        /// <summary>The upstream notifier name.</summary>
        public const string Mechanism = "email";

        /// <summary>
        /// Reads the notifier configuration. The result reports whether the configuration can be
        /// used and, when it cannot, the stable code of the reason.
        /// </summary>
        public static bool TryRead(ConfigurationValue value, out EmailNotificationSettings settings, out string code)
        {
            settings = null!;
            code = "";
            if (value.Kind != ConfigurationValueKind.Mapping) { code = "notification-email-configuration-invalid"; return false; }
            string[] allowed = ["to", "from", "autofrom", "smtp_host", "smtp_port", "smtp_username", "smtp_password", "smtp_tls", "smtp_ssl", "html"];
            if (value.Mapping.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
            { code = "notification-email-options-unsupported"; return false; }
            // The upstream notification framework renders every string of a notifier configuration
            // against the scope of the entry. This runtime delivers the options literally, so a
            // templated option is reported as unsupported instead of being sent as a literal
            // address, a literal host name or a literal credential.
            // <para>
            // The whole configuration is inspected, not only its top level options: a templated
            // value can be nested in a sequence, for example a list of recipients. Such a value
            // is refused before any transport is bound, so a templated recipient can never reach
            // a mail server as a literal address and a list that mixes a static and a templated
            // recipient never causes a partial delivery.
            // </para>
            if (NotificationTemplate.HasTemplateExpression(value))
            { code = "notification-email-options-templated"; return false; }

            // "to" is required by the upstream schema and accepts one address or a list of them.
            if (!value.Mapping.TryGetValue("to", out var to)) { code = "notification-email-configuration-invalid"; return false; }
            string[] recipients = to.Kind == ConfigurationValueKind.Sequence
                ? to.Items.Select(item => item.Kind == ConfigurationValueKind.String ? item.StringValue ?? "" : "").ToArray()
                : [to.Kind == ConfigurationValueKind.String ? to.StringValue ?? "" : ""];
            if (recipients.Length is 0 or > 32) { code = "notification-email-configuration-invalid"; return false; }
            foreach (string recipient in recipients)
                if (!IsAddress(recipient)) { code = "notification-email-configuration-invalid"; return false; }

            string from = EmailNotificationSettings.DefaultFrom;
            if (value.Mapping.TryGetValue("from", out var fromValue))
            {
                if (fromValue.Kind != ConfigurationValueKind.String) { code = "notification-email-configuration-invalid"; return false; }
                from = fromValue.StringValue ?? "";
                if (!IsAddress(from)) { code = "notification-email-configuration-invalid"; return false; }
            }
            if (value.Mapping.TryGetValue("autofrom", out var autoFrom))
            {
                if (autoFrom.Kind != ConfigurationValueKind.Boolean) { code = "notification-email-configuration-invalid"; return false; }
                // The upstream option derives the sender from the local user name and the host
                // name of the machine. That identity is never disclosed by this runtime.
                if (autoFrom.BooleanValue == true) { code = "notification-email-autofrom-unsupported"; return false; }
            }

            string host = EmailNotificationSettings.DefaultHost;
            if (value.Mapping.TryGetValue("smtp_host", out var hostValue))
            {
                if (hostValue.Kind != ConfigurationValueKind.String) { code = "notification-email-configuration-invalid"; return false; }
                host = hostValue.StringValue ?? "";
                if (!IsHost(host)) { code = "notification-email-configuration-invalid"; return false; }
            }
            int port = EmailNotificationSettings.DefaultPort;
            if (value.Mapping.TryGetValue("smtp_port", out var portValue))
            {
                if (portValue.Kind != ConfigurationValueKind.Integer || portValue.IntegerValue is < 1 or > 65535)
                { code = "notification-email-configuration-invalid"; return false; }
                port = (int)portValue.IntegerValue!.Value;
            }

            string? username = null, password = null;
            ConfigurationValue? usernameValue = null, passwordValue = null;
            bool hasUsername = value.Mapping.TryGetValue("smtp_username", out usernameValue);
            bool hasPassword = value.Mapping.TryGetValue("smtp_password", out passwordValue);
            // The upstream schema makes the user name and the password depend on each other.
            if (hasUsername != hasPassword) { code = "notification-email-credentials-incomplete"; return false; }
            if (hasUsername)
            {
                if (usernameValue?.Kind != ConfigurationValueKind.String || passwordValue?.Kind != ConfigurationValueKind.String)
                { code = "notification-email-configuration-invalid"; return false; }
                username = usernameValue.StringValue ?? "";
                password = passwordValue.StringValue ?? "";
                if (username.Length is 0 or > 512 || password.Length is 0 or > 4096)
                { code = "notification-email-configuration-invalid"; return false; }
            }

            foreach (string key in new[] { "autofrom", "smtp_tls", "smtp_ssl", "html" })
                if (value.Mapping.TryGetValue(key, out var flag) && flag.Kind != ConfigurationValueKind.Boolean)
                { code = "notification-email-configuration-invalid"; return false; }
            bool startTls = Flag(value, "smtp_tls");
            bool implicitTls = Flag(value, "smtp_ssl");
            // The upstream schema declares "smtp_ssl" as dependent on "smtp_tls", but the
            // upstream validator injects the schema defaults into the configuration before
            // the dependent option rule is evaluated. The default of "smtp_tls" is false,
            // so the rule is always satisfied and the upstream never refuses the implicit
            // TLS option on its own. The upstream runtime treats the two options as
            // independent flags: "smtp_ssl" selects the implicit TLS transport and
            // "smtp_tls" selects the explicit STARTTLS handshake.
            // The requirement that the credentials are only ever written to a protected
            // session is a transport security policy and is enforced by the transport
            // itself, not by the configuration schema.
            bool html = Flag(value, "html");

            settings = new EmailNotificationSettings(recipients, from, host, port, username, password, startTls, implicitTls, html);
            return true;
        }

        private static bool Flag(ConfigurationValue value, string key)
        {
            if (!value.Mapping.TryGetValue(key, out var flag)) return false;
            return flag.Kind == ConfigurationValueKind.Boolean && flag.BooleanValue!.Value;
        }

        /// <summary>
        /// A plain address: a local part, an "@" and a host. The upstream schema uses the "email"
        /// format, which rejects an address without a host.
        /// </summary>
        internal static bool IsAddress(string value)
        {
            if (value.Length is 0 or > 320) return false;
            int at = value.IndexOf('@');
            if (at <= 0 || at != value.LastIndexOf('@') || at == value.Length - 1) return false;
            string local = value[..at], host = value[(at + 1)..];
            if (local.Any(char.IsControl) || local.Any(char.IsWhiteSpace) || local.StartsWith('"') || local.EndsWith('"')) return false;
            return IsHost(host);
        }

        /// <summary>A host name or an address literal.</summary>
        internal static bool IsHost(string value)
        {
            if (value.Length is 0 or > 255) return false;
            if (value.Any(char.IsControl) || value.Any(char.IsWhiteSpace)) return false;
            if (value.StartsWith('[') && value.EndsWith(']')) return value.Length > 2;
            if (value.StartsWith('.') || value.EndsWith('.')) return false;
            foreach (char c in value)
                if (!char.IsLetterOrDigit(c) && c is not ('-' or '.' or '_')) return false;
            return true;
        }
    }
}
