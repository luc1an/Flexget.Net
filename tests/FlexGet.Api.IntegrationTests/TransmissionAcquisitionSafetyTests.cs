using System.Net;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S4A-01: what Transmission answers to a torrent-add decides whether the durable reservations
/// of the acquisition may be released. These run the real RPC client over a fake daemon, the
/// submission service and the ledger, which is closed and opened again as a restart would.
/// </summary>
public sealed class TransmissionAcquisitionSafetyTests : IDisposable
{
    private const string Owner = "owner";
    private const string Rejection = "{\"result\":\"invalid or corrupt torrent file\",\"arguments\":{}}";
    private const string Added = "{\"result\":\"success\",\"arguments\":{\"torrent-added\":{\"id\":7,\"hashString\":\"{hash}\"}}}";
    private const string Duplicate = "{\"result\":\"success\",\"arguments\":{\"torrent-duplicate\":{\"id\":7,\"hashString\":\"{hash}\"}}}";

    /// <summary>The fake daemon. Each RPC call gets its own handler, as the client disposes it.</summary>
    private sealed class Handler(TransmissionAcquisitionSafetyTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            switch (body.RootElement.GetProperty("method").GetString())
            {
                case "session-get": return Reply("{\"result\":\"success\",\"arguments\":{\"rpc-version\":17,\"start-added-torrents\":true}}");
                case "torrent-get": return Reply("{\"result\":\"success\",\"arguments\":{\"torrents\":[]}}");
                case "torrent-add":
                    test.adds++;
                    var hash = body.RootElement.GetProperty("arguments").GetProperty("filename").GetString()![^40..];
                    return await test.onAdd(hash, cancellation);
                default: throw new InvalidOperationException("unexpected-rpc");
            }
        }
    }

    /// <summary>A body that ends with the connection, part way through.</summary>
    private sealed class Interrupted : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync("{\"result\":\"succ"u8.ToArray());
            throw new IOException("connection-reset");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private readonly string folder = Path.Combine(Path.GetTempPath(), "flexget-s4b1-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration configuration;
    private CancellationTokenSource cancellation = new();
    private ExecutionHistoryStore store;
    private int adds;
    private Func<string, CancellationToken, Task<HttpResponseMessage>> onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));

    public TransmissionAcquisitionSafetyTests()
    {
        Directory.CreateDirectory(folder);
        configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FLEXGET_EXECUTION_DB"] = Ledger,
            ["FLEXGET_STATE_DB"] = Path.Combine(folder, "state.sqlite"),
            ["FLEXGET_TRANSMISSION_ENABLED"] = "true",
            ["FLEXGET_TRANSMISSION_RPC_URL"] = "http://127.0.0.1:9091/transmission/rpc"
        }).Build();
        store = new(configuration);
    }

    public void Dispose()
    {
        store.Dispose();
        cancellation.Dispose();
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    private string Ledger => Path.Combine(folder, "executions.sqlite");
    private TransmissionSettings Settings => TransmissionSettings.Read(configuration) with { TimeoutSeconds = 1 };
    private TransmissionClient Client => new(() => new Handler(this));

    private static HttpResponseMessage Reply(string body, string hash = "") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body.Replace("{hash}", hash, StringComparison.Ordinal), Encoding.UTF8, "application/json") };

    private static string Hash(string execution) => Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(execution)));

    private void Reopen()
    {
        store.Dispose();
        store = new(configuration);
        // A new process: a cancellation of the last one is not carried over.
        cancellation.Dispose();
        cancellation = new();
    }

    /// <summary>One acquisition of one episode under its own execution; the torrent hash is given or derived.</summary>
    private ExecutionEntry Submit(string execution, string episode, string? hash = null, string origin = "task")
    {
        hash ??= Hash(execution);
        var record = new ExecutionRecord(execution, "fixture_task", "src", "execute", "running", DateTimeOffset.UtcNow, null,
            [new("E1", "Show " + episode, "accepted", "acquiring", "fixture", hash)], Origin: origin,
            ReconciliationTarget: origin == "manual" ? store.Identity(Settings.Endpoint.AbsoluteUri) : null);
        store.Save(Owner, record);
        string[] keys = [store.Identity("endpoint:episode:show:" + episode)];
        var service = new TransmissionSubmissionService(Client, store, configuration);
        var settings = Settings;
        // Off the test's synchronization context: the service blocks on the asynchronous client.
        return Task.Run(() => service.Submit(Owner, record, 0, TorrentMetainfo.Magnet("magnet:?xt=urn:btih:" + hash), settings, keys,
            () => { }, cancellation.Token, null, new ReleaseIdentity("Show", "Show", episode, "1080p", 0, ReleaseIdentity.Digest(execution)))).GetAwaiter().GetResult();
    }

    private string[] Reservations()
    {
        using var db = new SqliteConnection($"Data Source={Ledger};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT identity,execution_id,entry_id,hash,endpoint FROM submission_reservations ORDER BY rowid";
        using var row = command.ExecuteReader();
        var rows = new List<string>();
        while (row.Read()) rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
        return [.. rows];
    }

    private string State(string execution) => Assert.Single(store.SubmissionIntents(Owner), i => i.ExecutionId == execution).State;

    /// <summary>
    /// The acquisition that may have been added stays uncertain and reserved, through a restart,
    /// and neither another release of its episode nor the same torrent can be acquired again.
    /// </summary>
    private void AssertUncertainAndProtected(ExecutionEntry entry, string reason)
    {
        Assert.Equal(("reconciliation-required", reason), (entry.Status, entry.Reason));
        Assert.Equal("uncertain", State("first"));
        var held = Reservations();
        Assert.Equal(2, held.Length);

        Reopen();
        var receipt = store.Get(Owner, "first")!.Entries[0];
        Assert.Equal(("reconciliation-required", reason), (receipt.Status, receipt.Reason));
        Assert.Equal("uncertain", State("first"));
        Assert.Equal(held, Reservations());

        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        // Another release of the episode, by task; the same torrent for another episode, by hand.
        Assert.Equal("native-receipt-present", Submit("other-release", "S01E01").Status);
        Assert.Equal("native-receipt-present", Submit("same-torrent", "S09E09", Hash("first"), origin: "manual").Status);
        Assert.Equal(1, adds);
        Assert.Equal(held, Reservations());
        Assert.Equal("uncertain", State("first"));
    }

    [Theory]
    // The audit's reproductions: a null and an empty result after the add was sent.
    [InlineData("{\"result\":null,\"arguments\":{}}")]
    [InlineData("{\"result\":\"\",\"arguments\":{}}")]
    [InlineData("{\"result\":\"   \",\"arguments\":{}}")]
    // A missing, mistyped, repeated or near-miss result.
    [InlineData("{\"arguments\":{}}")]
    [InlineData("{}")]
    [InlineData("{\"result\":42,\"arguments\":{}}")]
    [InlineData("{\"result\":false,\"arguments\":{}}")]
    [InlineData("{\"result\":[\"success\"],\"arguments\":{}}")]
    [InlineData("{\"result\":{\"error\":\"x\"},\"arguments\":{}}")]
    [InlineData("{\"result\":\"Success\",\"arguments\":{}}")]
    [InlineData("{\"result\":\"failed\",\"result\":\"success\",\"arguments\":{}}")]
    // Not a response object at all.
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"success\"")]
    [InlineData("")]
    [InlineData("<html>gateway</html>")]
    [InlineData("{\"result\":\"success\"")]
    // A success whose torrent cannot be read.
    [InlineData("{\"result\":\"success\"}")]
    [InlineData("{\"result\":\"success\",\"arguments\":[]}")]
    [InlineData("{\"result\":\"success\",\"arguments\":{}}")]
    [InlineData("{\"result\":\"success\",\"arguments\":{\"torrent-added\":null}}")]
    [InlineData("{\"result\":\"success\",\"arguments\":{\"torrent-added\":{\"id\":\"7\",\"hashString\":\"{hash}\"}}}")]
    [InlineData("{\"result\":\"success\",\"arguments\":{\"torrent-added\":{\"id\":7}}}")]
    [InlineData("{\"result\":\"success\",\"arguments\":{\"torrent-added\":{\"id\":7,\"hashString\":\"0000000000000000000000000000000000000000\"}}}")]
    public void AnAmbiguousAddReplyKeepsTheAcquisitionReserved(string body)
    {
        onAdd = (hash, _) => Task.FromResult(Reply(body, hash));
        var entry = Submit("first", "S01E01");
        Assert.NotEqual("transmission-rpc-failed", entry.Reason);
        AssertUncertainAndProtected(entry, entry.Reason);
    }

    [Theory]
    [InlineData("http-500", "transmission-http-failed")]
    [InlineData("http-502", "transmission-http-failed")]
    [InlineData("interrupted", "transmission-response-or-connection-invalid")]
    [InlineData("connection-reset", "transmission-response-or-connection-invalid")]
    [InlineData("timeout", "transmission-timeout")]
    [InlineData("cancelled", "execution-cancelled")]
    public void AFaultAfterTheAddWasSentKeepsTheAcquisitionReserved(string fault, string reason)
    {
        onAdd = async (_, token) =>
        {
            switch (fault)
            {
                case "http-500": return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                case "http-502": return new HttpResponseMessage(HttpStatusCode.BadGateway);
                case "interrupted": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new Interrupted() };
                case "connection-reset": throw new HttpRequestException("connection-reset");
                case "cancelled": await cancellation.CancelAsync(); break;
            }
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };
        var entry = Submit("first", "S01E01");
        Assert.Equal(1, adds);
        AssertUncertainAndProtected(entry, reason);
    }

    [Fact]
    public async Task ReconciliationThatFindsNoTorrentLeavesTheAmbiguousAddUncertain()
    {
        onAdd = (_, _) => Task.FromResult(Reply("{\"result\":null,\"arguments\":{}}"));
        Submit("first", "S01E01", origin: "manual");
        store.Save(Owner, store.Get(Owner, "first")! with { Status = "reconciliation-required", FinishedAt = DateTimeOffset.UtcNow });
        var held = Reservations();

        // The daemon's torrent-get answers no torrents: absence alone proves nothing.
        var record = await new ExecutionReconciliationService(new ImportedSources(configuration), configuration, Client, store,
            new ExecutionGate(), new NativeStateStore(configuration, TimeProvider.System)).Reconcile(Owner, "first", default);
        Assert.Equal("reconciliation-required", record.Entries[0].Status);
        Assert.Equal("uncertain", State("first"));
        Assert.Equal(held, Reservations());
        Assert.Equal(1, adds);
    }

    [Theory]
    // An explicit refusal by the daemon, and refusals before the request is handled at all.
    [InlineData(Rejection, 200, "transmission-rpc-failed")]
    [InlineData("{\"result\":\"download directory path is not absolute\"}", 200, "transmission-rpc-failed")]
    [InlineData("", 401, "transmission-authentication-failed")]
    [InlineData("", 403, "transmission-access-denied")]
    public void AnExplicitRefusalReleasesOnlyItsOwnReservations(string body, int status, string reason)
    {
        // Unrelated acquisitions: one handed off, one left uncertain.
        Assert.Equal("submitted", Submit("unrelated-added", "S01E02").Status);
        onAdd = (_, _) => Task.FromResult(Reply("{\"result\":null}"));
        Assert.Equal("reconciliation-required", Submit("unrelated-uncertain", "S01E03").Status);
        var unrelated = Reservations();
        Assert.Equal(4, unrelated.Length);

        onAdd = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        var entry = Submit("refused", "S01E01");
        Assert.Equal(("failed", reason), (entry.Status, entry.Reason));
        Assert.Equal("not-submitted", State("refused"));
        Assert.Equal(unrelated, Reservations());

        Reopen();
        Assert.Equal(unrelated, Reservations());
        Assert.Equal(("handed-off", "uncertain"), (State("unrelated-added"), State("unrelated-uncertain")));
        // What was refused may be acquired again; what was not is still held.
        onAdd = (hash, _) => Task.FromResult(Reply(Added, hash));
        Assert.Equal("submitted", Submit("retry", "S01E01", Hash("refused")).Status);
        Assert.Equal("native-receipt-present", Submit("again", "S01E03").Status);
        Assert.Equal(4, adds);
    }

    [Theory]
    [InlineData(Added, "submitted", "transmission-confirmed")]
    [InlineData(Duplicate, "already-present", "transmission-confirmed")]
    public void AConfirmedHandoffIsRecordedAndHeld(string body, string status, string reason)
    {
        onAdd = (hash, _) => Task.FromResult(Reply(body, hash));
        var entry = Submit("first", "S01E01");
        Assert.Equal((status, reason, 7L), (entry.Status, entry.Reason, entry.TorrentId));
        Assert.Equal("handed-off", State("first"));
        var held = Reservations();
        Assert.Equal(2, held.Length);
        Reopen();
        Assert.Equal("native-receipt-present", Submit("other-release", "S01E01").Status);
        Assert.Equal(held, Reservations());
        Assert.Equal(1, adds);
    }
}
