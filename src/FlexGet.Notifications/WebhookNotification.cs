using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FlexGet.TemplateCompiler;

namespace FlexGet.Notifications
{
    /// <summary>
    /// The settings of the native webhook notifier. This notifier is a FlexGet.NET extension: it
    /// has no counterpart in the upstream FlexGet 3.22.6 notification framework, and upstream
    /// FlexGet would reject it as an unknown notifier.
    /// </summary>
    public sealed record WebhookNotificationSettings(Uri Url, string? Secret, int TimeoutSeconds)
    {
        public override string ToString() => "WebhookNotificationSettings";
    }

    /// <summary>Reads the configuration of the native webhook notifier.</summary>
    public static class WebhookNotificationReader
    {
        /// <summary>The name of the native notifier. It is namespaced so it can never collide with an upstream notifier.</summary>
        public const string Mechanism = "flexget_webhook";

        /// <summary>
        /// Reads the notifier configuration. The result reports whether the configuration can be
        /// used and, when it cannot, the stable code of the reason.
        /// </summary>
        public static bool TryRead(ConfigurationValue value, out WebhookNotificationSettings settings, out string code)
        {
            settings = null!;
            code = "";
            if (value.Kind != ConfigurationValueKind.Mapping) { code = "notification-webhook-configuration-invalid"; return false; }
            string[] allowed = ["url", "secret", "timeout_seconds"];
            if (value.Mapping.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
            { code = "notification-webhook-options-unsupported"; return false; }
            if (!value.Mapping.TryGetValue("url", out var url) || url.Kind != ConfigurationValueKind.String)
            { code = "notification-webhook-configuration-invalid"; return false; }
            // The upstream notification framework renders every string of a notifier configuration
            // against the entry scope. This runtime delivers the options literally, so a
            // templated option is reported as unsupported instead of being sent as a literal
            // address. The whole configuration is inspected, so a templated value that is
            // nested in a sequence or in a mapping is refused as well.
            if (NotificationTemplate.HasTemplateExpression(value))
            { code = "notification-webhook-options-templated"; return false; }
            if (!Uri.TryCreate(url.StringValue, UriKind.Absolute, out var target))
            { code = "notification-webhook-configuration-invalid"; return false; }
            if (target.Scheme is not ("http" or "https") || target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
                target.AbsoluteUri.Length > 2048)
            { code = "notification-webhook-configuration-invalid"; return false; }
            string? secret = null;
            if (value.Mapping.TryGetValue("secret", out var secretValue))
            {
                if (secretValue.Kind != ConfigurationValueKind.String) { code = "notification-webhook-configuration-invalid"; return false; }
                secret = secretValue.StringValue ?? "";
                if (secret.Length is 0 or > 1024) { code = "notification-webhook-configuration-invalid"; return false; }
            }
            // The delivery of a webhook always uses a protected transport. The secret is only
            // the most obvious reason: the payload itself names the task, the title and the
            // message of the notification, and a private address is refused, so a webhook that
            // was delivered in the clear would have sent its content to a public host without
            // any benefit. A webhook that is not HTTPS is refused before the remote service
            // is contacted.
            if (target.Scheme != "https")
            { code = "notification-webhook-tls-required"; return false; }
            int timeout = 10;
            if (value.Mapping.TryGetValue("timeout_seconds", out var timeoutValue))
            {
                if (timeoutValue.Kind != ConfigurationValueKind.Integer || timeoutValue.IntegerValue is < 1 or > 60)
                { code = "notification-webhook-configuration-invalid"; return false; }
                timeout = (int)timeoutValue.IntegerValue!.Value;
            }
            settings = new WebhookNotificationSettings(target, secret, timeout);
            return true;
        }
    }

    /// <summary>
    /// The native webhook transport. It posts one JSON object per notification to a public HTTP
    /// endpoint. The target is bound by the same address rule as the configured RSS feed, so a
    /// webhook can never be used to reach a private or reserved address.
    /// </summary>
    public sealed class WebhookNotificationTransport : INotificationTransport
    {
        /// <summary>The largest response body that is read.</summary>
        public const int MaximumResponseBytes = 4096;

        private readonly WebhookNotificationSettings _settings;
        private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve;
        private readonly Func<HttpMessageHandler>? testHandler;

        /// <summary>Creates a transport for one configured notifier.</summary>
        public WebhookNotificationTransport(WebhookNotificationSettings settings)
            : this(settings, (host, token) => Dns.GetHostAddressesAsync(host, token), null) { }

        /// <summary>
        /// Creates a transport with an explicit resolver and handler. The resolver and the
        /// handler are the deterministic seams of the transport; they never change the
        /// address rule or the request itself.
        /// </summary>
        internal WebhookNotificationTransport(WebhookNotificationSettings settings,
            Func<string, CancellationToken, Task<IPAddress[]>> resolver, Func<HttpMessageHandler>? handler)
        {
            _settings = settings;
            resolve = resolver;
            testHandler = handler;
        }

        /// <summary>The mechanism name of this transport.</summary>
        public string Mechanism => WebhookNotificationReader.Mechanism;

        /// <inheritdoc />
        public async Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
        {
            // The delivery of a webhook always uses a protected transport. The check is repeated
            // here, so a transport that was built directly never sends a secret or a payload in
            // the clear.
            if (_settings.Url.Scheme != "https")
                return new(NotificationStatus.Failed, "notification-webhook-tls-required");
            // The total bound of the delivery covers the name resolution as well: a name that
            // never resolves is a timeout of the delivery, not an unbounded wait.
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            bound.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds));
            IPAddress[] addresses;
            try
            {
                addresses = await resolve(_settings.Url.DnsSafeHost, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return new(NotificationStatus.TimedOut, "notification-webhook-timeout"); }
            catch (Exception e) when (e is SocketException or ArgumentException)
            { return new(NotificationStatus.Failed, "notification-webhook-host-unresolved"); }
            if (addresses.Length is 0 or > 8 || addresses.Any(address => !IsPublicAddress(address)))
                return new(NotificationStatus.Failed, "notification-webhook-address-not-allowed");

            using var handler = testHandler?.Invoke() ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(Math.Min(_settings.TimeoutSeconds, 10)),
                MaxResponseHeadersLength = 32,
                MaxConnectionsPerServer = 1,
                // Connect only to the addresses that were validated above.
                ConnectCallback = async (context, token) =>
                {
                    foreach (IPAddress address in addresses)
                    {
                        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync(new IPEndPoint(address, _settings.Url.Port), token).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (SocketException) { socket.Dispose(); }
                        catch { socket.Dispose(); throw; }
                    }
                    throw new HttpRequestException("The webhook connection is unavailable.");
                }
            };
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var message = new HttpRequestMessage(HttpMethod.Post, _settings.Url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent(Payload(request), Encoding.UTF8, "application/json")
            };
            message.Headers.UserAgent.ParseAdd("FlexGet.NET/notification");
            if (_settings.Secret is { Length: > 0 })
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.Secret);
            // The delivery is bounded by its own timeout. The bound is never the caller's
            // cancellation, so a slow endpoint is reported as a timeout and never as a
            // delivered message.
            try
            {
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, bound.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 200 and < 300) return NotificationTransportResult.Delivered;
                return new(NotificationStatus.Failed, "notification-webhook-status-error", null, (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return new(NotificationStatus.TimedOut, "notification-webhook-timeout"); }
            catch (HttpRequestException) { return new(NotificationStatus.Failed, "notification-webhook-connection-failed"); }
            catch (IOException) { return new(NotificationStatus.Failed, "notification-webhook-connection-failed"); }
        }

        /// <summary>
        /// The payload of one notification. It carries the task, the title and the message of the
        /// notification and the identifier of the entry. It never carries a release address, a
        /// credential or a configuration value.
        /// </summary>
        internal static string Payload(NotificationRequest request) => JsonSerializer.Serialize(new
        {
            task = request.Task,
            entry = request.EntryId,
            title = request.Title,
            message = request.Body,
            html = request.Html
        });

        /// <summary>
        /// True when the address is a public unicast address. The rule is the one of the
        /// configured RSS feed: a private, reserved or loopback address is never contacted.
        /// </summary>
        internal static bool IsPublicAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            byte[] b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return !(b[0] is 0 or 10 or 127 or >= 224 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254 ||
                    b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99) ||
                    b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) || b[0] == 203 && b[1] == 0 && b[2] == 113);
            return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && (b[0] & 0xe0) == 0x20 &&
                !(b[0] == 0x20 && b[1] == 0x01 && (b[2] <= 1 || b[2] == 0x0d && b[3] == 0xb8) || b[0] == 0x20 && b[1] == 0x02 || b[0] == 0x3f && b[1] == 0xff);
        }
    }
}
