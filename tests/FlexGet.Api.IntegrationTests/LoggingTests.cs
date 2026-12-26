using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class LoggingTests
    {
        [Fact]
        public async Task MalformedYamlDoesNotLeakSourceInLogsOrResponse()
        {
            using var fixture = new ApiFixture();
            File.WriteAllText(fixture.YamlPath, "tasks: [yaml-secret-marker");
            var sink = new CapturingSink();
            using var factory = fixture.CreateFactory();
            using var loggingFactory = factory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(sink)));
            using var client = await SeriesEndpointTests.Login(loggingFactory);
            using var response = await client.GetAsync("/api/tasks");
            Assert.Equal(422, (int)response.StatusCode);
            Assert.DoesNotContain("yaml-secret-marker", await response.Content.ReadAsStringAsync());
            var logs = string.Join("\n", sink.Events.Select(entry => entry.RenderMessage() + entry.Exception + string.Join(" ", entry.Properties.Values)));
            Assert.DoesNotContain("yaml-secret-marker", logs);
            Assert.DoesNotContain(fixture.YamlPath, logs);
        }

        [Fact]
        public async Task WriteAndFailureEventsAreStructuredAndExcludeCredentialsCookiesAndQueryStrings()
        {
            using var fixture = new ApiFixture();
            var sink = new CapturingSink();
            using var factory = fixture.CreateFactory();
            using var loggingFactory = factory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(sink)));
            using var client = loggingFactory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            using var csrf = await client.GetAsync("/api/auth/csrf?secret=query-secret-marker");
            csrf.EnsureSuccessStatusCode();
            var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
            login.EnsureSuccessStatusCode();
            using var health = await client.GetAsync("/api/health");
            health.EnsureSuccessStatusCode();
            using var unavailable = await client.GetAsync("/api/tasks?include_config=true");
            Assert.Equal(501, (int)unavailable.StatusCode);

            var events = sink.Events.ToArray();
            Assert.NotEmpty(events);
            var requests = events.Where(entry => entry.Properties.ContainsKey("RequestMethod")).ToArray();
            Assert.Equal(2, requests.Length);
            Assert.DoesNotContain(requests, entry => entry.Properties["RequestPath"].ToString() == "\"/api/health\"");
            var request = Assert.Single(requests, entry => entry.Properties["RequestPath"].ToString() == "\"/api/tasks\"");
            Assert.Equal("501", request.Properties["StatusCode"].ToString());
            Assert.True(request.Properties.ContainsKey("Elapsed"));
            Assert.Equal("\"FlexGet.Api\"", request.Properties["Application"].ToString());
            Assert.Contains(events, entry => entry.RenderMessage().Contains("Hosted scheduler started"));
            var output = string.Join("\n", events.Select(entry => entry.RenderMessage() + " " + string.Join(" ", entry.Properties.Values)));
            Assert.DoesNotContain(ApiFixture.Password, output);
            Assert.DoesNotContain("query-secret-marker", output);
            Assert.DoesNotContain(token, output);
            var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-FlexGet.Auth=")).Split(';')[0];
            Assert.DoesNotContain(cookie, output);
        }

        private sealed class CapturingSink : ILogEventSink
        {
            public ConcurrentQueue<LogEvent> Events { get; } = new();
            public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
        }
    }
}
