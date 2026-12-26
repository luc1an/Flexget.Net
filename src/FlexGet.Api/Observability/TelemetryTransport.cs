namespace FlexGet.Api.Observability;

internal sealed class TelemetryTransport(TelemetrySettings settings, CancellationToken stopping = default) : DelegatingHandler(
    new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ActivityHeadersPropagator = null, ConnectTimeout = TimeSpan.FromMilliseconds(settings.TimeoutMs) })
{
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        SendAsync(request, cancellationToken).ConfigureAwait(false).GetAwaiter().GetResult();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Last boundary: the destination cannot be redirected by SDK environment
        // variables, redirects, proxy variables, or a different signal endpoint.
        if (settings.Endpoint is null || request.RequestUri is not { } uri || uri.GetLeftPart(UriPartial.Authority) != settings.Endpoint.GetLeftPart(UriPartial.Authority) ||
            uri.AbsolutePath is not ("/v1/traces" or "/v1/metrics" or "/v1/logs") || uri.Query.Length != 0)
            throw new HttpRequestException("telemetry-destination-rejected");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        timeout.CancelAfter(settings.TimeoutMs);
        var response = await base.SendAsync(request, timeout.Token).ConfigureAwait(false);
        try
        {
            await response.Content.LoadIntoBufferAsync(1024, timeout.Token).ConfigureAwait(false);
            return response;
        }
        catch { response.Dispose(); throw; }
    }
}
