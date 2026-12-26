using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class AspireCookieTests
{
    [Theory]
    [InlineData("Development", "one", "FlexGet.Aspire.one")]
    [InlineData("Development", "two", "FlexGet.Aspire.two")]
    [InlineData("Production", "one", "FlexGet")]
    public async Task HttpsCookiesKeepSecurityAttributesAndProductionNames(string environment, string instance, string prefix)
    {
        using var fixture = new ApiFixture();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("FLEXGET_ASPIRE_ISOLATED", "1");
            builder.UseSetting("FLEXGET_ASPIRE_INSTANCE", instance);
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var csrf = await client.GetAsync("/api/auth/csrf");
        var csrfCookie = Assert.Single(csrf.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-" + prefix + ".Csrf=", csrfCookie);
        Assert.Contains("secure", csrfCookie); Assert.Contains("httponly", csrfCookie); Assert.Contains("samesite=strict", csrfCookie);
        var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var authCookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-" + prefix + ".Auth=", authCookie);
        Assert.Contains("secure", authCookie); Assert.Contains("httponly", authCookie); Assert.Contains("samesite=strict", authCookie);
        using var logout = await client.PostAsync("/api/auth/logout", null);
        // A pre-login CSRF token cannot authorize a signed-in user's mutation.
        Assert.Equal(HttpStatusCode.BadRequest, logout.StatusCode);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("one\n")]
    [InlineData("")]
    public void DevelopmentCookieIdentityMustBeValidated(string instance)
    {
        using var fixture = new ApiFixture();
        using var factory = fixture.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("FLEXGET_ASPIRE_ISOLATED", "1");
            builder.UseSetting("FLEXGET_ASPIRE_INSTANCE", instance);
        });
        Assert.Equal("development-instance-invalid", Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message);
    }
}
