using System.Security.Cryptography;
using System.Text;
using FlexGet.Api.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class SubmissionHistoryBrowserTests
{
    /// <summary>
    /// Submission history browser verification: hosts the built frontend against one synthetic
    /// installation whose history is shaped like the confirmed production answer (18 manual
    /// receipts with prefixed source identifiers, 5 scheduled receipts with one configuration
    /// digest, 100 entries and notification outcomes each). Conditional: a no-op unless
    /// <c>FLEXGET_SUBMISSION_BROWSER_CONTROL</c> names a control directory. Every API request goes
    /// through the real application pipeline of the in-process test server. The control command
    /// <c>add-unreadable</c> stores one receipt with an unsupported source generation, to show the
    /// partial presentation; <c>stop</c> ends the host. Synthetic data only.
    /// </summary>
    [Fact]
    public async Task SubmissionHistoryBrowser_MixedReceiptHost()
    {
        if (Environment.GetEnvironmentVariable("FLEXGET_SUBMISSION_BROWSER_CONTROL") is not { Length: > 0 } control) return;
        var port = int.Parse(Environment.GetEnvironmentVariable("FLEXGET_SUBMISSION_BROWSER_PORT") ?? "5198", System.Globalization.CultureInfo.InvariantCulture);
        var dist = Environment.GetEnvironmentVariable("FLEXGET_SUBMISSION_BROWSER_DIST") ?? throw new InvalidOperationException("dist");
        using var fixture = new ApiFixture();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("FLEXGET_EXECUTION_DB", Path.Combine(fixture.DirectoryPath, "executions.sqlite"));
            b.UseSetting("FLEXGET_STATE_DB", Path.Combine(fixture.DirectoryPath, "state.sqlite"));
        });
        using (await SeriesEndpointTests.Login(factory)) { }
        string owner;
        using (var scope = factory.Services.CreateScope())
            owner = (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin"))!.Id;
        var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
        string Hex(string seed, int length) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..length];
        var digest = Hex("synthetic-configuration", 64);
        var start = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 18; i++)
        {
            bool movie = i % 2 == 0;
            var manual = new ManualSubmissionMetadata(movie ? "Movie" : "SeriesEpisode", movie ? "Movie" : "SeriesEpisode",
                movie ? $"Synthetic Film {i}" : "Synthetic Show", movie ? null : "Synthetic Show", movie ? null : 1, movie ? null : i + 1,
                movie ? 2021 : null, "1080p webdl", "high", movie ? "movie-title-and-year-pattern" : "native-series-parser-match",
                movie ? "Movies" : "Series", false, "torrent-metadata");
            var entry = new ExecutionEntry("E1", movie ? $"Synthetic.Film.{i}.2021.1080p.WEB-DL" : $"Synthetic.Show.S01E{i + 1:00}.1080p.WEB-DL",
                "accepted", "submitted", "transmission-confirmed", Hex("hash" + i, 40), 10 + i, 1,
                ["input:manual", "classification:" + (movie ? "Movie" : "SeriesEpisode")], manual);
            store.Save(owner, new ExecutionRecord("exec-" + Hex("manual" + i, 32), "Manual add", "src-" + Hex("source" + i, 16),
                "execute", "completed", start.AddHours(i), start.AddHours(i).AddMinutes(1), [entry], Origin: "manual"));
        }
        for (int i = 0; i < 5; i++)
        {
            // The submitted entries follow rejected candidates: the card is titled by a submission.
            var entries = Enumerable.Range(1, 100).Select(n => n is 3 or 4
                ? new ExecutionEntry("E" + n, $"Synthetic.Feed.Release.{i}.{n}.1080p", "accepted", "submitted", "transmission-confirmed",
                    Hex($"feed{i}.{n}", 40), 100 + i * 10 + n, 1, ["series:accepted"])
                : new ExecutionEntry("E" + n, $"Synthetic.Feed.Release.{i}.{n}.720p", "rejected", "filtered-out", "series-not-configured",
                    null, null, 0, ["series:rejected"])).ToArray();
            NotificationDelivery[] notifications =
            [
                new("entries.0", "email", "delivered", EntryId: "E3"),
                new("entries.1", "email", "delivered", EntryId: "E4"),
                new("task.0", "email", "failed", "notification-delivery-failed"),
            ];
            store.Save(owner, new ExecutionRecord("exec-" + Hex("scheduled" + i, 32), "synthetic_series_task", digest,
                "execute", "completed", start.AddDays(20 + i), start.AddDays(20 + i).AddMinutes(2), entries, Notifications: notifications));
        }

        // A scheduled movie run in which every candidate stayed undecided: no submission activity.
        store.Save(owner, new ExecutionRecord("exec-" + Hex("scheduled-blocked", 32), "synthetic_movie_task", digest, "execute", "completed",
            start.AddDays(26), start.AddDays(26).AddMinutes(1), [.. Enumerable.Range(1, 100).Select(n => new ExecutionEntry("E" + n,
                $"Synthetic.Blocked.Movie.{n}.1080p", "undecided", "blocked", "no-accepting-rule"))]));

        using var api = new HttpClient(factory.Server.CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var host = builder.Build();
        var files = new PhysicalFileProvider(dist);
        host.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api")) { await next(context); return; }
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
        host.Run(context => context.Response.SendFileAsync(files.GetFileInfo("index.html")));
        await host.StartAsync();
        File.WriteAllText(Path.Combine(control, "ready"), "ready");
        var deadline = DateTime.UtcNow.AddMinutes(20);
        while (DateTime.UtcNow < deadline && !File.Exists(Path.Combine(control, "stop")))
        {
            foreach (var command in Directory.GetFiles(control, "*.command"))
            {
                if (Path.GetFileNameWithoutExtension(command) == "add-unreadable")
                    store.Save(owner, new ExecutionRecord("exec-" + Hex("unreadable", 32), "synthetic_series_task", "sha256:" + digest,
                        "execute", "completed", start.AddDays(30), start.AddDays(30).AddMinutes(1),
                        [new ExecutionEntry("E1", "Synthetic.Unreadable.Release", "accepted", "submitted", "transmission-confirmed")]));
                File.Delete(command);
                File.WriteAllText(command + ".done", "done");
            }
            await Task.Delay(200);
        }
        await host.StopAsync();
    }
}
