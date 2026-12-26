using System.Net;
using FlexGet.Api.Execution;
using Microsoft.Extensions.DependencyInjection;
using FlexGet.Api.Series;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    /// <summary>
    /// S9.1 Stage 8 browser journeys: hosts the built frontend against one synthetic installation
    /// for an external browser driver. Conditional: a no-op unless
    /// <c>FLEXGET_STAGE8_BROWSER_CONTROL</c> names a control directory. Every API request goes
    /// through the real application pipeline (authentication, antiforgery, authorization) of the
    /// in-process test server; nothing here is a mock of the API. Synthetic data only.
    /// <list type="bullet">
    /// <item>Missing: configured, no identity (scenario A).</item>
    /// <item>Fresh: registered, retained observations, a confirmed handoff and reservations, no history (scenario B).</item>
    /// <item>Incomplete: the unsupported sequence placeholder with a separate manual receipt classified S01E07 (scenario C).</item>
    /// <item>Legacy: an unsupported series with a genuinely supported episode row (scenario C, positive).</item>
    /// <item>Seed: a verified imported series.</item>
    /// </list>
    /// The driver asks for evidence changes made outside the browser through files in the
    /// control directory: <c>change-configuration</c> (a material change, scenario D/E),
    /// <c>open-certificate-change</c> (scenario G) and <c>stop</c>. Stage 8 final corrections:
    /// <c>overview-change-during-read</c> changes the configuration while the next overview is
    /// assembled and restores it before that reading ends (R1); <c>history-fail</c> and
    /// <c>history-restore</c> make the submission history read fail and succeed again (R4). <c>history-seed</c>
    /// stores one synthetic completed manual receipt for the submission history journey.
    /// </summary>
    [Fact]
    public async Task Stage8Browser_SyntheticInstallationHost()
    {
        if (Environment.GetEnvironmentVariable("FLEXGET_STAGE8_BROWSER_CONTROL") is not { Length: > 0 } control) return;
        var port = int.Parse(Environment.GetEnvironmentVariable("FLEXGET_STAGE8_BROWSER_PORT") ?? "5199", System.Globalization.CultureInfo.InvariantCulture);
        var dist = Environment.GetEnvironmentVariable("FLEXGET_STAGE8_BROWSER_DIST") ?? throw new InvalidOperationException("dist");
        await using var h = await RegistrationHarness("[Fresh, Incomplete, Seed, Legacy, Missing]", python: ["Seed", "Incomplete", "Legacy"],
            extraSql: "UPDATE series SET identified_by='sequence',begin_episode_id=901 WHERE id=3; INSERT INTO series_episodes VALUES(901,'1',0,2,'sequence',3);" +
                "INSERT INTO series_episodes VALUES(902,'S01E02',1,2,'ep',3);" +
                "INSERT INTO episode_releases VALUES(950,902,'720p hdtv h264',0,0,'Legacy.S01E02.720p.HDTV.x264-GRP','2020-01-01');");
        SeedRegistrationActivity(h, classifyHistoricalManual: true);
        Assert.Equal(HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        Grant(h);
        var historyFails = false;
        using var api = new HttpClient(h.Factory.Server.CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var host = builder.Build();
        var files = new PhysicalFileProvider(dist);
        host.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api")) { await next(context); return; }
            // A fixture failure of the history read only; the application is not involved.
            if (historyFails && context.Request.Path == "/api/execution/history") { context.Response.StatusCode = 503; return; }
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), context.Request.Path + context.Request.QueryString);
            if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                var body = new MemoryStream(); await context.Request.Body.CopyToAsync(body); body.Position = 0;
                request.Content = new StreamContent(body);
            }
            foreach (var header in context.Request.Headers.Where(x => !x.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)))
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            using var response = await api.SendAsync(request, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers).Where(x => !x.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)))
                context.Response.Headers[header.Key] = header.Value.ToArray();
            await response.Content.CopyToAsync(context.Response.Body);
        });
        host.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        host.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        // The single-page application answers every other path.
        host.Run(context => context.Response.SendFileAsync(files.GetFileInfo("index.html")));
        await host.StartAsync();
        File.WriteAllText(Path.Combine(control, "ready"), "ready");
        var deadline = DateTime.UtcNow.AddMinutes(40);
        while (DateTime.UtcNow < deadline && !File.Exists(Path.Combine(control, "stop")))
        {
            foreach (var command in Directory.GetFiles(control, "*.command"))
            {
                switch (Path.GetFileNameWithoutExtension(command))
                {
                    case "change-configuration": ChangeConfiguration(h); break;
                    // Stored only when the submission history journey begins, so that the earlier
                    // baseline journeys see the installation exactly as before.
                    case "history-seed":
                        h.Factory.Services.GetRequiredService<IExecutionHistoryStore>().Save(h.Owner, new ExecutionRecord("exec-" + new string('d', 32), "Manual add",
            "src-" + new string('e', 16), "execute", "completed", DateTimeOffset.Parse("2026-01-20T10:00:00Z"), DateTimeOffset.Parse("2026-01-20T10:00:01Z"),
            [new ExecutionEntry("E1", "Synthetic.Browser.Receipt.1080p", "accepted", "submitted", "transmission-confirmed", new string('f', 40), 9, 1)], Origin: "manual")); break;
                    case "history-fail": historyFails = true; break;
                    case "history-restore": historyFails = false; break;
                    case "overview-change-during-read":
                        var overview = h.Factory.Services.GetRequiredService<NativeSeriesOverview>();
                        var yaml = File.ReadAllText(h.Fixture.YamlPath);
                        overview.ObserveOverview = stage =>
                        {
                            if (stage == "configuration-read") File.AppendAllText(h.Fixture.YamlPath, "\n# changed while the overview was read\n");
                            if (stage != "references-described") return;
                            File.WriteAllText(h.Fixture.YamlPath, yaml);
                            overview.ObserveOverview = null;
                        };
                        break;
                }
                File.Delete(command);
                File.WriteAllText(command + ".done", "done");
            }
            await Task.Delay(200);
        }
        await host.StopAsync();
    }
}
