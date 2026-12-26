using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class HttpDeploymentTests
    {
        [Fact]
        public async Task HttpCsrfCookieDoesNotReplaceTheHttpsCookie()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory();
            using var http = factory.CreateClient(new() { BaseAddress = new Uri("http://localhost") });
            using var https = factory.CreateHttpsClient();
            using var first = await http.GetAsync("/api/auth/csrf");
            var plainCookie = first.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            var token = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            https.DefaultRequestHeaders.Add("Cookie", plainCookie);
            https.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
            using var rejected = await https.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using var secure = await https.GetAsync("/api/auth/csrf");
            Assert.Contains(secure.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-FlexGet.Csrf=") && c.Contains("; secure"));
        }

        [Fact]
        public async Task ConcurrentHttpAndHttpsRequestsDoNotShareCookieOptions()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory();
            await Task.WhenAll(Enumerable.Range(0, 12).Select(async number =>
            {
                bool secure = number % 2 == 0;
                using var client = factory.CreateClient(new() { BaseAddress = new Uri(secure ? "https://localhost" : "http://localhost") });
                using var response = await client.GetAsync("/api/auth/csrf");
                var cookie = response.Headers.GetValues("Set-Cookie").Single();
                Assert.StartsWith(secure ? "__Host-FlexGet.Csrf=" : "FlexGet.Csrf=", cookie);
                Assert.Equal(secure, cookie.Contains("; secure"));
            }));
        }

        [Fact]
        public async Task HttpAuthenticationAndCsrfWorkWithoutSecureOnlyCookiesOrRedirects()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory();
            using var client = factory.CreateClient(new() { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
            using var denied = await client.GetAsync("/api/health");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode); Assert.Null(denied.Headers.Location);
            using var readiness = await client.GetAsync("/healthz"); readiness.EnsureSuccessStatusCode();
            Assert.False(readiness.Headers.Contains("Strict-Transport-Security"));
            using var csrf = await client.GetAsync("/api/auth/csrf"); csrf.EnsureSuccessStatusCode();
            var cookie = Assert.Single(csrf.Headers.GetValues("Set-Cookie"));
            Assert.StartsWith("FlexGet.Csrf=", cookie); Assert.DoesNotContain("; secure", cookie);
            Assert.Contains("httponly", cookie); Assert.Contains("samesite=strict", cookie);
            var credentials = new { username = "fixture-admin", password = ApiFixture.Password };
            using var missing = await client.PostAsJsonAsync("/api/auth/login", credentials);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
            using var invalid = await client.PostAsJsonAsync("/api/auth/login", credentials);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
            using var login = await client.PostAsJsonAsync("/api/auth/login", credentials); login.EnsureSuccessStatusCode();
            var auth = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("FlexGet.Auth="));
            Assert.DoesNotContain("; secure", auth); Assert.Contains("httponly", auth); Assert.Contains("samesite=strict", auth);
            using var me = await client.GetAsync("/api/auth/me"); me.EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            using var rejectedLogout = await client.PostAsJsonAsync("/api/auth/logout", new { }); Assert.Equal(HttpStatusCode.BadRequest, rejectedLogout.StatusCode);
            var authenticatedCsrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", authenticatedCsrf.GetProperty("token").GetString());
            using var logout = await client.PostAsJsonAsync("/api/auth/logout", new { }); Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("10.42.0.5")]
        public async Task NoConfiguredProxyMeansNoForwardedHeadersAreTrusted(string address)
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory();
            using var untrustedFactory = factory.WithWebHostBuilder(builder => builder.UseSetting("FLEXGET_TRUSTED_PROXY_NETWORK", ""));
            using var client = untrustedFactory.CreateClient();
            var response = await untrustedFactory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(address);
                context.Request.Scheme = "http"; context.Request.Host = new HostString("localhost");
                context.Request.Path = "/api/auth/csrf";
                context.Request.Headers["X-Forwarded-Proto"] = "https";
                context.Request.Headers["X-Forwarded-Host"] = "forged.invalid";
            });
            Assert.Equal("http", response.Request.Scheme); Assert.Equal("localhost", response.Request.Host.Value);
            Assert.DoesNotContain("; secure", response.Response.Headers.SetCookie.ToString());
        }
    }
}
