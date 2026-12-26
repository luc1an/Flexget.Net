using System.Net;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ProxyTests
    {
        [Fact]
        public async Task UnknownProxyCannotForgeHttpsOrHost()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = factory.CreateHttpsClient();
            var response = await factory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");
                context.Request.Scheme = "http";
                context.Request.Host = new HostString("localhost");
                context.Request.Path = "/api/auth/csrf";
                context.Request.Headers["X-Forwarded-Proto"] = "https";
                context.Request.Headers["X-Forwarded-Host"] = "forged.invalid";
            });
            Assert.Equal(200, response.Response.StatusCode);
            Assert.Equal("http", response.Request.Scheme);
            Assert.Equal("localhost", response.Request.Host.Value);
            Assert.DoesNotContain("; secure", response.Response.Headers.SetCookie.ToString());
        }

        [Fact]
        public async Task TrustedProxyCanForwardHttpsForSecureAntiforgeryCookies()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = factory.CreateHttpsClient();
            var response = await factory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("10.42.0.5");
                context.Request.Headers["X-Forwarded-Host"] = "flexget.example.com:8443";
                context.Request.Scheme = "http";
                context.Request.Host = new HostString("localhost");
                context.Request.Path = "/api/auth/csrf";
                context.Request.Headers["X-Forwarded-Proto"] = "https";
            });
            Assert.Equal(200, response.Response.StatusCode);
            Assert.Equal("https", response.Request.Scheme);
            Assert.Equal("flexget.example.com:8443", response.Request.Host.Value);
            Assert.Contains("; secure", response.Response.Headers.SetCookie.ToString());
        }

        [Fact]
        public async Task UnknownProxyCannotOverrideHttpsScheme()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = factory.CreateHttpsClient();
            var response = await factory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");
                context.Request.Scheme = "https";
                context.Request.Host = new HostString("localhost");
                context.Request.Path = "/api/auth/csrf";
                context.Request.Headers["X-Forwarded-Proto"] = "http";
            });
            Assert.Equal(200, response.Response.StatusCode);
            Assert.Equal("https", response.Request.Scheme);
        }
    }
}
