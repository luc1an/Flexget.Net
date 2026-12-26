using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class TaskDiscoveryTests
    {
        public static IEnumerable<object[]> Cases()
        {
            using var corpus = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/task-discovery.json")));
            foreach (var item in corpus.RootElement.EnumerateArray()) yield return [item.GetProperty("id").GetString()!, item.GetRawText()];
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void ProjectsOnlyNamesFromBoundedYaml(string id, string json)
        {
            _ = id;
            using var item = JsonDocument.Parse(json);
            using var fixture = new ApiFixture();
            File.WriteAllText(fixture.YamlPath, item.RootElement.GetProperty("yaml").GetString());
            var hash = SHA256.HashData(File.ReadAllBytes(fixture.YamlPath));
            var reader = Reader(fixture);
            if (item.RootElement.GetProperty("accepted").GetBoolean())
            {
                var tasks = reader.Read();
                var expected = item.RootElement.GetProperty("tasks").EnumerateArray().ToArray();
                Assert.Equal(expected.Length, tasks.Count);
                for (var index = 0; index < tasks.Count; index++)
                {
                    Assert.Equal(expected[index].GetProperty("name").GetString(), tasks[index].Name);
                    Assert.Equal(expected[index].GetProperty("plugins").EnumerateArray().Select(value => value.GetString()), tasks[index].Plugins);
                }
                Assert.DoesNotContain("fixture-secret", JsonSerializer.Serialize(tasks));
            }
            else
            {
                var exception = Assert.Throws<InvalidDataException>(() => reader.Read());
                Assert.Equal("Invalid FlexGet YAML task configuration.", exception.Message);
                Assert.Null(exception.InnerException);
            }
            Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(fixture.YamlPath)));
        }

        [Theory]
        [InlineData("tasks: [fixture-secret-token")]
        [InlineData("tasks: {demo: !include fixture-secret-file}")]
        [InlineData("tasks: {demo: &cycle {set: *cycle}}")]
        public async Task InvalidYamlReturnsGeneric422WithoutSourceOrPath(string yaml)
        {
            using var fixture = new ApiFixture();
            File.WriteAllText(fixture.YamlPath, yaml);
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            foreach (var path in new[] { "/api/tasks", "/api/tasks/demo" })
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("fixture-secret", body);
                Assert.DoesNotContain(fixture.YamlPath, body);
            }
            using var config = await client.GetAsync("/api/tasks?include_config=true");
            Assert.Equal(HttpStatusCode.NotImplemented, config.StatusCode);
        }

        [Fact]
        public async Task TaskDetailsAreAuthenticatedMetadataOnlyAndExcludeHiddenTasks()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using (var anonymous = factory.CreateHttpsClient())
            {
                using var denied = await anonymous.GetAsync("/api/tasks/fixture_task");
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }
            using var client = await SeriesEndpointTests.Login(factory);
            var detail = await client.GetFromJsonAsync<JsonElement>("/api/tasks/fixture_task");
            Assert.Equal(new[] { "configAvailable", "executionEnabled", "name", "plugins" }, detail.EnumerateObject().Select(value => value.Name).Order());
            Assert.Equal("mock_plugin", detail.GetProperty("plugins")[0].GetString());
            Assert.False(detail.GetProperty("executionEnabled").GetBoolean());
            Assert.False(detail.GetProperty("configAvailable").GetBoolean());
            Assert.DoesNotContain("fixture-secret", detail.GetRawText());
            foreach (var name in new[] { "_hidden_task", "missing", "FIXTURE_TASK" })
            {
                using var missing = await client.GetAsync("/api/tasks/" + name);
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
        }

        [Fact]
        public async Task MissingAndInaccessibleConfigurationReturn503()
        {
            using var fixture = new ApiFixture();
            File.Delete(fixture.YamlPath);
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            using var missing = await client.GetAsync("/api/tasks");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, missing.StatusCode);
            Directory.CreateDirectory(fixture.YamlPath);
            using var directory = await client.GetAsync("/api/tasks/fixture_task");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, directory.StatusCode);
            // Both hosts own their execution ledger. This one is an installation of its own;
            // never bypass production ownership exclusion.
            using var independent = new ApiFixture();
            using var unconfigured = independent.CreateFactory().WithWebHostBuilder(builder => builder.UseSetting("FLEXGET_CONFIG_PATH", ""));
            using var other = await SeriesEndpointTests.Login(unconfigured);
            using var missingSetting = await other.GetAsync("/api/tasks");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, missingSetting.StatusCode);
            Assert.DoesNotContain(fixture.YamlPath, await directory.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData("size")]
        [InlineData("depth")]
        [InlineData("nodes")]
        [InlineData("encoding")]
        public void ResourceLimitsAndInvalidUtf8FailWithoutRecursionOrSecretErrors(string kind)
        {
            using var fixture = new ApiFixture();
            var yaml = kind switch
            {
                "size" => new string('x', 1024 * 1024 + 1),
                "depth" => "tasks: {demo: {set: " + new string('[', 100) + "fixture-secret" + new string(']', 100) + "}}",
                "nodes" => "tasks: {demo: {set: [" + string.Join(",", Enumerable.Repeat("0", 51000)) + "]}}",
                _ => "tasks: {}"
            };
            File.WriteAllText(fixture.YamlPath, yaml, new UTF8Encoding(false));
            if (kind == "encoding") File.WriteAllBytes(fixture.YamlPath, [0xFF, 0xFE, 0xFF]);
            var error = Assert.Throws<InvalidDataException>(() => Reader(fixture).Read());
            Assert.DoesNotContain("fixture-secret", error.Message);
        }

        private static ConfiguredTaskReader Reader(ApiFixture fixture) => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_CONFIG_PATH"] = fixture.YamlPath }).Build());
    }
}
