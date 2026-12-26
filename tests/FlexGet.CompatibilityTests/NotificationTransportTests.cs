using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FlexGet.Notifications;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>
    /// The notification transports are tested against local substitutes only: a loopback SMTP
    /// server and a stubbed HTTP handler. No real SMTP server and no public webhook endpoint is
    /// ever contacted.
    /// </summary>
    public sealed class NotificationTransportTests
    {
        private static readonly NotificationRequest Request = new("Show S01E01 1080p", "The body of the message.", false, "fixture_task", "E1");

        private static EmailNotificationSettings Settings(string host, int port, string? username = null, string? password = null,
            bool startTls = false, bool implicitTls = false) =>
            new(["someone@example.com"], "flexget_notifer@flexget.com", host, port, username, password, startTls, implicitTls, false);

        [Fact]
        public async Task TheEmailTransportDeliversAMessageToTheLocalServer()
        {
            await using var server = new LocalSmtp();
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Delivered, result.Status);
            Assert.Contains("MAIL FROM:<flexget_notifer@flexget.com>", server.Commands);
            Assert.Contains("RCPT TO:<someone@example.com>", server.Commands);
            Assert.Contains(server.Body, body => body.Contains("Subject: Show S01E01 1080p"));
            Assert.Contains(server.Body, body => body.Contains("The body of the message."));
        }

        [Fact]
        public async Task TheEmailTransportNeverAuthenticatesWithoutATlsSession()
        {
            // The server offers no TLS at all. The credential is never written to the wire, so
            // the server never sees it.
            await using var server = new LocalSmtp(offerAuth: true);
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port, "fixture-user", "fixture-password"));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-smtp-tls-required", result.Code);
            Assert.DoesNotContain(server.Commands, command => command.StartsWith("AUTH", StringComparison.Ordinal));
            Assert.DoesNotContain("fixture-password", string.Join(' ', server.Commands));
        }

        [Fact]
        public async Task TheEmailTransportAuthenticatesOverStartTls()
        {
            using var fixture = SelfSigned();
            await using var server = new LocalSmtp(offerAuth: true, offerStartTls: true, certificate: fixture.Certificate);
            var transport = new SmtpNotificationTransport(
                Settings("127.0.0.1", server.Port, "fixture-user", "fixture-password", startTls: true), TimeSpan.FromSeconds(20), fixture.Certificate);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Delivered, result.Status);
            // The credential travels only inside the protected session.
            Assert.Contains(server.Commands, command => command.StartsWith("AUTH PLAIN ", StringComparison.Ordinal));
            Assert.DoesNotContain("fixture-password", result.ToString());
            Assert.Null(result.Detail);
        }

        [Fact]
        public async Task TheEmailTransportAuthenticatesOverImplicitTls()
        {
            using var fixture = SelfSigned();
            await using var server = new LocalSmtp(offerAuth: true, certificate: fixture.Certificate, implicitTls: true);
            var transport = new SmtpNotificationTransport(
                Settings("127.0.0.1", server.Port, "fixture-user", "fixture-password", implicitTls: true), TimeSpan.FromSeconds(20), fixture.Certificate);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Delivered, result.Status);
            Assert.Contains(server.Commands, command => command.StartsWith("AUTH PLAIN ", StringComparison.Ordinal));
        }

        [Fact]
        public async Task TheFixtureCertificateIsUsableAsATlsServerCredential()
        {
            using var fixture = SelfSigned();
            // The private key of the fixture certificate has to be a key that the TLS stack of
            // the platform can open by name: the key of a certificate that only exists in
            // memory is an ephemeral key, and a server cannot use one. The fixture therefore
            // completes a handshake as the credential of the server.
            await using var server = new LocalSmtp(certificate: fixture.Certificate, implicitTls: true);
            var transport = new SmtpNotificationTransport(
                Settings("127.0.0.1", server.Port, implicitTls: true), TimeSpan.FromSeconds(20), fixture.Certificate);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Delivered, result.Status);
            Assert.Contains("MAIL FROM:<flexget_notifer@flexget.com>", server.Commands);
        }

        [Fact]
        public async Task TheEmailTransportRefusesToSendTheMessageInTheClearWhenTlsIsRequired()
        {
            // The server does not offer STARTTLS, so the message is never sent.
            await using var server = new LocalSmtp();
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port, startTls: true));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-smtp-starttls-unsupported", result.Code);
            Assert.DoesNotContain(server.Commands, command => command.StartsWith("MAIL FROM", StringComparison.Ordinal));
        }

        [Fact]
        public async Task TheEmailTransportRefusesAnUntrustedCertificate()
        {
            using var fixture = SelfSigned();
            await using var server = new LocalSmtp(offerStartTls: true, certificate: fixture.Certificate);
            // The production transport never pins a certificate: the certificate of the server is
            // validated against the trust store of the machine.
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port, startTls: true), TimeSpan.FromSeconds(20));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-smtp-tls-failed", result.Code);
            Assert.DoesNotContain(server.Commands, command => command.StartsWith("MAIL FROM", StringComparison.Ordinal));
        }

        [Fact]
        public async Task DisposingOneCertificateDoesNotInvalidateAnOverlappingFixture()
        {
            var first = SelfSigned();
            using var second = SelfSigned();
            first.Dispose();
            await using var server = new LocalSmtp(certificate: second.Certificate, implicitTls: true);
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port, implicitTls: true),
                TimeSpan.FromSeconds(20), second.Certificate);
            Assert.Equal(NotificationStatus.Delivered, (await transport.Deliver(Request, default)).Status);
        }

        [Fact]
        public async Task IndependentCertificatesSupportParallelTlsHandshakes()
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                using var fixture = SelfSigned();
                await using var server = new LocalSmtp(certificate: fixture.Certificate, implicitTls: true);
                var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port, implicitTls: true),
                    TimeSpan.FromSeconds(20), fixture.Certificate);
                Assert.Equal(NotificationStatus.Delivered, (await transport.Deliver(Request, default)).Status);
            })));
        }

        [Fact]
        public async Task TheEmailTransportPreservesAUnicodeMessage()
        {
            await using var server = new LocalSmtp();
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port));
            NotificationTransportResult result = await transport.Deliver(
                new("Título de la serie — S01E01", "El cuerpo del mensaje: ñ, é, 日本語", false, "fixture_task", "E1"), default);
            Assert.Equal(NotificationStatus.Delivered, result.Status);
            string body = Assert.Single(server.Body);
            // The body keeps its characters on the wire.
            Assert.Contains("El cuerpo del mensaje: ñ, é, 日本語", body);
            // The header itself stays ASCII: the title becomes an encoded word that decodes to
            // the original title.
            string subject = body.Split('\n').First(line => line.StartsWith("Subject: ", StringComparison.Ordinal));
            Assert.Equal("Título de la serie — S01E01", DecodeSubject(subject["Subject: ".Length..]));
        }

        [Fact]
        public async Task TheEmailTransportAcceptsAMessageWhenTheServerClosesTheConnectionAfterTheAcknowledgement()
        {
            // The server acknowledged the message and closed the connection before the QUIT.
            await using var server = new LocalSmtp(disconnectAfterData: true);
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            // The acknowledgement of the server is the acceptance of the message.
            Assert.Equal(NotificationStatus.Delivered, result.Status);
        }

        [Fact]
        public async Task TheEmailTransportReportsAConnectionFailure()
        {
            int port = ClosedPort();
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", port));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-smtp-connection-failed", result.Code);
            // The failure never names the host or the port.
            Assert.Null(result.Detail);
        }

        [Fact]
        public async Task TheEmailTransportReportsATimeout()
        {
            // The server accepts the connection and never answers.
            await using var server = new LocalSmtp(silent: true);
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port), TimeSpan.FromSeconds(1));
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.TimedOut, result.Status);
            Assert.Equal("notification-smtp-timeout", result.Code);
        }

        [Fact]
        public async Task TheEmailTransportReportsACancelledDelivery()
        {
            await using var server = new LocalSmtp(silent: true);
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port));
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.Deliver(Request, cancellation.Token));
        }

        [Fact]
        public async Task TheEmailTransportRefusesAMessageThatIsTooLarge()
        {
            await using var server = new LocalSmtp();
            var transport = new SmtpNotificationTransport(Settings("127.0.0.1", server.Port));
            NotificationTransportResult result = await transport.Deliver(new("A title", new string('a', SmtpNotificationTransport.MaximumMessageLength + 1), false), default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-message-too-large", result.Code);
        }

        [Fact]
        public async Task TheWebhookTransportDeliversTheMessage()
        {
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = Webhook(handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Delivered, result.Status);
            Assert.Equal("fixture_task", handler.Body.GetProperty("task").GetString());
            Assert.Equal("Show S01E01 1080p", handler.Body.GetProperty("title").GetString());
            Assert.Equal("E1", handler.Body.GetProperty("entry").GetString());
            // The secret travels in the authorization header only.
            Assert.Equal("Bearer fixture-secret", handler.Authorization);
            Assert.DoesNotContain("fixture-secret", handler.Body.GetRawText());
        }

        [Fact]
        public async Task TheWebhookTransportRefusesASecretOverPlainHttp()
        {
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("http://hook.invalid/notify"), "fixture-secret", 10),
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            // A bearer secret never travels in the clear: the endpoint is never contacted.
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-webhook-tls-required", result.Code);
            Assert.Equal(0, handler.Requests);
        }

        [Fact]
        public async Task TheWebhookTransportRefusesPlainHttpEvenWithoutASecret()
        {
            // The payload of a webhook names the task, the title and the message of the
            // notification, and a private address is refused, so a webhook that was delivered
            // in the clear would have sent its content to a public host for no benefit. The
            // delivery of a webhook always uses a protected transport.
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("http://hook.invalid/notify"), null, 10),
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-webhook-tls-required", result.Code);
            Assert.Equal(0, handler.Requests);
        }

        [Fact]
        public async Task TheWebhookTransportReportsAFailedResponse()
        {
            var handler = new StubHandler(HttpStatusCode.InternalServerError);
            var transport = Webhook(handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-webhook-status-error", result.Code);
            Assert.Equal(500, result.StatusCode);
        }

        [Fact]
        public async Task TheWebhookTransportReportsATimeout()
        {
            var handler = new StubHandler(HttpStatusCode.OK) { Delay = TimeSpan.FromSeconds(30) };
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("https://hook.invalid/notify"), null, 1),
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.TimedOut, result.Status);
            Assert.Equal("notification-webhook-timeout", result.Code);
        }

        [Fact]
        public async Task TheWebhookTransportTimesOutWhileTheNameIsResolved()
        {
            // The bound of the delivery covers the name resolution: a name that never resolves is
            // a timeout of the delivery and never an unbounded wait.
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("https://hook.invalid/notify"), null, 1),
                async (_, token) => { await Task.Delay(Timeout.Infinite, token); return []; }, () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.TimedOut, result.Status);
            Assert.Equal("notification-webhook-timeout", result.Code);
            Assert.Equal(0, handler.Requests);
        }

        [Fact]
        public async Task TheWebhookTransportRefusesAPrivateAddress()
        {
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("https://hook.invalid/notify"), null, 10),
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") }), () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-webhook-address-not-allowed", result.Code);
            Assert.Equal(0, handler.Requests);
        }

        [Fact]
        public async Task TheWebhookTransportRefusesAPrivateAddressThatIsMappedIntoIpv6()
        {
            // An IPv4-mapped IPv6 address never reaches a private address.
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("https://hook.invalid/notify"), null, 10),
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("::ffff:127.0.0.1") }), () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-webhook-address-not-allowed", result.Code);
            Assert.Equal(0, handler.Requests);
        }

        [Fact]
        public async Task TheWebhookTransportRefusesAnUnresolvedHost()
        {
            var handler = new StubHandler(HttpStatusCode.OK);
            var transport = new WebhookNotificationTransport(new WebhookNotificationSettings(new Uri("https://hook.invalid/notify"), null, 10),
                (_, _) => throw new SocketException(11001), () => handler);
            NotificationTransportResult result = await transport.Deliver(Request, default);
            Assert.Equal(NotificationStatus.Failed, result.Status);
            Assert.Equal("notification-webhook-host-unresolved", result.Code);
            Assert.Equal(0, handler.Requests);
        }

        private static WebhookNotificationTransport Webhook(StubHandler handler) =>
            new(new WebhookNotificationSettings(new Uri("https://hook.invalid/notify"), "fixture-secret", 10),
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), () => handler);

        /// <summary>
        /// The decoded text of a subject. The encoded words of a subject are decoded and the
        /// literal words are kept, so the decoded subject is the original title.
        /// </summary>
        private static string DecodeSubject(string subject)
        {
            var decoded = new StringBuilder();
            foreach (string part in subject.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("=?UTF-8?B?", StringComparison.Ordinal) && part.EndsWith("?=", StringComparison.Ordinal))
                    decoded.Append(Encoding.UTF8.GetString(Convert.FromBase64String(part[10..^2])));
                else decoded.Append(part);
            }
            return decoded.ToString();
        }

        /// <summary>A port that nothing listens on.</summary>
        private static int ClosedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        // Each fixture owns a distinct imported key. Windows manages its temporary key container;
        // the tests never create or delete shared profile directories or install trusted certificates.
        private static FixtureCertificate SelfSigned()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var alternative = new SubjectAlternativeNameBuilder();
            alternative.AddDnsName("localhost");
            request.CertificateExtensions.Add(alternative.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            byte[] blob = generated.Export(X509ContentType.Pfx, SelfSignedPassword);
            var flags = X509KeyStorageFlags.Exportable | (OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
            try
            {
                return new FixtureCertificate(X509CertificateLoader.LoadPkcs12(blob, SelfSignedPassword, flags));
            }
            catch (CryptographicException e) when (OperatingSystem.IsWindows())
            {
                throw new InvalidOperationException(
                    "The Windows TLS fixture requires user key-store access. Run the TLS tests with normal Windows " +
                    "key-store permissions; a restricted sandbox can prevent PFX import.", e);
            }
        }

        private const string SelfSignedPassword = "flexget-notification-fixture";

        private sealed class FixtureCertificate(X509Certificate2 certificate) : IDisposable
        {
            public X509Certificate2 Certificate { get; } = certificate;
            public void Dispose() => Certificate.Dispose();
        }

        /// <summary>A local SMTP server. It speaks just enough of the protocol for one message.</summary>
        private sealed class LocalSmtp : IAsyncDisposable
        {
            private readonly TcpListener listener;
            private readonly CancellationTokenSource stop = new();
            private readonly bool silent;
            private readonly bool offerAuth;
            private readonly bool offerStartTls;
            private readonly bool implicitTls;
            private readonly bool disconnectAfterData;
            private readonly X509Certificate2? certificate;
            private readonly object gate = new();
            private readonly List<string> commands = [];
            private readonly List<string> body = [];

            public int Port { get; }
            /// <summary>The commands the server received, in the order it received them.</summary>
            public string[] Commands { get { lock (gate) return [.. commands]; } }
            /// <summary>The bodies the server received, in the order it received them.</summary>
            public string[] Body { get { lock (gate) return [.. body]; } }

            public LocalSmtp(bool silent = false, bool offerAuth = false, bool offerStartTls = false,
                X509Certificate2? certificate = null, bool implicitTls = false, bool disconnectAfterData = false)
            {
                this.silent = silent;
                this.offerAuth = offerAuth;
                this.offerStartTls = offerStartTls;
                this.certificate = certificate;
                this.implicitTls = implicitTls;
                this.disconnectAfterData = disconnectAfterData;
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _ = Task.Run(Accept);
            }

            private async Task Accept()
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                        _ = Task.Run(() => Converse(client));
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
            }

            private async Task Converse(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        Stream stream = client.GetStream();
                        if (implicitTls)
                        {
                            // The implicit TLS handshake happens before the greeting of the
                            // server is written.
                            var secure = new SslStream(stream, false);
                            await secure.AuthenticateAsServerAsync(certificate!, false, false);
                            stream = secure;
                        }
                        // The commands are ASCII; the body is read as UTF-8 so a Unicode message
                        // keeps its characters.
                        var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
                        var writer = new StreamWriter(stream, Encoding.ASCII, 1024, true) { AutoFlush = true, NewLine = "\r\n" };
                        if (silent) { await Task.Delay(Timeout.Infinite, stop.Token); return; }
                        await writer.WriteLineAsync("220 localhost ESMTP fixture");
                        string? line;
                        while ((line = await reader.ReadLineAsync(stop.Token)) is not null)
                        {
                            lock (gate) commands.Add(line);
                            string command = line.ToUpperInvariant();
                            if (command.StartsWith("EHLO", StringComparison.Ordinal))
                            {
                                await writer.WriteLineAsync("250-localhost greets you");
                                if (offerAuth) await writer.WriteLineAsync("250-AUTH PLAIN LOGIN");
                                if (offerStartTls) await writer.WriteLineAsync("250-STARTTLS");
                                await writer.WriteLineAsync("250 HELP");
                            }
                            else if (command.StartsWith("HELO", StringComparison.Ordinal)) await writer.WriteLineAsync("250 localhost");
                            else if (command.StartsWith("STARTTLS", StringComparison.Ordinal))
                            {
                                if (!offerStartTls || certificate is null) { await writer.WriteLineAsync("454 TLS not available"); continue; }
                                await writer.WriteLineAsync("220 Ready to start TLS");
                                var secure = new SslStream(stream, false);
                                await secure.AuthenticateAsServerAsync(certificate, false, false);
                                reader.Dispose();
                                writer.Dispose();
                                stream = secure;
                                reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
                                writer = new StreamWriter(stream, Encoding.ASCII, 1024, true) { AutoFlush = true, NewLine = "\r\n" };
                            }
                            else if (command.StartsWith("AUTH", StringComparison.Ordinal)) await writer.WriteLineAsync("235 Authentication successful");
                            else if (command.StartsWith("MAIL FROM", StringComparison.Ordinal) || command.StartsWith("RCPT TO", StringComparison.Ordinal))
                                await writer.WriteLineAsync("250 OK");
                            else if (command == "DATA")
                            {
                                await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                                var received = new List<string>();
                                string? bodyLine;
                                while ((bodyLine = await reader.ReadLineAsync(stop.Token)) is not null)
                                {
                                    if (bodyLine == ".") break;
                                    received.Add(bodyLine);
                                }
                                lock (gate) body.Add(string.Join("\n", received));
                                await writer.WriteLineAsync("250 OK message accepted");
                                // The server accepted the message and closes the connection
                                // before the QUIT of the client.
                                if (disconnectAfterData) return;
                            }
                            else if (command == "QUIT") { await writer.WriteLineAsync("221 Bye"); return; }
                            else await writer.WriteLineAsync("500 Unknown command");
                        }
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or AuthenticationException or ObjectDisposedException) { }
                }
            }

            public async ValueTask DisposeAsync()
            {
                await stop.CancelAsync();
                listener.Stop();
                stop.Dispose();
            }
        }

        /// <summary>A stubbed HTTP handler that records the request it received.</summary>
        private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
        {
            public int Requests { get; private set; }
            public TimeSpan Delay { get; init; }
            public JsonElement Body { get; private set; }
            public string? Authorization { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            {
                Requests++;
                Authorization = request.Headers.Authorization?.ToString();
                string payload = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellation);
                using var document = JsonDocument.Parse(payload);
                Body = document.RootElement.Clone();
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellation);
                return new HttpResponseMessage(status) { Content = new StringContent("{}") };
            }
        }
    }
}
