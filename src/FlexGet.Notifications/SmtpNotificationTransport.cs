using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace FlexGet.Notifications
{
    /// <summary>
    /// A minimal SMTP client for one message. The connection, the TLS negotiation and the
    /// authentication follow the upstream email notifier: a plain connection, a connection
    /// upgraded with STARTTLS, or an implicit TLS connection.
    /// <para>
    /// Every step is bounded by a timeout and honors the cancellation token. The transport keeps
    /// no state between messages and never exposes a credential in a diagnostic.
    /// </para>
    /// <para>
    /// A credential is only ever written to a session that protects it. The implicit TLS
    /// handshake happens immediately after the connection and before the greeting of the server
    /// is read; an explicit STARTTLS upgrade happens before the authentication. A configuration
    /// that asks for a credential without a TLS option never contacts the server at all.
    /// </para>
    /// </summary>
    public sealed class SmtpNotificationTransport : INotificationTransport
    {
        /// <summary>The upstream notifier name.</summary>
        public const string MechanismName = EmailNotificationReader.Mechanism;

        /// <summary>The longest accepted body of one message.</summary>
        public const int MaximumMessageLength = 64 * 1024;
        /// <summary>The bound of one delivery, in seconds.</summary>
        public const int TotalTimeoutSeconds = 30;
        /// <summary>The longest UTF-8 payload of one encoded word of a subject, in bytes.</summary>
        private const int EncodedWordBytes = 30;
        /// <summary>The longest accepted line of a reply.</summary>
        private const int MaximumReplyLength = 4096;

        private readonly EmailNotificationSettings _settings;
        private readonly TimeSpan _timeout;
        private readonly X509Certificate2? pinned;

        /// <summary>Creates a transport for one configured notifier.</summary>
        public SmtpNotificationTransport(EmailNotificationSettings settings) : this(settings, TimeSpan.FromSeconds(TotalTimeoutSeconds), null) { }

        /// <summary>
        /// Creates a transport with an explicit bound. The bound is the total time one
        /// delivery may take; it is never unbounded and never depends on the caller.
        /// </summary>
        internal SmtpNotificationTransport(EmailNotificationSettings settings, TimeSpan timeout) : this(settings, timeout, null) { }

        /// <summary>
        /// Creates a transport with an explicit bound and an optional pinned certificate. The pin
        /// is the deterministic seam of the tests: it accepts exactly one server certificate.
        /// The production transport never pins a certificate and always validates the certificate
        /// of the server against the trust store of the machine.
        /// </summary>
        internal SmtpNotificationTransport(EmailNotificationSettings settings, TimeSpan timeout, X509Certificate2? pinnedCertificate)
        {
            _settings = settings;
            _timeout = timeout;
            pinned = pinnedCertificate;
        }

        /// <summary>The mechanism name of this transport.</summary>
        public string Mechanism => MechanismName;

        /// <inheritdoc />
        public async Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
        {
            if (request.Title.Length > 4096 || request.Body.Length > MaximumMessageLength)
                return new(NotificationStatus.Failed, "notification-message-too-large");
            string message;
            try { message = BuildMessage(request); }
            catch (InvalidOperationException) { return new(NotificationStatus.Failed, "notification-message-invalid"); }
            // The transport security policy of the notifier: a credential may only be sent over
            // a session that protects it. A configuration that asks for a credential without a
            // TLS option never reaches the server. This policy is a property of the transport,
            // not of the configuration schema.
            if (_settings.Username is not null && !_settings.ImplicitTls && !_settings.StartTls)
                return new(NotificationStatus.Failed, "notification-smtp-tls-required");

            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            bound.CancelAfter(_timeout);
            CancellationToken token = bound.Token;
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(_settings.Host, _settings.Port, token).ConfigureAwait(false);
                var session = new SmtpSession(client.GetStream(), _settings.Host, pinned);
                bool secure = false;
                if (_settings.ImplicitTls)
                {
                    // The implicit TLS handshake happens immediately after the connection and
                    // before the greeting of the server is read.
                    await session.UpgradeAsync(token).ConfigureAwait(false);
                    secure = true;
                }
                SmtpReply greeting = await session.ReadAsync(token).ConfigureAwait(false);
                if (greeting.Code != 220) return Failure("notification-smtp-command-failed", greeting);
                SmtpReply capabilities = await session.EhloAsync(token).ConfigureAwait(false);
                if (capabilities.Code != 250) return Failure("notification-smtp-command-failed", capabilities);
                if (!secure && _settings.StartTls)
                {
                    if (!capabilities.Supports("STARTTLS")) return new(NotificationStatus.Failed, "notification-smtp-starttls-unsupported");
                    SmtpReply ready = await session.StartTlsAsync(token).ConfigureAwait(false);
                    if (ready.Code != 220) return Failure("notification-smtp-command-failed", ready);
                    await session.UpgradeAsync(token).ConfigureAwait(false);
                    capabilities = await session.EhloAsync(token).ConfigureAwait(false);
                    if (capabilities.Code != 250) return Failure("notification-smtp-command-failed", capabilities);
                    secure = true;
                }
                if (_settings.Username is not null)
                {
                    // The credential is only ever written to a session that protects it.
                    if (!secure) return new(NotificationStatus.Failed, "notification-smtp-tls-required");
                    SmtpReply authenticated = await session
                        .AuthenticateAsync(_settings.Username, _settings.Password!, capabilities, token).ConfigureAwait(false);
                    if (authenticated.Code != 235) return new(NotificationStatus.Failed, "notification-smtp-authentication-failed");
                }

                SmtpReply sender = await session.CommandAsync($"MAIL FROM:<{_settings.From}>", token).ConfigureAwait(false);
                if (sender.Code != 250) return Failure("notification-smtp-command-failed", sender);
                foreach (string recipient in _settings.To)
                {
                    SmtpReply accepted = await session.CommandAsync($"RCPT TO:<{recipient}>", token).ConfigureAwait(false);
                    if (accepted.Code is not (250 or 251)) return Failure("notification-smtp-recipient-rejected", accepted);
                }
                SmtpReply data = await session.CommandAsync("DATA", token).ConfigureAwait(false);
                if (data.Code != 354) return Failure("notification-smtp-command-failed", data);
                await session.WriteMessageAsync(message, token).ConfigureAwait(false);
                SmtpReply stored = await session.ReadAsync(token).ConfigureAwait(false);
                if (stored.Code != 250) return Failure("notification-smtp-command-failed", stored);
                // The server has accepted the message. The message is delivered, even when the
                // connection is closed before the QUIT.
                await session.QuitAsync(token).ConfigureAwait(false);
                return NotificationTransportResult.Delivered;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return new(NotificationStatus.TimedOut, "notification-smtp-timeout"); }
            catch (AuthenticationException) { return new(NotificationStatus.Failed, "notification-smtp-tls-failed"); }
            catch (SocketException) { return new(NotificationStatus.Failed, "notification-smtp-connection-failed"); }
            catch (IOException) { return new(NotificationStatus.Failed, "notification-smtp-connection-failed"); }
            finally
            {
                // The disposal of the connection is best effort. It never changes the outcome of
                // a delivery that already reached the server.
                try { client.Dispose(); }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
            }
        }

        /// <summary>
        /// The failure of one command. The reply of a server can contain an address or a host name,
        /// so only the numeric reply code is ever exposed.
        /// </summary>
        private static NotificationTransportResult Failure(string code, SmtpReply reply) =>
            new(NotificationStatus.Failed, code, $"The SMTP server replied with code {reply.Code}.");

        /// <summary>
        /// The complete RFC 5322 message of one notification: the headers, an empty line and the
        /// body. The sender, the recipients and the title are validated here, so a header can
        /// never be injected through them. Every header is ASCII: a title that is not ASCII is
        /// encoded as an RFC 2047 encoded word. The body is written as UTF-8, so a Unicode
        /// message keeps its characters on the wire.
        /// </summary>
        internal string BuildMessage(NotificationRequest request)
        {
            if (!Safe(_settings.From) || _settings.To.Any(recipient => !Safe(recipient)) || !Safe(request.Title))
                throw new InvalidOperationException();
            var builder = new StringBuilder();
            builder.Append("From: ").Append(_settings.From).Append("\r\n");
            builder.Append("To: ").Append(string.Join(", ", _settings.To)).Append("\r\n");
            builder.Append("Subject: ").Append(Subject(request.Title)).Append("\r\n");
            builder.Append("Date: ").Append(DateTimeOffset.UtcNow.ToString("r", CultureInfo.InvariantCulture)).Append("\r\n");
            builder.Append("MIME-Version: 1.0\r\n");
            builder.Append("Content-Type: ").Append(_settings.Html ? "text/html" : "text/plain").Append("; charset=utf-8\r\n");
            builder.Append("Content-Transfer-Encoding: 8bit\r\n");
            builder.Append("\r\n");
            foreach (string line in Body(request).Split('\n'))
                // A line that starts with a dot is doubled, so the end of the message is never
                // confused with the end of a line of the body.
                builder.Append(line.StartsWith('.') ? "." + line : line).Append("\r\n");
            builder.Append(".\r\n");
            return builder.ToString();
        }

        /// <summary>
        /// The body of the message. The line endings are normalized, so a body that uses any
        /// line ending produces the same message.
        /// </summary>
        internal static string Body(NotificationRequest request) =>
            request.Body.Replace("\r\n", "\n").Replace('\r', '\n');

        /// <summary>
        /// The subject of the message. A subject that is not ASCII becomes one or more RFC 2047
        /// encoded words, so the header itself stays ASCII and the characters are preserved.
        /// <para>
        /// The title is split at character boundaries and not at word boundaries: a space that
        /// falls between two encoded words is ignored by a reader of the header, so a word
        /// boundary would drop the spaces of the title.
        /// </para>
        /// </summary>
        internal static string Subject(string title)
        {
            if (title.All(character => character < 128)) return title;
            var builder = new StringBuilder();
            var current = new StringBuilder();
            int size = 0;
            for (int index = 0; index < title.Length; index++)
            {
                // A surrogate pair is one character and is never split between two words.
                int length = index + 1 < title.Length && char.IsHighSurrogate(title[index]) && char.IsLowSurrogate(title[index + 1]) ? 2 : 1;
                string character = title.Substring(index, length);
                int bytes = Encoding.UTF8.GetByteCount(character);
                if (size + bytes > EncodedWordBytes && current.Length > 0)
                {
                    builder.Append(Word(current.ToString())).Append(' ');
                    current.Clear();
                    size = 0;
                }
                current.Append(character);
                size += bytes;
                index += length - 1;
            }
            if (current.Length > 0) builder.Append(Word(current.ToString()));
            return builder.ToString();
        }

        /// <summary>One RFC 2047 encoded word of a subject.</summary>
        private static string Word(string text) => "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";

        /// <summary>True when the value cannot break out of a header line.</summary>
        private static bool Safe(string value) => value.Length is > 0 and <= 4096 && !value.Any(char.IsControl);

        /// <summary>One SMTP conversation over one stream.</summary>
        private sealed class SmtpSession(Stream stream, string host, X509Certificate2? pinned)
        {
            /// <summary>The stream of the conversation. It is the TLS stream after an upgrade.</summary>
            private Stream current = stream;

            /// <summary>Reads one reply. A reply is one line or several lines and a final line.</summary>
            internal async Task<SmtpReply> ReadAsync(CancellationToken cancellation)
            {
                var lines = new List<string>();
                while (true)
                {
                    string? line = await ReadLineAsync(cancellation).ConfigureAwait(false);
                    if (line is null) throw new IOException("The SMTP connection closed.");
                    lines.Add(line);
                    // A continuation line has a "-" in the fourth position; the last line has a space.
                    if (line.Length >= 4 && line[3] == '-') continue;
                    break;
                }
                string last = lines[^1];
                int code = last.Length >= 3 && int.TryParse(last.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                    ? parsed : 0;
                return new SmtpReply(code, [.. lines]);
            }

            /// <summary>
            /// Reads one line of the reply. The bytes are read one at a time, so a line never
            /// reads beyond the reply it belongs to: the bytes that follow a STARTTLS reply are
            /// the bytes of the TLS handshake and must not be consumed by the reader.
            /// </summary>
            private async Task<string?> ReadLineAsync(CancellationToken cancellation)
            {
                var line = new StringBuilder();
                var buffer = new byte[1];
                while (true)
                {
                    int read = await current.ReadAsync(buffer.AsMemory(0, 1), cancellation).ConfigureAwait(false);
                    if (read == 0) return line.Length == 0 ? null : line.ToString();
                    if (buffer[0] == (byte)'\n') return line.ToString().TrimEnd('\r');
                    line.Append((char)buffer[0]);
                    if (line.Length > MaximumReplyLength) throw new IOException("The SMTP reply is too long.");
                }
            }

            /// <summary>Sends one command and reads its reply.</summary>
            internal async Task<SmtpReply> CommandAsync(string command, CancellationToken cancellation)
            {
                await WriteAsync(command + "\r\n", cancellation).ConfigureAwait(false);
                return await ReadAsync(cancellation).ConfigureAwait(false);
            }

            /// <summary>
            /// Writes one command line. The command is written as ASCII; a command never carries
            /// a character outside of ASCII.
            /// </summary>
            private async Task WriteAsync(string text, CancellationToken cancellation)
            {
                byte[] payload = Encoding.ASCII.GetBytes(text);
                await current.WriteAsync(payload, cancellation).ConfigureAwait(false);
                await current.FlushAsync(cancellation).ConfigureAwait(false);
            }

            /// <summary>Sends the extended hello and returns the capabilities of the server.</summary>
            internal async Task<SmtpReply> EhloAsync(CancellationToken cancellation) => await CommandAsync("EHLO flexget.net", cancellation).ConfigureAwait(false);

            /// <summary>Starts TLS and returns the reply of the server.</summary>
            internal async Task<SmtpReply> StartTlsAsync(CancellationToken cancellation) => await CommandAsync("STARTTLS", cancellation).ConfigureAwait(false);

            /// <summary>
            /// Ends the conversation. The QUIT is best effort: a server that closes the connection
            /// before it answers has already accepted the message.
            /// </summary>
            internal async Task QuitAsync(CancellationToken cancellation)
            {
                try { await CommandAsync("QUIT", cancellation).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            }

            /// <summary>
            /// Replaces the plain stream with a TLS stream. The certificate of the server is
            /// validated before the stream is used.
            /// </summary>
            internal async Task UpgradeAsync(CancellationToken cancellation)
            {
                var secure = new SslStream(current, leaveInnerStreamOpen: false, userCertificateValidationCallback: ValidateServer);
                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, cancellation).ConfigureAwait(false);
                current = secure;
            }

            /// <summary>
            /// The certificate of the server is validated against the trust store of the machine. A
            /// certificate that cannot be validated ends the delivery; it is never accepted. The
            /// pinned certificate of the deterministic test seam is the only exception, and it
            /// accepts exactly one certificate.
            /// </summary>
            private bool ValidateServer(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
            {
                if (pinned is not null)
                    return certificate is not null && string.Equals(certificate.GetCertHashString(),
                        pinned.GetCertHashString(), StringComparison.OrdinalIgnoreCase);
                return errors == SslPolicyErrors.None;
            }

            /// <summary>
            /// Authenticates the session. The upstream server accepts "PLAIN" and "LOGIN"; the
            /// stronger of the two that the server offers is used.
            /// </summary>
            internal async Task<SmtpReply> AuthenticateAsync(string username, string password, SmtpReply capabilities, CancellationToken cancellation)
            {
                if (!capabilities.Supports("AUTH"))
                    return new SmtpReply(504, ["504 The server does not offer an authentication mechanism."]);
                if (capabilities.Supports("PLAIN"))
                {
                    string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + username + "\0" + password));
                    return await CommandAsync("AUTH PLAIN " + payload, cancellation).ConfigureAwait(false);
                }
                if (capabilities.Supports("LOGIN"))
                {
                    SmtpReply start = await CommandAsync("AUTH LOGIN", cancellation).ConfigureAwait(false);
                    if (start.Code != 334) return start;
                    SmtpReply user = await CommandAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(username)), cancellation).ConfigureAwait(false);
                    if (user.Code != 334) return user;
                    return await CommandAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(password)), cancellation).ConfigureAwait(false);
                }
                return new SmtpReply(504, ["504 The server does not offer a supported authentication mechanism."]);
            }

            /// <summary>
            /// Writes the complete message: the headers, the body and the terminating dot. The
            /// message is written as UTF-8, so a Unicode message keeps its characters.
            /// </summary>
            internal async Task WriteMessageAsync(string message, CancellationToken cancellation)
            {
                byte[] payload = Encoding.UTF8.GetBytes(message);
                await current.WriteAsync(payload, cancellation).ConfigureAwait(false);
                await current.FlushAsync(cancellation).ConfigureAwait(false);
            }
        }

        /// <summary>One reply of an SMTP server.</summary>
        internal sealed record SmtpReply(int Code, string[] Lines)
        {
            /// <summary>
            /// True when the server announced the given capability. A server announces its
            /// capabilities on the continuation lines of the extended hello, so a line that
            /// continues the reply is inspected as well.
            /// </summary>
            internal bool Supports(string capability) => Lines.Any(line =>
                line.Length > 4 && line[3] is ' ' or '-' && line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(word => word.Equals(capability, StringComparison.OrdinalIgnoreCase)));
        }
    }
}
