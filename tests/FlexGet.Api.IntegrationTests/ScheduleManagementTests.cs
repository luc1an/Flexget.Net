using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.Scheduling;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduledExecutionTests
{
    private static object Interval(long seconds = 60) => new { kind = "interval", intervalSeconds = seconds, anchorUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
    private static async Task<JsonElement> Response(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using (response)
        {
            string text = await response.Content.ReadAsStringAsync(); Assert.Equal(expected, response.StatusCode);
            Assert.DoesNotContain("PRIVATE", text); Assert.DoesNotContain("fixture-secret", text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }
    private static async Task StopAutomatic(Harness h) => await h.Factory.Services.GetServices<IHostedService>().OfType<HostedScheduler>().Single().StopAsync(default);
    private static async Task<string> Account(Harness h)
    {
        using var scope = h.Factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync("fixture-admin"))!.Id;
    }
    private static async Task<HttpClient> ManagedClient(Harness h)
    {
        var client = await SeriesEndpointTests.Login(h.Factory);
        await RssSimulationTests.Token(client);
        return client;
    }
    private static HttpClient AnonymousClient(Harness h) => h.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    private static async Task<JsonElement> SendCreate(HttpClient client, bool enabled = true, object? trigger = null) =>
        await Response(await client.PostAsJsonAsync("/api/schedules", new { task = "fixture_task", enabled, trigger = trigger ?? Interval() }));
    private static async Task<JsonElement> GrantManaged(HttpClient client, string id, long revision = 1, long version = 0, string? requestId = null) =>
        await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants", new { expectedRevision = revision, expectedAuthorizationVersion = version, requestId = requestId ?? Guid.NewGuid().ToString("N"), authorize = true }));

    [Fact]
    public async Task AnonymousAndCsrfFailuresCannotCreateSchedulesOrGrants()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var anonymous = AnonymousClient(h);
        var csrf = await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/csrf"); anonymous.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/schedules")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/schedules", new { task = "fixture_task", enabled = true, trigger = Interval() })).StatusCode);
        using var authenticated = await ManagedClient(h);
        authenticated.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Assert.Equal(HttpStatusCode.BadRequest, (await authenticated.PostAsJsonAsync("/api/schedules", new { task = "fixture_task", enabled = true, trigger = Interval() })).StatusCode);
        Assert.Empty(h.Store.ListSchedules(await Account(h)));
    }

    [Fact]
    public async Task ManagementCrudUsesCurrentYamlAndOptimisticRevisionsWithoutAutomaticConsent()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h);
        var created = await SendCreate(client, false); string id = created.GetProperty("id").GetString()!;
        Assert.Equal(60, created.GetProperty("trigger").GetProperty("intervalSeconds").GetInt64());
        Assert.Equal(h.Fingerprint, created.GetProperty("configurationFingerprint").GetString());
        Assert.Equal(1, (await Response(await client.GetAsync("/api/schedules"))).GetArrayLength());
        var updated = await Response(await client.PutAsJsonAsync($"/api/schedules/{id}", new { expectedRevision = 1, enabled = true, trigger = new { kind = "cron", expression = "*/5 * * * *", timeZoneId = "Europe/Bucharest" } }));
        Assert.Equal(2, updated.GetProperty("revision").GetInt64());
        Assert.Equal("Europe/Bucharest", updated.GetProperty("trigger").GetProperty("timeZoneId").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/schedules/{id}", new { expectedRevision = 1, enabled = true, trigger = Interval() })).StatusCode);
        var authority = await Response(await client.GetAsync($"/api/schedules/{id}/authorization"));
        Assert.Equal(0, authority.GetProperty("version").GetInt64()); Assert.False(authority.GetProperty("effective").GetBoolean());
        Assert.Equal(JsonValueKind.Null, authority.GetProperty("activeGrant").ValueKind);
        Assert.Equal(2, (await Response(await client.GetAsync($"/api/schedules/{id}/revisions"))).GetArrayLength());
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/schedules/{id}") { Content = JsonContent.Create(new { expectedRevision = 2 }) };
        var deleted = await Response(await client.SendAsync(delete)); Assert.Equal(3, deleted.GetProperty("revision").GetInt64());
        Assert.NotEqual(JsonValueKind.Null, deleted.GetProperty("deletedAt").ValueKind);
        Assert.Equal(0, (await Response(await client.GetAsync("/api/schedules"))).GetArrayLength());
        Assert.Equal(3, (await Response(await client.GetAsync($"/api/schedules/{id}/revisions"))).GetArrayLength());
    }

    [Theory]
    [InlineData("interval", "", "", 59)]
    [InlineData("interval", "", "", 0)]
    [InlineData("cron", "bad cron", "UTC", 0)]
    [InlineData("cron", "* * * * *", "Unknown/PRIVATE", 0)]
    [InlineData("cron", "* * * * * *", "UTC", 0)]
    public async Task InvalidDefinitionsReturnSafeStructuredDiagnostics(string kind, string expression, string zone, long seconds)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h);
        object trigger = kind == "interval" ? Interval(seconds) : new { kind, expression, timeZoneId = zone };
        var invalid = await Response(await client.PostAsJsonAsync("/api/schedules", new { task = "fixture_task", enabled = true, trigger }), HttpStatusCode.BadRequest);
        Assert.Equal(ScheduleLedgerCodes.DefinitionInvalid, invalid.GetProperty("error").GetString());
        Assert.NotEqual(0, invalid.GetProperty("diagnostics").GetArrayLength()); Assert.Empty(h.Store.ListSchedules(await Account(h)));
    }

    [Fact]
    public async Task OwnershipCannotBeOverriddenAndDirectHistoryAndGrantIdsAreIsolated()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); var created = await SendCreate(client); string id = created.GetProperty("id").GetString()!;
        var grant = await GrantManaged(client, id); string grantId = grant.GetProperty("id").GetString()!;
        using (var scope = h.Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            Assert.True((await users.CreateAsync(new IdentityUser("second-owner"), ApiFixture.Password)).Succeeded);
        }
        using var other = AnonymousClient(h); var csrf = await other.GetFromJsonAsync<JsonElement>("/api/auth/csrf"); other.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await other.PostAsJsonAsync("/api/auth/login", new { username = "second-owner", password = ApiFixture.Password })).StatusCode);
        await RssSimulationTests.Token(other);
        Assert.Equal(0, (await Response(await other.GetAsync("/api/schedules"))).GetArrayLength());
        foreach (string suffix in new[] { "", "/authorization", "/grants", "/grant-transitions", "/revisions", "/occurrences", "/occurrences/unknown" })
            await Response(await other.GetAsync($"/api/schedules/{id}{suffix}"), HttpStatusCode.NotFound);
        await Response(await other.PostAsJsonAsync($"/api/schedules/{id}/grants/{grantId}/revoke", new { expectedAuthorizationVersion = 1 }), HttpStatusCode.NotFound);
        await Response(await other.PutAsJsonAsync($"/api/schedules/{id}", new { expectedRevision = 1, enabled = false, trigger = Interval() }), HttpStatusCode.NotFound);
        await Response(await other.PostAsJsonAsync("/api/schedules", new { task = "fixture_task", enabled = true, trigger = Interval(), owner = await Account(h) }), HttpStatusCode.BadRequest);
        await Response(await other.GetAsync($"/api/schedules?owner={await Account(h)}"), HttpStatusCode.BadRequest);
        Assert.Equal(1, h.Store.GetScheduleAuthority(await Account(h), id).Version);
    }

    [Fact]
    public async Task ExplicitGrantRevocationRetriesAndScopeInvalidationAreAuditedThroughApi()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string id = (await SendCreate(client)).GetProperty("id").GetString()!;
        await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants", new { expectedRevision = 1, expectedAuthorizationVersion = 0, requestId = Guid.NewGuid().ToString("N"), authorize = false }), HttpStatusCode.BadRequest);
        string key = Guid.NewGuid().ToString("N"); var grant = await GrantManaged(client, id, requestId: key);
        Assert.Equal("Active", grant.GetProperty("state").GetString()); Assert.Equal(grant.GetProperty("id").GetString(), (await GrantManaged(client, id, requestId: key)).GetProperty("id").GetString());
        Assert.True((await Response(await client.GetAsync($"/api/schedules/{id}/authorization"))).GetProperty("effective").GetBoolean());
        string grantId = grant.GetProperty("id").GetString()!;
        var revoked = await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants/{grantId}/revoke", new { expectedAuthorizationVersion = 1 }));
        Assert.Equal("Revoked", revoked.GetProperty("state").GetString());
        Assert.Equal("Revoked", (await GrantManaged(client, id, requestId: key)).GetProperty("state").GetString());
        Assert.False((await Response(await client.GetAsync($"/api/schedules/{id}/authorization"))).GetProperty("effective").GetBoolean());
        var reauthorized = await GrantManaged(client, id, version: 2);
        File.AppendAllText(h.Fixture.YamlPath, "\n# scope changed");
        Assert.False((await Response(await client.GetAsync($"/api/schedules/{id}/authorization"))).GetProperty("effective").GetBoolean());
        await Response(await client.PutAsJsonAsync($"/api/schedules/{id}", new { expectedRevision = 1, enabled = true, trigger = Interval() }));
        var grants = await Response(await client.GetAsync($"/api/schedules/{id}/grants"));
        Assert.Equal(2, grants.GetArrayLength()); Assert.Contains(grants.EnumerateArray(), g => g.GetProperty("id").GetString() == reauthorized.GetProperty("id").GetString() && g.GetProperty("state").GetString() == "Invalidated");
        Assert.Equal(4, (await Response(await client.GetAsync($"/api/schedules/{id}/grant-transitions"))).GetArrayLength());
        await Response(await client.GetAsync($"/api/schedules/{id}/grant-transitions?limit=101"), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("revoked")]
    [InlineData("changed-yaml")]
    [InlineData("removed-task")]
    [InlineData("locked")]
    [InlineData("deleted-user")]
    public async Task RealProductionVerifierControlsDispatcherWithZeroUnauthorizedEffects(string scenario)
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true", "transmission: true, notify: {task: {via: [{email: {}}]}}"));
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client, trigger: new { kind = "interval", intervalSeconds = 60, anchorUtc = h.Clock.Now })).GetProperty("id").GetString()!;
        var grant = await GrantManaged(client, id);
        if (scenario == "revoked") await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants/{grant.GetProperty("id").GetString()}/revoke", new { expectedAuthorizationVersion = 1 }));
        if (scenario == "changed-yaml") File.AppendAllText(h.Fixture.YamlPath, "\n# changed authorization scope");
        if (scenario == "removed-task") File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("fixture_task:", "other_task:"));
        if (scenario is "locked" or "deleted-user")
        {
            using var scope = h.Factory.Services.CreateScope(); var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(); var user = (await users.FindByIdAsync(owner))!;
            if (scenario == "locked") Assert.True((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
            else Assert.True((await users.DeleteAsync(user)).Succeeded);
        }
        var dispatcher = new ScheduleDispatcher((IScheduleDiscovery)h.Store, h.Store, h.Coordinator, h.Store, new ScheduleEvaluator(), h.Clock, NullLogger<ScheduleDispatcher>.Instance);
        dispatcher.StartObservation(); h.Clock.Now += TimeSpan.FromSeconds(60); await dispatcher.PollAsync(default);
        var occurrence = Assert.Single(h.Store.ListScheduleOccurrences(owner, id));
        Assert.Equal(scenario == "valid" ? ScheduleOccurrenceState.Finished : scenario == "changed-yaml" ? ScheduleOccurrenceState.Skipped : ScheduleOccurrenceState.Blocked, occurrence.State);
        Assert.Equal(scenario == "valid" ? 1 : 0, rpc.Adds); Assert.Equal(scenario == "valid" ? 1 : 0, h.Acquirer.Calls);
        Assert.Equal(scenario == "valid" ? 1 : 0, h.Notifier.Calls);
        h.Clock.Now += TimeSpan.FromSeconds(10); await dispatcher.PollAsync(default); Assert.Equal(scenario == "valid" ? 1 : 0, rpc.Adds);
        if (scenario == "valid")
        {
            var detail = await Response(await client.GetAsync($"/api/schedules/{id}/occurrences/{occurrence.Id}"));
            Assert.Equal(grant.GetProperty("id").GetString(), detail.GetProperty("authorizationGrantId").GetString());
            await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants/{grant.GetProperty("id").GetString()}/revoke", new { expectedAuthorizationVersion = 1 }));
            h.Clock.Now += TimeSpan.FromSeconds(50); await dispatcher.PollAsync(default);
            Assert.Equal(2, h.Store.ListScheduleOccurrences(owner, id).Count); Assert.Equal(1, rpc.Adds);
            Assert.Equal(1, h.Notifier.Calls);
        }
    }

    [Fact]
    public async Task ApiConcurrentGrantAndRevokeRequestsRequireCurrentAuthorizationVersion()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client)).GetProperty("id").GetString()!;
        object Request(long version) => new { expectedRevision = 1, expectedAuthorizationVersion = version, requestId = Guid.NewGuid().ToString("N"), authorize = true };
        var first = client.PostAsJsonAsync($"/api/schedules/{id}/grants", Request(0));
        var second = client.PostAsJsonAsync($"/api/schedules/{id}/grants", Request(0));
        var results = await Task.WhenAll(first, second);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK); Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        foreach (var response in results) response.Dispose();
        var grant = h.Store.GetScheduleAuthority(owner, id).ActiveGrant!;
        var creating = client.PostAsJsonAsync($"/api/schedules/{id}/grants", Request(1));
        var revoking = client.PostAsJsonAsync($"/api/schedules/{id}/grants/{grant.Id}/revoke", new { expectedAuthorizationVersion = 1 });
        using var createResult = await creating; using var revokeResult = await revoking;
        Assert.Equal(HttpStatusCode.Conflict, createResult.StatusCode); Assert.Equal(HttpStatusCode.OK, revokeResult.StatusCode);
        Assert.Null(h.Store.GetScheduleAuthority(owner, id).ActiveGrant);
        Assert.Equal(2, h.Store.ListGrantTransitions(owner, id).Count); Assert.Single(h.Store.ListScheduleGrants(owner, id));
    }

    [Fact]
    public async Task ChangedYamlRequiresRevisionRefreshAndNewExplicitConsent()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string id = (await SendCreate(client)).GetProperty("id").GetString()!;
        File.AppendAllText(h.Fixture.YamlPath, "\n# new scope");
        await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants", new { expectedRevision = 1, expectedAuthorizationVersion = 0, requestId = Guid.NewGuid().ToString("N"), authorize = true }), HttpStatusCode.Conflict);
        Assert.Empty(h.Store.ListScheduleGrants(await Account(h), id));
        await Response(await client.PutAsJsonAsync($"/api/schedules/{id}", new { expectedRevision = 1, enabled = true, trigger = Interval() }));
        var grant = await GrantManaged(client, id, revision: 2);
        Assert.Equal(2, grant.GetProperty("revision").GetInt64()); Assert.Equal(h.Fingerprint, grant.GetProperty("configurationFingerprint").GetString());
    }

    [Fact]
    public async Task RevocationAfterDurableAdmissionPreservesAdmittedExecutionAndItsGrantEvidence()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client, trigger: new { kind = "interval", intervalSeconds = 60, anchorUtc = h.Clock.Now })).GetProperty("id").GetString()!;
        var grant = await GrantManaged(client, id); string grantId = grant.GetProperty("id").GetString()!;
        int calls = 0;
        h.Feed.Before = () => { if (++calls == 1) h.Store.RevokeScheduleGrant(owner, id, grantId, 1); };
        h.Clock.Now += TimeSpan.FromSeconds(60); var claim = h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint);
        var result = await h.Coordinator.ExecuteScheduled(new(owner), claim, default);
        Assert.Equal(ScheduleOccurrenceState.Finished, result.State); Assert.Equal(1, rpc.Adds);
        Assert.Equal(grantId, h.Store.GetOccurrenceGrantId(owner, id, result.Id)); Assert.Null(h.Store.GetScheduleAuthority(owner, id).ActiveGrant);
        Assert.Equal(ScheduleGrantState.Revoked, Assert.Single(h.Store.ListScheduleGrants(owner, id)).State);
    }

    [Fact]
    public async Task RestartRestoresActiveAndRevokedConsentWithRealIdentityVerifier()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client, trigger: new { kind = "interval", intervalSeconds = 60, anchorUtc = h.Clock.Now })).GetProperty("id").GetString()!;
        var grant = await GrantManaged(client, id); h.Clock.Now += TimeSpan.FromSeconds(60);
        var claim = h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint);
        h.Store.Dispose();
        var services = h.Factory.Services; var config = services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        using (var active = new ExecutionHistoryStore(config, timeProvider: h.Clock))
        {
            var verifier = new ScheduledExecutionAuthorization(services.GetRequiredService<IServiceScopeFactory>(), active);
            Assert.True(verifier.IsAuthorized(new(owner), claim.Occurrence!, default));
            active.RevokeScheduleGrant(owner, id, grant.GetProperty("id").GetString()!, 1);
            Assert.False(verifier.IsAuthorized(new(owner), claim.Occurrence!, default));
        }
        using (var revoked = new ExecutionHistoryStore(config, timeProvider: h.Clock))
        {
            var verifier = new ScheduledExecutionAuthorization(services.GetRequiredService<IServiceScopeFactory>(), revoked);
            Assert.False(verifier.IsAuthorized(new(owner), claim.Occurrence!, default));
            Assert.Equal(ScheduleGrantState.Revoked, Assert.Single(revoked.ListScheduleGrants(owner, id)).State);
        }
        Assert.Equal(0, rpc.Adds); Assert.Equal(0, h.Notifier.Calls);
    }

    private sealed class RevokeAfterVerification(IScheduledExecutionAuthorization real, Action revoke) : IScheduledExecutionAuthorization
    {
        private int checks;
        public bool IsAuthorized(ScheduledExecutionOwner owner, ScheduleOccurrence occurrence, CancellationToken cancellation)
        {
            bool allowed = real.IsAuthorized(owner, occurrence, cancellation);
            if (allowed && ++checks == 2) revoke();
            return allowed;
        }
    }
    [Fact]
    public async Task RevocationAfterProductionVerificationStillBlocksAtomicAdmission()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client, trigger: new { kind = "interval", intervalSeconds = 60, anchorUtc = h.Clock.Now })).GetProperty("id").GetString()!;
        var grant = await GrantManaged(client, id); h.Clock.Now += TimeSpan.FromSeconds(60);
        var claim = h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint);
        var s = h.Factory.Services;
        var verifier = new RevokeAfterVerification(s.GetRequiredService<IScheduledExecutionAuthorization>(), () => h.Store.RevokeScheduleGrant(owner, id, grant.GetProperty("id").GetString()!, 1));
        var coordinator = new TaskExecutionCoordinator(s.GetRequiredService<RssSimulations>(), s.GetRequiredService<ImportedSources>(), s.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            h.Acquirer, h.Store, s.GetRequiredService<TransmissionSubmissionService>(), s.GetRequiredService<ExecutionGate>(), s.GetRequiredService<NativeStateStore>(),
            s.GetRequiredService<FlexGet.Notifications.NotificationService>(), s.GetRequiredService<ILogger<TaskExecutionCoordinator>>(), verifier);
        var result = await coordinator.ExecuteScheduled(new(owner), claim, default);
        Assert.Equal(ScheduleOccurrenceReason.Unauthorized, result.Reason); Assert.Null(result.ExecutionId);
        Assert.Equal(0, rpc.Adds); Assert.Equal(0, h.Feed.Calls); Assert.Equal(0, h.Acquirer.Calls); Assert.Empty(h.Store.List(owner));
    }
}
