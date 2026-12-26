using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace FlexGet.Api.Execution
{
    public sealed record TransmissionSession(int RpcVersion, bool StartAdded);
    public sealed record TorrentSubmission(long Id, string Hash, bool Duplicate, bool PostOptionsComplete = true);
    public interface ITransmissionClient
    {
        Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation);
        Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation);
        Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation);
    }

    public sealed class TransmissionClient : ITransmissionClient
    {
        private readonly Func<HttpMessageHandler>? testHandler;
        public TransmissionClient()
        {
        }

        internal TransmissionClient(Func<HttpMessageHandler> handler) => testHandler = handler;
        private async Task<JsonElement> Call(TransmissionSettings settings, string method, object arguments, CancellationToken cancellation)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            try
            {
                var addresses = testHandler is null ? await Dns.GetHostAddressesAsync(settings.Endpoint.IdnHost, timeout.Token) : [];
                using var handler = testHandler?.Invoke() ?? CreatePinnedHandler(settings, addresses);
                using var client = new HttpClient(handler, false)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                string? session = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { method, arguments }), Encoding.UTF8, "application/json")
                    };
                    if (session is not null)
                        request.Headers.Add("X-Transmission-Session-Id", session);
                    if (settings.Username is not null || settings.Password is not null)
                        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes((settings.Username ?? "") + ":" + (settings.Password ?? ""))));
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.StatusCode == HttpStatusCode.Conflict)
                    {
                        session = ReadSessionChallenge(response);
                        continue;
                    }

                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                        throw new ExecutionProblem("transmission-authentication-failed", definitelyNotSubmitted: true);
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                        throw new ExecutionProblem("transmission-access-denied", definitelyNotSubmitted: true);
                    if (!response.IsSuccessStatusCode)
                        throw new ExecutionProblem("transmission-http-failed");
                    return await ReadArguments(response, cancellation: timeout.Token);
                }

                throw new ExecutionProblem("transmission-session-negotiation-failed", definitelyNotSubmitted: true);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new ExecutionProblem("transmission-timeout");
            }
            catch (Exception e) when (e is HttpRequestException or SocketException or IOException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                throw new ExecutionProblem("transmission-response-or-connection-invalid");
            }
        }

        private static SocketsHttpHandler CreatePinnedHandler(TransmissionSettings settings, IPAddress[] addresses)
        {
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                MaxResponseHeadersLength = 32,
                ConnectCallback = async (context, token) =>
                {
                    if (context.DnsEndPoint.Host != settings.Endpoint.IdnHost || context.DnsEndPoint.Port != settings.Endpoint.Port)
                        throw new HttpRequestException();
                    foreach (var address in addresses)
                    {
                        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync(address, settings.Endpoint.Port, token);
                            return new NetworkStream(socket, true);
                        }
                        catch (SocketException)
                        {
                            socket.Dispose();
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    }

                    throw new HttpRequestException();
                }
            };
        }

        private static string ReadSessionChallenge(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("X-Transmission-Session-Id", out var values))
                throw new ExecutionProblem("transmission-session-invalid", definitelyNotSubmitted: true);
            var session = values.SingleOrDefault();
            if (session is null || session.Length is 0 or > 512 || session.Any(c => c < 33 || c > 126))
                throw new ExecutionProblem("transmission-session-invalid", definitelyNotSubmitted: true);
            return session;
        }

        private static async Task<JsonElement> ReadArguments(HttpResponseMessage response, CancellationToken cancellation)
        {
            await using var body = await response.Content.ReadAsStreamAsync(cancellation);
            using var output = new MemoryStream();
            byte[] chunk = new byte[8192];
            int n;
            while ((n = await body.ReadAsync(chunk, cancellation)) != 0)
            {
                if (output.Length + n > 1048576)
                    throw new ExecutionProblem("transmission-response-too-large");
                output.Write(chunk, 0, n);
            }

            using var json = JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            string? result = Result(json.RootElement);
            if (result != "success")
            {
                // A processed request answers "success" or an error string (RPC spec). Only that
                // explicit refusal proves nothing was added; any other reply may follow an add.
                bool rejected = !string.IsNullOrWhiteSpace(result) && !result.Trim().Equals("success", StringComparison.OrdinalIgnoreCase);
                throw new ExecutionProblem(rejected ? "transmission-rpc-failed" : "transmission-response-or-connection-invalid", definitelyNotSubmitted: rejected);
            }
            if (!json.RootElement.TryGetProperty("arguments", out var outputArguments) || outputArguments.ValueKind != JsonValueKind.Object)
                throw new ExecutionProblem("transmission-response-or-connection-invalid");
            return outputArguments.Clone();
        }

        /// <summary>The single string "result" of a response object; null when absent, repeated or of another type.</summary>
        private static string? Result(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            string? result = null;
            int count = 0;
            foreach (var property in root.EnumerateObject())
                if (property.NameEquals("result") && ++count == 1 && property.Value.ValueKind == JsonValueKind.String)
                    result = property.Value.GetString();
            return count == 1 ? result : null;
        }

        public async Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation)
        {
            var args = await Call(settings, "session-get", new { }, cancellation);
            if (!args.TryGetProperty("rpc-version", out var rpc) || rpc.ValueKind != JsonValueKind.Number || !rpc.TryGetInt32(out int version) || version is < 16 or > 17 || args.TryGetProperty("rpc-version-minimum", out var min) && (min.ValueKind != JsonValueKind.Number || !min.TryGetInt32(out int minimum) || minimum < 1 || minimum > version))
                throw new ExecutionProblem("transmission-version-unsupported");
            if (args.TryGetProperty("start-added-torrents", out var start) && start.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ExecutionProblem("transmission-response-or-connection-invalid");
            return new(version, start.ValueKind == JsonValueKind.True);
        }

        private static TorrentSubmission Parse(JsonElement row, bool duplicate)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt64(out long id) || id < 0 || !row.TryGetProperty("hashString", out var text) || text.ValueKind != JsonValueKind.String || text.GetString() is not { Length: 40 } hash || !hash.All(Uri.IsHexDigit))
                throw new ExecutionProblem("transmission-torrent-response-invalid");
            return new(id, hash.ToLowerInvariant(), duplicate);
        }

        public async Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation)
        {
            var args = await Call(settings, "torrent-get", new { ids = new[] { hash }, fields = new[] { "id", "hashString" } }, cancellation);
            if (!args.TryGetProperty("torrents", out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new ExecutionProblem("transmission-torrent-response-invalid");
            if (rows.GetArrayLength() == 0)
                return null;
            if (rows.GetArrayLength() != 1)
                throw new ExecutionProblem("transmission-torrent-response-invalid");
            var result = Parse(rows[0], true);
            if (result.Hash != hash)
                throw new ExecutionProblem("transmission-hash-mismatch");
            return result;
        }

        public async Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
        {
            var arguments = new Dictionary<string, object>
            {
                ["paused"] = settings.Paused ?? !session.StartAdded
            };
            if (payload.Metainfo is { } bytes)
                arguments["metainfo"] = Convert.ToBase64String(bytes);
            else
                arguments["filename"] = payload.Magnet!;
            if (settings.Directory is { Length: > 0 } path)
                arguments["download-dir"] = path;
            if (session.RpcVersion >= 17 && settings.Labels is { Length: > 0 })
                arguments["labels"] = settings.Labels;
            var args = await Call(settings, "torrent-add", arguments, cancellation);
            bool duplicate = args.TryGetProperty("torrent-duplicate", out var row);
            if (!duplicate && !args.TryGetProperty("torrent-added", out row))
                throw new ExecutionProblem("transmission-torrent-response-invalid");
            var result = Parse(row, duplicate);
            if (result.Hash != payload.Hash)
                throw new ExecutionProblem("transmission-hash-mismatch");
            if (!duplicate && session.RpcVersion == 16 && settings.Labels is { Length: > 0 })
            {
                // Only the newly created torrent can be labelled. Never change a duplicate.
                try
                {
                    await Call(settings, "torrent-set", new { ids = new[] { result.Hash }, labels = settings.Labels }, cancellation);
                }
                catch (Exception e) when (e is ExecutionProblem or OperationCanceledException)
                {
                    return result with
                    {
                        PostOptionsComplete = false
                    };
                }
            }

            return result;
        }
    }
}
