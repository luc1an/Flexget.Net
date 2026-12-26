using System.Collections.Concurrent;
using System.Text;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlexGet.Api.IntegrationTests;

// Real HTTP/protobuf OTLP receiver. No application middleware or configuration.
internal sealed class OtlpTestCollector : IAsyncDisposable
{
    private readonly WebApplication app;
    internal Uri Endpoint { get; }
    internal ConcurrentQueue<(string Signal, byte[] Body)> Payloads { get; } = new();
    internal ConcurrentQueue<bool> PropagationHeaders { get; } = new();
    internal bool Slow { get; set; }
    internal int Requests;
    private OtlpTestCollector(WebApplication app, Uri endpoint) { this.app = app; Endpoint = endpoint; }
    internal static async Task<OtlpTestCollector> Start()
    {
        var builder = WebApplication.CreateEmptyBuilder(new() { EnvironmentName = "Production" });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRouting();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        OtlpTestCollector? collector = null;
        app.MapPost("/v1/{signal}", async (HttpContext context) =>
        {
            using var memory = new MemoryStream();
            await context.Request.Body.CopyToAsync(memory);
            collector!.Payloads.Enqueue((context.Request.RouteValues["signal"]!.ToString()!, memory.ToArray()));
            Interlocked.Increment(ref collector.Requests);
            collector.PropagationHeaders.Enqueue(context.Request.Headers.ContainsKey("traceparent") || context.Request.Headers.ContainsKey("baggage"));
            context.Response.ContentType = "application/x-protobuf";
            if (collector.Slow)
            {
                await context.Response.StartAsync(); // Exercise a stalled response body, not only connect timeout.
                try { await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted); } catch (OperationCanceledException) { }
            }
            await context.Response.CompleteAsync();
        }).DisableHttpMetrics();
        await app.StartAsync();
        collector = new(app, new Uri(app.Urls.Single().TrimEnd('/') + "/"));
        return collector;
    }
    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}

// Decode the actual OTLP wire fields (protobuf wire tags), not JSON renderings of
// configuration objects. Field numbers come from the OTLP v1 protobuf schemas.
internal static class OtlpWire
{
    internal sealed record Field(int Number, byte[] Data, ulong NumberValue = 0)
    { internal string Text => Encoding.UTF8.GetString(Data); }
    internal static List<Field> Fields(byte[] body)
    {
        var result = new List<Field>();
        using var input = new CodedInputStream(body);
        while (input.ReadTag() is var tag && tag != 0)
        {
            var number = WireFormat.GetTagFieldNumber(tag);
            switch (WireFormat.GetTagWireType(tag))
            {
                case WireFormat.WireType.LengthDelimited: result.Add(new(number, input.ReadBytes().ToByteArray())); break;
                case WireFormat.WireType.Varint: result.Add(new(number, [], input.ReadUInt64())); break;
                case WireFormat.WireType.Fixed64: result.Add(new(number, [], input.ReadFixed64())); break;
                case WireFormat.WireType.Fixed32: result.Add(new(number, [], input.ReadFixed32())); break;
                default: input.SkipLastField(); break;
            }
        }
        return result;
    }
    internal static IEnumerable<byte[]> Children(byte[] body, int field) => Fields(body).Where(item => item.Number == field).Select(item => item.Data);
    internal static IEnumerable<byte[]> Records(IEnumerable<(string Signal, byte[] Body)> payloads, string signal) =>
        payloads.Where(item => item.Signal == signal).SelectMany(item => Children(item.Body, 1)).SelectMany(resource => Children(resource, 2)).SelectMany(scope => Children(scope, 2));
    internal static Dictionary<string, string> Attributes(byte[] body, int field) => Children(body, field).Select(Fields).ToDictionary(
        pair => pair.Single(item => item.Number == 1).Text,
        pair => Fields(pair.Single(item => item.Number == 2).Data).FirstOrDefault()?.Text ?? "");
}
