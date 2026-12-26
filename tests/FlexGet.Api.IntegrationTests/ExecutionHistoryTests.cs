using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ExecutionHistoryTests
    {
        private const string Owner = "fixture-admin";

        private static async Task<string> OwnerId(WebApplicationFactory<Program> factory)
        {
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            var user = await users.FindByNameAsync(Owner);
            return user!.Id;
        }

        private static ExecutionEntry Entry(string id, string title, string decision, string status, string reason, ManualSubmissionMetadata? manual = null) =>
            new(id, title, decision, status, reason, InfoHash: "a".PadRight(40, 'a'), TorrentId: 7, Attempts: 1,
                Provenance: ["input:manual", "classification:" + decision], Manual: manual);

        private static ExecutionRecord Record(string id, string task, string origin, string status, DateTimeOffset started, params ExecutionEntry[] entries) =>
            new(id, task, "src-" + new string('b', 16), "execute", status, started, started.AddSeconds(2), entries, Origin: origin);

        private static string Id(char suffix) => "exec-" + new string(suffix, 32);

        private static async Task<JsonElement> History(HttpClient client, string query = "")
        {
            var text = await client.GetStringAsync("/api/management/history" + query);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        [Fact]
        public async Task EmptyLedgerIsAnAvailableEmptyNativeDataset()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var history = await History(client);
            Assert.True(history.GetProperty("available").GetBoolean());
            Assert.Equal("native-executions", history.GetProperty("dataset").GetString());
            Assert.Empty(history.GetProperty("items").EnumerateArray());
            Assert.Equal(0, history.GetProperty("total").GetInt32());
            Assert.Equal(1, history.GetProperty("page").GetInt32());
            Assert.Equal(20, history.GetProperty("perPage").GetInt32());
            Assert.False(history.GetProperty("truncated").GetBoolean());
            // The existing native endpoint keeps its array contract.
            var native = await client.GetFromJsonAsync<JsonElement>("/api/execution/history");
            Assert.Equal(JsonValueKind.Array, native.ValueKind);
            Assert.Empty(native.EnumerateArray());
        }

        [Fact]
        public async Task TaskAndManualSubmissionsShowTheirSourceAndDestination()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var started = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
            store.Save(owner, Record(Id('a'), "fixture_task", "task", "completed", started,
                Entry("E1", "Fixture Show S01E01 1080p", "accepted", "submitted", "transmission-confirmed")));
            store.Save(owner, Record(Id('b'), "Manual add", "manual", "partial", started.AddMinutes(-5),
                Entry("E1", "Fixture Movie 1999", "accepted", "submitted", "transmission-confirmed",
                    new("Movie", "Movie", "Fixture Movie 1999", null, null, null, 1999, "1080p", "medium", "movie-title-and-year-pattern", "Movies", true, "torrent-metadata"))));

            var history = await History(client);
            Assert.True(history.GetProperty("available").GetBoolean());
            Assert.Equal(2, history.GetProperty("total").GetInt32());
            var items = history.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(2, items.Length);
            // Newest first.
            Assert.Equal("fixture_task", items[0].GetProperty("task").GetString());
            Assert.Equal("task", items[0].GetProperty("origin").GetString());
            Assert.Equal("Fixture Show S01E01 1080p", items[0].GetProperty("title").GetString());
            Assert.Equal(1, items[0].GetProperty("accepted").GetInt32());
            Assert.Equal(JsonValueKind.Null, items[0].GetProperty("destinationCategory").ValueKind);
            Assert.Equal("manual", items[1].GetProperty("origin").GetString());
            Assert.Equal("Manual add", items[1].GetProperty("task").GetString());
            Assert.Equal("Movies", items[1].GetProperty("destinationCategory").GetString());
            Assert.Equal("partial", items[1].GetProperty("result").GetString());
            Assert.Equal(1, items[1].GetProperty("entries").GetInt32());
        }

        [Fact]
        public async Task FiltersSelectTaskOriginStatusDecisionAndDateRange()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var day = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
            store.Save(owner, Record(Id('a'), "fixture_task", "task", "completed", day,
                Entry("E1", "Fixture Show S01E01 1080p", "accepted", "submitted", "transmission-confirmed")));
            store.Save(owner, Record(Id('b'), "fixture_task", "task", "partial", day.AddDays(-3),
                Entry("E1", "Fixture Show S01E02 1080p", "rejected", "filtered-out", "no-accepting-rule")));
            store.Save(owner, Record(Id('c'), "Manual add", "manual", "reconciliation-required", day.AddDays(-1),
                Entry("E1", "Fixture Movie 1999", "undecided", "blocked", "execution-evidence-unavailable")));
            store.Save(owner, Record(Id('d'), "fixture_task", "task", "partial", day.AddDays(-2),
                Entry("E1", "Fixture Show S01E03 1080p", "accepted", "failed", "execution-source-unavailable")));

            Assert.Equal(3, (await History(client, "?task=fixture_task")).GetProperty("total").GetInt32());
            Assert.Equal(1, (await History(client, "?origin=manual")).GetProperty("total").GetInt32());
            Assert.Equal(1, (await History(client, "?status=reconciliation-required")).GetProperty("total").GetInt32());
            Assert.Equal(1, (await History(client, "?decision=rejected")).GetProperty("total").GetInt32());
            Assert.Equal(2, (await History(client, "?decision=accepted")).GetProperty("total").GetInt32());
            Assert.Equal(1, (await History(client, "?decision=failed")).GetProperty("total").GetInt32());
            Assert.Equal(3, (await History(client, "?from=2026-10-24&to=2026-10-27")).GetProperty("total").GetInt32());
            Assert.Equal(1, (await History(client, "?from=2026-10-26")).GetProperty("total").GetInt32());
            Assert.Equal(0, (await History(client, "?task=other_task")).GetProperty("total").GetInt32());
        }

        [Fact]
        public async Task PaginationIsDeterministicAndNewestFirst()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var start = new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);
            for (int i = 0; i < 5; i++)
                store.Save(owner, Record(Id((char)('a' + i)), "fixture_task", "task", "completed", start.AddDays(i),
                    Entry("E1", "Fixture Show S01E0" + (i + 1) + " 1080p", "accepted", "submitted", "transmission-confirmed")));

            var first = await History(client, "?page=1&perPage=2");
            var second = await History(client, "?page=2&perPage=2");
            var repeat = await History(client, "?page=1&perPage=2");
            Assert.Equal(5, first.GetProperty("total").GetInt32());
            Assert.Equal(2, first.GetProperty("items").GetArrayLength());
            Assert.Equal("Fixture Show S01E05 1080p", first.GetProperty("items")[0].GetProperty("title").GetString());
            Assert.Equal("Fixture Show S01E03 1080p", second.GetProperty("items")[0].GetProperty("title").GetString());
            Assert.Equal(first.GetProperty("items")[0].GetProperty("id").GetString(), repeat.GetProperty("items")[0].GetProperty("id").GetString());
            var empty = await History(client, "?page=9&perPage=2");
            Assert.Equal(5, empty.GetProperty("total").GetInt32());
            Assert.Empty(empty.GetProperty("items").EnumerateArray());
        }

        [Fact]
        public async Task OtherOwnersRecordsAreNeverVisible()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var started = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
            store.Save("someone-else", Record(Id('a'), "fixture_task", "task", "completed", started,
                Entry("E1", "Other Owner Show S01E01", "accepted", "submitted", "transmission-confirmed")));
            var history = await History(client);
            Assert.Equal(0, history.GetProperty("total").GetInt32());
            Assert.Empty(history.GetProperty("items").EnumerateArray());
            var native = await client.GetFromJsonAsync<JsonElement>("/api/execution/history");
            Assert.Empty(native.EnumerateArray());
        }

        [Fact]
        public async Task SummariesNeverExposeHashesUrlsOrCredentials()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            store.Save(owner, Record(Id('a'), "fixture_task", "task", "completed", new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero),
                Entry("E1", "Fixture Show S01E01 1080p", "accepted", "submitted", "transmission-confirmed")));
            var text = await client.GetStringAsync("/api/management/history");
            Assert.DoesNotContain("https://", text);
            Assert.DoesNotContain("passkey", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("infoHash", text, StringComparison.OrdinalIgnoreCase);
            var item = JsonDocument.Parse(text).RootElement.GetProperty("items")[0];
            Assert.False(item.TryGetProperty("infoHash", out _));
            Assert.False(item.TryGetProperty("provenance", out _));
            Assert.False(item.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array);
        }

        [Fact]
        public async Task DetailReturnsTheRecordedNativeExecution()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            store.Save(owner, Record(Id('a'), "fixture_task", "task", "completed", new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero),
                Entry("E1", "Fixture Show S01E01 1080p", "accepted", "submitted", "transmission-confirmed")));
            var detail = await client.GetFromJsonAsync<JsonElement>("/api/management/history/" + Id('a'));
            Assert.Equal("fixture_task", detail.GetProperty("execution").GetProperty("task").GetString());
            var entry = detail.GetProperty("entries")[0];
            Assert.Equal("E1", entry.GetProperty("id").GetString());
            Assert.Equal("accepted", entry.GetProperty("decision").GetString());
            Assert.Equal("transmission-confirmed", entry.GetProperty("reasons")[0].GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/management/history/missing")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/management/history/exec-" + new string('z', 32))).StatusCode);
        }

        [Fact]
        public async Task RecordsPersistedBeforeTheExecutionBlockerFieldStillLoad()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            store.Save(owner, Record(Id('a'), "fixture_task", "task", "completed", new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero),
                Entry("E1", "Fixture Show S01E01 1080p", "accepted", "submitted", "transmission-confirmed")));
            // A receipt that was written before the field existed carries no blocker at all.
            var legacy = "{\"Id\":\"" + Id('a') + "\",\"Task\":\"fixture_task\",\"SourceGeneration\":\"src-" + new string('b', 16) +
                "\",\"Mode\":\"execute\",\"Status\":\"completed\",\"StartedAt\":\"2026-10-26T12:00:00+00:00\",\"FinishedAt\":\"2026-10-26T12:00:02+00:00\"," +
                "\"Entries\":[{\"Id\":\"E1\",\"Title\":\"Fixture Show S01E01 1080p\",\"Decision\":\"accepted\",\"Status\":\"submitted\",\"Reason\":\"transmission-confirmed\"," +
                "\"InfoHash\":\"" + new string('a', 40) + "\",\"TorrentId\":7,\"Attempts\":1,\"Provenance\":[\"input:manual\"],\"Manual\":null}]," +
                "\"Learning\":\"not-implemented-legacy-read-only\",\"Origin\":\"task\",\"ReconciliationTarget\":null}";
            using (var db = new SqliteConnection($"Data Source={Path.Combine(fixture.DirectoryPath, "executions.sqlite")};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE executions SET body=@body WHERE id=@id";
                command.Parameters.AddWithValue("@body", legacy);
                command.Parameters.AddWithValue("@id", Id('a'));
                command.ExecuteNonQuery();
            }
            var record = store.Get(owner, Id('a'));
            Assert.NotNull(record);
            Assert.Null(record!.ExecutionBlocker);
            Assert.Equal("fixture_task", record.Task);
            var native = await client.GetFromJsonAsync<JsonElement>("/api/execution/history");
            var item = native.EnumerateArray().Single();
            Assert.Equal("fixture_task", item.GetProperty("task").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("executionBlocker").ValueKind);
        }

        [Fact]
        public async Task RecordsPersistedBeforeTheOrderingModeFieldStillLoad()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            var owner = await OwnerId(factory);
            var store = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            store.Save(owner, Record(Id('a'), "fixture_task", "task", "completed", new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero),
                Entry("E1", "Fixture Show S01E01 1080p", "accepted", "submitted", "transmission-confirmed")));
            // A receipt that was written before the ordering mode existed carries no
            // mode at all. It keeps the default mode of the source order.
            var legacy = "{\"Id\":\"" + Id('a') + "\",\"Task\":\"fixture_task\",\"SourceGeneration\":\"src-" + new string('b', 16) +
                "\",\"Mode\":\"execute\",\"Status\":\"completed\",\"StartedAt\":\"2026-10-26T12:00:00+00:00\",\"FinishedAt\":\"2026-10-26T12:00:02+00:00\"," +
                "\"Entries\":[{\"Id\":\"E1\",\"Title\":\"Fixture Show S01E01 1080p\",\"Decision\":\"accepted\",\"Status\":\"submitted\",\"Reason\":\"transmission-confirmed\"," +
                "\"InfoHash\":\"" + new string('a', 40) + "\",\"TorrentId\":7,\"Attempts\":1,\"Provenance\":[\"input:manual\"],\"Manual\":null}]," +
                "\"Learning\":\"not-implemented-legacy-read-only\",\"Origin\":\"task\",\"ReconciliationTarget\":null}";
            using (var db = new SqliteConnection($"Data Source={Path.Combine(fixture.DirectoryPath, "executions.sqlite")};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE executions SET body=@body WHERE id=@id";
                command.Parameters.AddWithValue("@body", legacy);
                command.Parameters.AddWithValue("@id", Id('a'));
                command.ExecuteNonQuery();
            }
            var record = store.Get(owner, Id('a'));
            Assert.NotNull(record);
            // The receipt of a release without the field keeps the source order.
            Assert.Equal("python-compatible", record!.OrderingMode);
            Assert.Equal("fixture_task", record.Task);
            var native = await client.GetFromJsonAsync<JsonElement>("/api/execution/history");
            var item = native.EnumerateArray().Single();
            Assert.Equal("python-compatible", item.GetProperty("orderingMode").GetString());
        }

        [Theory]
        [InlineData("history?status=unknown")]
        [InlineData("history?origin=unknown")]
        [InlineData("history?decision=unknown")]
        [InlineData("history?status=running&origin=other")]
        public async Task UnknownFilterValuesAreRejected(string query)
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/management/" + query)).StatusCode);
        }
    }
}