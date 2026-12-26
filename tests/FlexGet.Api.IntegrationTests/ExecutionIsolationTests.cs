using FlexGet.Core.Execution;
using FlexGet.Worker;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class ExecutionIsolationTests
    {
        [Fact]
        public async Task ProductionHostHasNoExecutionServicesOrMutatingTaskRoutes()
        {
            using var fixture = new ApiFixture();
            using var factory = fixture.CreateFactory();
            using var client = await SeriesEndpointTests.Login(factory);
            Assert.Null(factory.Services.GetService<TaskRunner>());
            Assert.Null(factory.Services.GetService<TaskCoordinator>());
            Assert.Empty(factory.Services.GetServices<ITaskPlugin>());
            Assert.DoesNotContain(typeof(Program).Assembly.GetReferencedAssemblies(), assembly => assembly.Name == "FlexGet.Simulation");
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
            foreach (var path in new[] { "/api/tasks/execute", "/api/tasks/fixture_task", "/api/tasks", "/api/simulation", "/api/templates/compile", "/api/rss/parse", "/api/quality/parse", "/api/series/parse", "/api/pipeline/run", "/api/stateful/evaluate", "/api/config/preview", "/api/decisions/preview" })
            {
                using var response = await client.PostAsync(path, null);
                Assert.Contains((int)response.StatusCode, new[] { 404, 405 });
            }
        }
    }
}
