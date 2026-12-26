using System.Net;
using System.Net.Http.Json;
using FlexGet.Api;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class VersionTests
    {
        [Fact]
        public async Task VersionRequiresAuthentication()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = factory.CreateHttpsClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/version")).StatusCode);
        }
        [Fact]
        public async Task VersionIsImmutableBuildMetadataAndNeverCached()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var client = factory.CreateHttpsClient();
            var csrf = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/auth/csrf");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "fixture-admin", password = ApiFixture.Password }); login.EnsureSuccessStatusCode();
            using var response = await client.GetAsync("/api/version"); response.EnsureSuccessStatusCode(); Assert.True(response.Headers.CacheControl!.NoStore);
            var info = await response.Content.ReadFromJsonAsync<BuildInformation>(); Assert.Equal(BuildInformation.Current, info);
            Assert.Matches(@"^\d+\.\d+\.\d+", info!.ApplicationVersion); Assert.Equal("3.22.6", info.UpstreamReferenceVersion);
            Assert.Equal(info.Commit == "unknown" ? "unknown" : info.Commit[..7], info.ShortCommit); Assert.NotNull(info.BuildDate);
            Assert.Equal(info, await client.GetFromJsonAsync<BuildInformation>("/api/version"));
            var health = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/health"); Assert.Equal(info.ApplicationVersion, health.GetProperty("version").GetString());
        }
    }
}
