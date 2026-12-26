using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FlexGet.AppHost;
using FlexGet.Development;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

[Collection(ChildApiProcessCollection.Name)]
public sealed class ObservabilityIsolationTests
{
    [Theory]
    [InlineData("approved", true)]
    [InlineData("mismatched", false)]
    [InlineData("missing", false)]
    [InlineData("disabled", false)]
    [InlineData("malformed", false)]
    [InlineData("unsafe-sdk", false)]
    public async Task ActualIsolatedApiExportsOnlyToItsPrivateApprovedDashboard(string mode, bool export)
    {
        await using var collector = await OtlpTestCollector.Start();
        var repository = Path.Combine(Path.GetTempPath(), "flexget-otel-isolation-" + Guid.NewGuid().ToString("N"));
        using var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var development = DevelopmentEnvironment.Create(Path.Combine(repository, "tools", "FlexGet.AppHost"), new Dictionary<string, string?>
        {
            ["FLEXGET_ASPIRE_API_PORT"] = port.ToString(), ["FLEXGET_ASPIRE_WEB_PORT"] = port == 5183 ? "5184" : "5183",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://inherited-production.invalid/"
        });
        Assert.Equal("", development.ApiEnvironment["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        AspireProcessTests.Provision(development);
        if (mode != "missing") DevelopmentTelemetry.Approve(development.Root, mode == "disabled" ? null : collector.Endpoint.AbsoluteUri);
        if (mode == "malformed") File.WriteAllText(Path.Combine(development.Root, ".dashboard-telemetry.json"), "{ invalid");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = development.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(ObservabilityIsolationTests).Assembly.Location); start.ArgumentList.Add("--aspire-api");
        foreach (var name in start.Environment.Keys.ToArray())
        {
            bool reject;
            try { DevelopmentConfiguration.RejectInherited(name, start.Environment[name]); reject = false; }
            catch (InvalidOperationException) { reject = true; }
            if (reject || name.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("FLEXGET_", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(name);
        }
        foreach (var pair in development.ApiEnvironment) start.Environment[pair.Key] = pair.Value;
        start.Environment["DOTNET_ENVIRONMENT"] = "Development"; start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = mode == "mismatched" ? "https://unapproved.invalid/" : collector.Endpoint.AbsoluteUri;
        start.Environment["OTEL_SERVICE_NAME"] = "SERVICE_SECRET";
        start.Environment["OTEL_RESOURCE_ATTRIBUTES"] = "host.name=HOST_SECRET,service.instance.id=api-abcdefgh";
        if (mode == "unsafe-sdk")
        {
            start.Environment["OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY"] = "disk";
            start.Environment["OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_DIRECTORY_PATH"] = Path.Combine(repository, "must-not-create");
        }
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri("http://localhost:" + port), Timeout = TimeSpan.FromSeconds(2) };
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                if (child.HasExited) throw new InvalidOperationException(await output + await error);
                try { using var ready = await client.GetAsync("/healthz"); if (ready.IsSuccessStatusCode) break; }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(30)); await Task.Delay(50);
            }
            using var rejected = await client.PostAsync("/api/auth/login?token=QUERY_SECRET", null);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            if (export)
            {
                elapsed.Restart();
                while (!new[] { "traces", "metrics", "logs" }.All(signal => collector.Payloads.Any(item => item.Signal == signal)))
                { Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15)); await Task.Delay(50); }
                var text = string.Join("", collector.Payloads.Select(payload => Encoding.UTF8.GetString(payload.Body)));
                Assert.DoesNotContain("SERVICE_SECRET", text); Assert.DoesNotContain("HOST_SECRET", text); Assert.DoesNotContain("QUERY_SECRET", text);
                Assert.DoesNotContain(File.ReadAllText(development.PasswordFile), text);
            }
            else { await Task.Delay(600); Assert.Empty(collector.Payloads); }
            Assert.False(Directory.Exists(Path.Combine(repository, "must-not-create")));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            // Windows may release a terminated child's SQLite handles just after
            // the process signal. Retry only this test's private temporary tree.
            var cleanup = Stopwatch.StartNew();
            while (true)
            {
                try { Directory.Delete(repository, recursive: true); break; }
                catch (IOException) when (cleanup.Elapsed < TimeSpan.FromSeconds(3)) { await Task.Delay(50); }
            }
        }
    }
}
