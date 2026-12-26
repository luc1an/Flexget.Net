using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class SeriesEndpointTests
    {
        internal static async Task<HttpClient> Login(WebApplicationFactory<Program> factory)
        {
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
            login.EnsureSuccessStatusCode();
            return client;
        }

        [Theory]
        [InlineData("page=0")]
        [InlineData("page=-1")]
        [InlineData("page=abc")]
        [InlineData("page=2147483648")]
        [InlineData("per_page=0")]
        [InlineData("per_page=-1")]
        [InlineData("per_page=no")]
        [InlineData("in_config=invalid")]
        [InlineData("in_config=")]
        [InlineData("order=invalid")]
        [InlineData("sort_by=invalid")]
        [InlineData("sort_by=last_download_date")]
        public async Task InvalidParametersReturnBadRequest(string query)
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = await Login(factory);
            using var response = await client.GetAsync("/api/series?" + query);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Theory]
        [InlineData(0, 1, 20, 200, 0)]
        [InlineData(1, 2, 20, 404, 0)]
        [InlineData(125, 7, 20, 200, 5)]
        [InlineData(125, 8, 20, 404, 0)]
        [InlineData(125, 1, 1000, 200, 100)]
        public async Task ListPreservesArrayAndPaginationHeaders(int count, int page, int size, int status, int expected)
        {
            using var fixture = SeriesFixture.Create(count);
            using var factory = fixture.CreateFactory();
            using var client = await Login(factory);
            using var response = await client.GetAsync($"/api/series?in_config=all&page={page}&per_page={size}");
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal(count.ToString(), Assert.Single(response.Headers.GetValues("X-Total-Count")));
            Assert.Equal(page.ToString(), Assert.Single(response.Headers.GetValues("X-Pagination-Page")));
            Assert.Equal(Math.Min(size, 100).ToString(), Assert.Single(response.Headers.GetValues("X-Pagination-Per-Page")));
            if (status == 200)
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(JsonValueKind.Array, body.ValueKind);
                Assert.Equal(expected, body.GetArrayLength());
            }
        }

        [Fact]
        public async Task DetailIncludesAssociationsAndRequiresAuthentication()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using (var anonymous = factory.CreateHttpsClient())
            {
                using var denied = await anonymous.GetAsync("/api/series/1");
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }
            using var client = await Login(factory);
            var detail = await client.GetFromJsonAsync<JsonElement>("/api/series/1");
            Assert.Equal(1, detail.GetProperty("id").GetInt64());
            Assert.Equal("Fixture Alias", detail.GetProperty("alternate_names")[0].GetString());
            Assert.Equal("fixture_task", detail.GetProperty("in_tasks")[0].GetString());
            using var missing = await client.GetAsync("/api/series/999");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        [Theory]
        [InlineData("DROP TABLE series_tasks")]
        [InlineData("ALTER TABLE series RENAME COLUMN name_lower TO unknown_name")]
        [InlineData("DROP TABLE series_alternate_names")]
        public async Task IncompatibleSchemaReturnsSafeServiceUnavailable(string mutation)
        {
            // Mutations affect only a generated seed, before it is copied for read-only access.
            using var fixture = SeriesFixture.Create(1, db => SeriesFixture.Execute(db, mutation));
            using var factory = fixture.CreateFactory();
            using var client = await Login(factory);
            foreach (var path in new[] { "/api/series", "/api/series/1" })
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                Assert.Contains("Unsupported legacy series database schema", body);
                Assert.DoesNotContain(fixture.DatabasePath, body);
                Assert.DoesNotContain("SELECT", body);
            }
        }

        [Fact]
        public async Task MissingAndCorruptCopiesReturnServiceUnavailable()
        {
            using var fixture = new ApiFixture();
            File.Delete(fixture.DatabasePath);
            using var factory = fixture.CreateFactory();
            using var client = await Login(factory);
            using var missing = await client.GetAsync("/api/series");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, missing.StatusCode);
            File.WriteAllText(fixture.DatabasePath, "synthetic invalid SQLite fixture");
            using var corrupt = await client.GetAsync("/api/series/1");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, corrupt.StatusCode);
            Assert.DoesNotContain(fixture.DatabasePath, await corrupt.Content.ReadAsStringAsync());
        }
    }
}
