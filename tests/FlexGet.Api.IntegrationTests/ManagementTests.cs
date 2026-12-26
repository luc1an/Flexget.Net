using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Management;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ManagementTests
    {
        [Theory]
        [InlineData("GET", 200, LogEventLevel.Information, 0)]
        [InlineData("HEAD", 204, LogEventLevel.Information, 0)]
        [InlineData("OPTIONS", 204, LogEventLevel.Information, 0)]
        [InlineData("GET", 308, LogEventLevel.Information, 0)]
        [InlineData("GET", 404, LogEventLevel.Information, 1)]
        [InlineData("GET", 503, LogEventLevel.Error, 1)]
        [InlineData("POST", 200, LogEventLevel.Information, 1)]
        [InlineData("GET", 200, LogEventLevel.Warning, 1)]
        public void RoutineReadsAreDroppedButFailuresWritesAndWarningsRemain(string method, int status, LogEventLevel level, int count)
        {
            var sink = new ManagementLogs();
            using var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            logger.ForContext("SourceContext", "Serilog.AspNetCore.RequestLoggingMiddleware").ForContext("RequestMethod", method)
                .ForContext("RequestPath", "/api/health").ForContext("StatusCode", status).Write(level, "Request");
            Assert.Equal(count, sink.Snapshot().Items.Length);
        }
        [Fact]
        public async Task ActualAuthenticatedRequestsProduceSafeSerilogEvents()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            const string secret = "PRIVATE_QUERY_TOKEN";
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health?password=" + secret)).StatusCode);
            Assert.Equal(HttpStatusCode.NotImplemented, (await client.GetAsync("/api/tasks?include_config=true&password=" + secret)).StatusCode);
            var text = await client.GetStringAsync("/api/management/logs?component=HTTP");
            var page = JsonDocument.Parse(text).RootElement;
            Assert.Contains(page.GetProperty("items").EnumerateArray(), e => e.GetProperty("message").GetString() == "GET tasks returned 501.");
            Assert.DoesNotContain(page.GetProperty("items").EnumerateArray(), e => e.GetProperty("message").GetString() == "GET health returned 200.");
            Assert.DoesNotContain(secret, text); Assert.DoesNotContain(fixture.DirectoryPath, text);
        }
        [Theory]
        [InlineData("status")]
        [InlineData("history")]
        [InlineData("history/missing")]
        [InlineData("schedule")]
        [InlineData("logs")]
        public async Task AllManagementDataRequiresAuthentication(string path)
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = factory.CreateHttpsClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/management/" + path)).StatusCode);
        }
        [Fact]
        public async Task StatusAndScheduleExposeOperationalMetadataAndRequireStandingConsent()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            using var response = await client.GetAsync("/api/management/status");
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            var text = await response.Content.ReadAsStringAsync(); var status = JsonDocument.Parse(text).RootElement;
            Assert.Equal("read-only", status.GetProperty("runtimeMode").GetString());
            Assert.False(status.GetProperty("executionEnabled").GetBoolean());
            Assert.True(status.GetProperty("schedulerEnabled").GetBoolean());
            Assert.True(status.GetProperty("requiresStandingAuthorization").GetBoolean());
            Assert.True(status.GetProperty("historyAvailable").GetBoolean());
            Assert.True(status.GetProperty("serverSimulationAvailable").GetBoolean());
            Assert.False(status.GetProperty("offlineSimulationToolingOnly").GetBoolean());
            Assert.Equal("available-read-only", status.GetProperty("legacyDatabaseStatus").GetString());
            Assert.Equal("available", status.GetProperty("applicationDatabaseStatus").GetString());
            var task = Assert.Single(status.GetProperty("tasks").EnumerateArray());
            Assert.Equal("fixture_task", task.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Null, task.GetProperty("accepted").ValueKind);
            Assert.Equal(JsonValueKind.Null, task.GetProperty("lastExecution").ValueKind);
            Assert.DoesNotContain("fixture-secret-marker", text); Assert.DoesNotContain(fixture.DirectoryPath, text);
            var schedule = await client.GetFromJsonAsync<JsonElement>("/api/management/schedule");
            Assert.True(schedule.GetProperty("available").GetBoolean());
            var row = Assert.Single(schedule.GetProperty("items").EnumerateArray());
            Assert.False(row.GetProperty("enabled").GetBoolean()); Assert.True(row.GetProperty("simulationAvailable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("expression").ValueKind);
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }
        [Fact]
        public async Task HistoryServesTheNativeLedgerAndNeverLegacyDownloads()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var history = await client.GetFromJsonAsync<JsonElement>("/api/management/history?task=fixture_task&from=2026-01-01&to=2026-10-26&decision=rejected&page=2&perPage=10");
            Assert.Equal("native-executions", history.GetProperty("dataset").GetString());
            Assert.True(history.GetProperty("available").GetBoolean()); Assert.Empty(history.GetProperty("items").EnumerateArray());
            Assert.Equal(0, history.GetProperty("total").GetInt32()); Assert.Equal(2, history.GetProperty("page").GetInt32());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/management/history/missing")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/management/history", new { })).StatusCode);
            using var csrf = await client.GetAsync("/api/auth/csrf");
            var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN"); client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsJsonAsync("/api/management/schedule", new { })).StatusCode);
        }
        [Theory]
        [InlineData("history?from=invalid")]
        [InlineData("history?from=2026-10-26&to=2026-01-01")]
        [InlineData("history?decision=unknown")]
        [InlineData("history?page=0")]
        [InlineData("history?perPage=-1")]
        [InlineData("logs?page=0")]
        [InlineData("logs?severity=unknown")]
        [InlineData("logs?component=unknown")]
        public async Task InvalidFiltersFailWithSafeErrors(string query)
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/management/" + query)).StatusCode);
        }
        [Fact]
        public async Task MissingAndInvalidSourcesRemainVisibleWithoutPathsOrSecrets()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            File.WriteAllText(fixture.YamlPath, "tasks: [PRIVATE_SECRET"); File.Delete(fixture.DatabasePath);
            var response = await client.GetStringAsync("/api/management/status"); var value = JsonDocument.Parse(response).RootElement;
            Assert.Equal("invalid", value.GetProperty("configurationStatus").GetString());
            Assert.Equal("missing", value.GetProperty("legacyDatabaseStatus").GetString());
            Assert.Empty(value.GetProperty("tasks").EnumerateArray());
            Assert.DoesNotContain("PRIVATE_SECRET", response); Assert.DoesNotContain(fixture.DirectoryPath, response);
        }
        [Fact]
        public async Task SafeSerilogProjectionIsBoundedFilteredAndNeverCopiesSensitiveProperties()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var sink = factory.Services.GetRequiredService<ManagementLogs>();
            using var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            const string secret = "PRIVATE_CREDENTIAL_TOKEN";
            logger.ForContext("SourceContext", "UnknownPlugin").Error("Private {Password}", secret);
            for (int i = 0; i < 550; i++)
                logger.ForContext("SourceContext", "Serilog.AspNetCore.RequestLoggingMiddleware")
                    .ForContext("RequestMethod", "GET").ForContext("RequestPath", "/api/tasks/" + secret + "?url=https://fixture.invalid/" + secret)
                    .ForContext("StatusCode", 503).ForContext("Password", secret).ForContext("Task", secret).ForContext("ExecutionId", secret)
                    .Error(new Exception(secret), "Private raw message {Token}", secret);
            var text = await client.GetStringAsync("/api/management/logs?severity=Error&component=HTTP&search=task%20details&page=2&perPage=10");
            var result = JsonDocument.Parse(text).RootElement;
            Assert.Equal(500, result.GetProperty("retained").GetInt32()); Assert.True(result.GetProperty("dropped").GetInt64() >= 50);
            Assert.Equal(10, result.GetProperty("items").GetArrayLength()); Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain("https://", text); Assert.DoesNotContain("Exception", text);
            foreach (var e in result.GetProperty("items").EnumerateArray())
            {
                Assert.Equal("GET task details returned 503.", e.GetProperty("message").GetString());
                Assert.Equal(JsonValueKind.Null, e.GetProperty("task").ValueKind);
                Assert.Equal(JsonValueKind.Null, e.GetProperty("executionId").ValueKind);
            }
            Assert.True(sink.Snapshot().Items.Length <= ManagementLogs.Capacity);
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/management/logs?search=does-not-match")).GetProperty("items").EnumerateArray());
        }
    }
}
