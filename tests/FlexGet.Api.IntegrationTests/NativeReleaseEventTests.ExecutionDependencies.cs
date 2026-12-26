using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using FlexGet.Api.Operations;
using FlexGet.Api.Configuration;
using FlexGet.Notifications;
using FlexGet.TemplateCompiler;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Shared fake transports, private media mounts and real execution helpers.</summary>
    public sealed partial class NativeReleaseEventTests
    {
        /// <summary>A notification service that answers as the test says.</summary>
        private sealed class Notifier : INotificationTransportFactory, INotificationTransport
        {
            public int Calls;
            public NotificationStatus Status = NotificationStatus.Delivered;
            public string Mechanism => "email";
            public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration) => new(this, NotificationStatus.Delivered);
            public Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
            {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(new NotificationTransportResult(Status));
            }
        }

        /// <summary>A torrent source with real metainfo, one torrent per address, so content can be inspected.</summary>
        private sealed class Metainfo : ITorrentAcquirer
        {
            public int Calls;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                Interlocked.Increment(ref Calls);
                return TorrentMetainfo.Parse(TransmissionTests.Metainfo("R" + Sha(url)[..12] + ".mkv"));
            }
        }

        /// <summary>A disposable media folder standing for the NAS mount.</summary>
        private sealed class Media : IDisposable
        {
            public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flexget-media-" + Guid.NewGuid().ToString("N")[..12]);
            public Media() { Directory.CreateDirectory(Path); File.WriteAllText(System.IO.Path.Combine(Path, "Show.S01E05.720p.mkv"), ""); }
            public string Mapping => JsonSerializer.Serialize(new Dictionary<string, string> { ["/configured/series"] = Path });
            public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
        }

        private const string Notify = "notify: {task: {always_send: true, via: [{email: {}}]}}";

        /// <summary>
        /// Two tasks of one series, as an installation with a series task and a second task has:
        /// both notify; only the series task checks the disk and inspects content.
        /// </summary>
        private static string TwoTasks(string seriesExtras = ", exists_series: /configured/series, content_filter: {require: ['*.mkv']}, " + Notify,
            string otherExtras = ", " + Notify) =>
            "tasks: {series_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true" + seriesExtras + "}, " +
            "other_task: {template: base, rss: 'https://fixture.invalid/OTHER_FEED_TOKEN', transmission: true" + otherExtras + "}}";

        private static Action<IServiceCollection> Fakes(Notifier notifier, Metainfo? acquirer = null) => s =>
        {
            s.RemoveAll<INotificationTransportFactory>();
            s.AddSingleton<INotificationTransportFactory>(notifier);
            if (acquirer is not null) { s.RemoveAll<ITorrentAcquirer>(); s.AddSingleton<ITorrentAcquirer>(acquirer); }
        };

        private static async Task<JsonElement> PostOk(Harness h, string path, object body)
        {
            using var response = await h.Client.PostAsJsonAsync(path, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, path + " " + response.StatusCode + " " + text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        /// <summary>One confirmed execution of the task over these titles.</summary>
        private static async Task<JsonElement> RunTask(Harness h, string task, string[] titles, string mode = "ok")
        {
            h.Feed.Titles = titles;
            h.Daemon.Mode = mode;
            var plan = await PostOk(h, "/api/execution/plan", new { task });
            var record = await PostOk(h, "/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });

            return record;
        }

    }
}
