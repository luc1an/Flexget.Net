using System.Threading.Channels;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.OpenTelemetry;

namespace FlexGet.Api.Observability;

internal sealed class TelemetryLogSink : ILogEventSink, IDisposable
{
    private readonly Channel<LogEvent> queue;
    private readonly TelemetryPrivacy privacy;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task worker;
    private long dropped, failures;
    private int disposed;
    internal long Dropped => Interlocked.Read(ref dropped);
    internal long Failures => Interlocked.Read(ref failures);
    internal int Buffered => queue.Reader.Count;

    internal TelemetryLogSink(TelemetrySettings settings, TelemetryPrivacy privacy)
    {
        this.privacy = privacy;
        queue = Channel.CreateBounded<LogEvent>(new BoundedChannelOptions(settings.QueueCapacity)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        // The sink's audit mode has no hidden batch/retry queue. Only this bounded
        // worker calls its synchronous network exporter; requests never do.
        var resource = settings.ResourceAttributes();
        if (settings.Instance is { } instance) resource["service.instance.id"] = instance;
        var exporter = new LoggerConfiguration().MinimumLevel.Verbose().AuditTo.OpenTelemetry(options =>
        {
            options.Endpoint = null;
            options.LogsEndpoint = new Uri(settings.Endpoint!, "v1/logs").AbsoluteUri;
            options.Protocol = OtlpProtocol.HttpProtobuf;
            options.ResourceAttributes = resource;
            options.IncludedData = IncludedData.TraceIdField | IncludedData.SpanIdField;
            options.HttpMessageHandler = new TelemetryTransport(settings, stopping.Token);
            if (settings.ApiKey is { } key) options.Headers["x-otlp-api-key"] = key;
            options.OnBeginSuppressInstrumentation = OpenTelemetry.SuppressInstrumentationScope.Begin;
        }).CreateLogger();
        worker = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in queue.Reader.ReadAllAsync(stopping.Token).ConfigureAwait(false))
                {
                    try { exporter.Write(item); }
                    catch (Exception) { Interlocked.Increment(ref failures); } // No exporter error/secret feedback loop.
                }
            }
            catch (OperationCanceledException) { }
            finally { try { exporter.Dispose(); } catch (Exception) { Interlocked.Increment(ref failures); } }
        });
    }
    public void Emit(LogEvent logEvent)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (!queue.Writer.TryWrite(privacy.Project(logEvent))) Interlocked.Increment(ref dropped);
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        queue.Writer.TryComplete();
        stopping.Cancel();
        // Drop queued diagnostics at shutdown. Never hold execution ownership or
        // host disposal while trying to drain a dead collector.
        worker.Wait(TimeSpan.FromSeconds(1));
        if (worker.IsCompleted) stopping.Dispose();
    }
}
