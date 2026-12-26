using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class AuthenticationTests
    {
        private static async Task<string> Csrf(HttpClient client)
        {
            using var response = await client.GetAsync("/api/auth/csrf");
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("token").GetString()!;
        }

        private static async Task<HttpResponseMessage> Login(HttpClient client, string password = ApiFixture.Password)
        {
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(client));
            return await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password });
        }

        [Theory]
        [InlineData("/api/health")]
        [InlineData("/api/tasks")]
        [InlineData("/api/series")]
        [InlineData("/api/auth/me")]
        public async Task AnonymousRequestsAreUnauthorized(string path)
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = factory.CreateHttpsClient();
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }

        [Fact]
        public async Task LoginAndLogoutRequireValidCsrfAndUseSecureCookies()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = factory.CreateHttpsClient();
            using var missing = await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            using var csrf = await client.GetAsync("/api/auth/csrf");
            Assert.Contains(csrf.Headers.GetValues("Set-Cookie"), value => value.StartsWith("__Host-FlexGet.Csrf=") && value.Contains("secure") && value.Contains("httponly") && value.Contains("samesite=strict"));
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
            using var invalid = await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var login = await Login(client);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.Contains(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith("__Host-FlexGet.Auth=") && value.Contains("secure") && value.Contains("httponly") && value.Contains("samesite=strict"));
            using var me = await client.GetAsync("/api/auth/me");
            Assert.Equal("fixture-admin", (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("username").GetString());
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            using var rejectedLogout = await client.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.BadRequest, rejectedLogout.StatusCode);
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(client));
            using var logout = await client.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            using var after = await client.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        }

        [Fact]
        public async Task LockoutRejectsCorrectPasswordAfterFiveFailures()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = factory.CreateHttpsClient();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                using var failure = await Login(client, "Wrong-Fixture-Password9!");
                Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
            }
            using var locked = await Login(client);
            Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        }

        [Fact]
        public async Task ExistingCookieSurvivesHostRecreationWithoutBootstrapPassword()
        {
            using var fixture = new ApiFixture();
            string cookie;
            using (var factory = fixture.CreateFactory())
            using (var client = factory.CreateHttpsClient())
            {
                using var login = await Login(client);
                login.EnsureSuccessStatusCode();
                cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-FlexGet.Auth=")).Split(';')[0];
            }
            using var restarted = fixture.CreateFactory(password: null);
            using var restored = restarted.CreateHttpsClient();
            restored.DefaultRequestHeaders.Add("Cookie", cookie);
            using var response = await restored.GetAsync("/api/auth/me");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public void FreshInstallRequiresBootstrapPassword()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory(password: null);
            var error = Assert.Throws<InvalidOperationException>(() => factory.CreateHttpsClient());
            Assert.Contains("No administrator exists", error.Message);
        }

        [Fact]
        public void FreshInstallRejectsWeakBootstrapPassword()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory(password: "weak");
            var error = Assert.Throws<InvalidOperationException>(() => factory.CreateHttpsClient());
            Assert.Contains("Admin bootstrap failed", error.Message);
            Assert.DoesNotContain("weak", error.Message);
        }

        [Fact]
        public async Task AuthenticatedReadOnlyApisDiscoverTasksAndSeriesWithoutLeakingConfiguration()
        {
            using var fixture = new ApiFixture();
            var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            using (var factory = fixture.CreateFactory())
            using (var client = factory.CreateHttpsClient())
            {
                using var login = await Login(client);
                login.EnsureSuccessStatusCode();
                using var health = await client.GetAsync("/api/health");
                Assert.Equal("healthy", (await health.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
                Assert.Equal(new[] { "fixture_task" }, await client.GetFromJsonAsync<string[]>("/api/tasks"));
                using var task = await client.GetAsync("/api/tasks/fixture_task");
                Assert.Equal(HttpStatusCode.OK, task.StatusCode);
                Assert.DoesNotContain("fixture-secret-marker", await task.Content.ReadAsStringAsync());
                using var config = await client.GetAsync("/api/tasks?include_config=true");
                Assert.Equal(HttpStatusCode.NotImplemented, config.StatusCode);
                Assert.DoesNotContain("fixture-secret-marker", await config.Content.ReadAsStringAsync());
                using var series = await client.GetAsync("/api/series");
                series.EnsureSuccessStatusCode();
                Assert.Equal("1", Assert.Single(series.Headers.GetValues("X-Total-Count")));
                Assert.Equal("1", Assert.Single(series.Headers.GetValues("X-Pagination-Page")));
                Assert.Equal("20", Assert.Single(series.Headers.GetValues("X-Pagination-Per-Page")));
                var body = await series.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(JsonValueKind.Array, body.ValueKind);
                Assert.Equal("Fixture Show", body[0].GetProperty("name").GetString());
                Assert.Equal("Fixture Alias", body[0].GetProperty("alternate_names")[0].GetString());
                Assert.Equal("fixture_task", body[0].GetProperty("in_tasks")[0].GetString());
                client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
                client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(client));
                using var execution = await client.PostAsJsonAsync("/api/tasks/execute", new { });
                Assert.Equal(HttpStatusCode.MethodNotAllowed, execution.StatusCode);
            }
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));
        }
    }
}
