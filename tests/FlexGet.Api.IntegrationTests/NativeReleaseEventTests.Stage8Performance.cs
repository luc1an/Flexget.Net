using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    /// <summary>
    /// S9.1 Stage 8 measurement of the management workspace reads over HTTP on the synthetic R4
    /// installation: the overview (first page, a filter, a search, a later page, with
    /// qualification) and the detail reads of a native-born, an imported and an unsupported
    /// series. Conditional: a no-op unless <c>FLEXGET_HISTORICAL_PERF_OUT</c> is set.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    public async Task Stage8Performance_ManagementWorkspaceMeasurement(int retained)
    {
        if (Environment.GetEnvironmentVariable(PerformanceOutput) is not { Length: > 0 } output) return;
        var (h, python, _, ids) = await PerformanceInstallation(retained);
        await using var __ = h;
        Grant(h);
        var imported = h.Store.ResolveSeries(h.Owner, python[0])!.Id;
        var sequence = h.Store.ResolveSeries(h.Owner, "Seq001")!.Id;
        var results = new List<object>();
        var Measure = Measurer(retained, results);
        string Get(string path)
        {
            using var response = h.Client.GetAsync(path).GetAwaiter().GetResult();
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var summary = (int)response.StatusCode + " bytes=" + text.Length;
            if (response.IsSuccessStatusCode && text.StartsWith('{'))
            {
                var root = JsonDocument.Parse(text).RootElement;
                if (root.TryGetProperty("total", out var total)) summary += " total=" + total + " filtered=" + root.GetProperty("filtered");
                if (root.TryGetProperty("summary", out var s)) summary += " " + s.GetRawText();
            }
            else summary += " " + (text.Length > 80 ? text[..80] : text);
            return summary;
        }
        for (int repeat = 0; repeat < 2; repeat++)
        {
            Measure("stage8-capabilities", () => Get("/api/management/native-series/capabilities"));
            Measure("stage8-overview-first-page", () => Get(References + "?page=1&perPage=25"));
            Measure("stage8-overview-filter-inapplicable", () => Get(References + "?page=1&perPage=25&filter=inapplicable-reference"));
            Measure("stage8-overview-filter-evidence-unavailable", () => Get(References + "?page=1&perPage=25&filter=evidence-unavailable"));
            Measure("stage8-overview-search", () => Get(References + "?page=1&perPage=25&query=py01"));
            Measure("stage8-overview-page-3", () => Get(References + "?page=3&perPage=25&filter=all"));
            Measure("stage8-overview-qualification", () => Get(References + "?page=1&perPage=25&qualification=true"));
            Measure("stage8-detail-evidence-baseline", () => Get($"/api/management/native-series/{ids[0]}/evidence"));
            Measure("stage8-detail-reference-baseline", () => Get($"/api/management/native-series/{ids[0]}/reference"));
            Measure("stage8-detail-evidence-imported", () => Get($"/api/management/native-series/{imported}/evidence"));
            Measure("stage8-detail-evidence-unsupported", () => Get($"/api/management/native-series/{sequence}/evidence"));
            Measure("stage8-detail-representation-unsupported", () => Get($"/api/management/historical-reconciliation/{sequence}/representation"));
        }
        await File.AppendAllTextAsync(output, string.Join('\n', results.Select(r => JsonSerializer.Serialize(r))) + "\n");
    }
}
