using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Notifications;
using FlexGet.Scheduling;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduledExecutionTests
{
    [Fact]
    public async Task RecoveryApiRetiresUncertaintyWithoutRepeatingExternalEffectsAndPreservesHistory()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        File.WriteAllText(h.Fixture.YamlPath, File.ReadAllText(h.Fixture.YamlPath).Replace("transmission: true", "transmission: true, notify: {task: {via: [{email: {}}]}}"));
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client, trigger: new { kind = "interval", intervalSeconds = 60, anchorUtc = h.Clock.Now })).GetProperty("id").GetString()!;
        await GrantManaged(client, id); h.Notifier.Status = NotificationStatus.Interrupted;
        h.Clock.Now += TimeSpan.FromSeconds(60);
        var claim = h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint);
        var occurrence = await h.Coordinator.ExecuteScheduled(new(owner), claim, default);
        Assert.Equal(ScheduleOccurrenceState.ReconciliationRequired, occurrence.State);
        string url = $"/api/schedules/recovery/{occurrence.Id}";
        var queue = await Response(await client.GetAsync("/api/schedules/recovery?limit=1")); Assert.Equal(1, queue.GetArrayLength());
        Assert.Equal(0, (await Response(await client.GetAsync($"/api/schedules/recovery?afterId={occurrence.Id}&limit=1"))).GetArrayLength());
        await Response(await client.GetAsync("/api/schedules/recovery?limit=101"), HttpStatusCode.BadRequest);
        var before = await Response(await client.GetAsync(url)); long version = before.GetProperty("version").GetInt64();
        Assert.True(before.GetProperty("active").GetBoolean()); Assert.True(before.GetProperty("reservationCount").GetInt64() > 0);
        var reservations = await Response(await client.GetAsync(url + "/reservations")); Assert.True(reservations.GetArrayLength() > 0);
        string receipt = JsonSerializer.Serialize(h.Store.Get(owner, occurrence.ExecutionId!));
        string key = Guid.NewGuid().ToString("N");
        object Input(long v, bool explicitAction = true) => new { expectedVersion = v, requestId = key, reason = "investigating-externally", acknowledge = explicitAction };
        await Response(await client.PostAsJsonAsync(url + "/acknowledge", Input(version, false)), HttpStatusCode.BadRequest);
        await Response(await client.PostAsJsonAsync(url + "/acknowledge", Input(version - 1)), HttpStatusCode.Conflict);
        var requests = await Task.WhenAll(client.PostAsJsonAsync(url + "/acknowledge", Input(version)), client.PostAsJsonAsync(url + "/acknowledge", Input(version)));
        var ack = await Response(requests[0]); Assert.Equal(ack.GetRawText(), (await Response(requests[1])).GetRawText());
        Assert.Equal(owner, ack.GetProperty("actor").GetString());
        await Response(await client.PostAsJsonAsync(url + "/acknowledge", new { expectedVersion = version, requestId = Guid.NewGuid().ToString("N"), reason = "operator-review", acknowledge = true }), HttpStatusCode.Conflict);
        Assert.Equal(0, (await Response(await client.GetAsync("/api/schedules/recovery"))).GetArrayLength());
        var after = await Response(await client.GetAsync(url)); Assert.False(after.GetProperty("active").GetBoolean());
        Assert.Equal(before.GetProperty("occurrence").GetRawText(), after.GetProperty("occurrence").GetRawText());
        Assert.Equal(reservations.GetRawText(), (await Response(await client.GetAsync(url + "/reservations"))).GetRawText());
        Assert.Equal(version + 1, (await Response(await client.GetAsync(url + "/audit"))).GetArrayLength());
        Assert.Equal(receipt, JsonSerializer.Serialize(h.Store.Get(owner, occurrence.ExecutionId!)));
        var history = await Response(await client.GetAsync($"/api/management/history/{occurrence.ExecutionId}"));
        Assert.True(history.GetProperty("execution").GetProperty("scheduledRecovery").GetProperty("acknowledged").GetBoolean());
        Assert.False(history.GetProperty("execution").GetProperty("scheduledRecovery").GetProperty("active").GetBoolean());
        Assert.Equal(after.GetRawText(), (await Response(await client.GetAsync($"/api/execution/history/{occurrence.ExecutionId}/schedule-recovery"))).GetRawText());
        Assert.Equal(ScheduleClaimStatus.Existing, h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint).Status);
        await h.Factory.Services.GetRequiredService<ScheduleDispatcher>().PollAsync(default);
        Assert.Equal(1, rpc.Adds); Assert.Equal(1, h.Acquirer.Calls); Assert.Equal(1, h.Notifier.Calls);
    }

    [Fact]
    public async Task RecoveryApiRequiresAuthenticationCsrfAndExactOwner()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); string owner = await Account(h);
        string id = (await SendCreate(client)).GetProperty("id").GetString()!;
        var occurrence = h.Store.ClaimOccurrence(owner, id, 1, h.Clock.Now, h.Fingerprint).Occurrence!;
        string url = $"/api/schedules/recovery/{occurrence.Id}";
        var input = new { expectedVersion = 1, requestId = Guid.NewGuid().ToString("N"), reason = "no-replay-requested", acknowledge = true };
        using var anonymous = AnonymousClient(h); await RssSimulationTests.Token(anonymous);
        foreach (string path in new[] { "/api/schedules/recovery", url, url + "/audit", url + "/reservations" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(url + "/acknowledge", input)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url + "/acknowledge", input)).StatusCode);
        using (var scope = h.Factory.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().CreateAsync(new IdentityUser("recovery-other"), ApiFixture.Password)).Succeeded);
        using var other = AnonymousClient(h); await RssSimulationTests.Token(other);
        Assert.Equal(HttpStatusCode.OK, (await other.PostAsJsonAsync("/api/auth/login", new { username = "recovery-other", password = ApiFixture.Password })).StatusCode);
        await RssSimulationTests.Token(other);
        Assert.Equal(0, (await Response(await other.GetAsync("/api/schedules/recovery"))).GetArrayLength());
        foreach (string suffix in new[] { "", "/audit", "/reservations" }) await Response(await other.GetAsync(url + suffix), HttpStatusCode.NotFound);
        await Response(await other.PostAsJsonAsync(url + "/acknowledge", input), HttpStatusCode.NotFound);
        Assert.Null(h.Store.GetRecovery(owner, occurrence.Id)!.Acknowledgement); Assert.Equal(0, rpc.Adds);
    }

    [Fact]
    public async Task LegacyScheduleProjectionUsesCanonicalAuthorityAndTerminalRevocationIsObservation()
    {
        await using var rpc = await ControlledExecutionTests.Rpc.Start(); using var h = new Harness(rpc, true); await StopAutomatic(h);
        using var client = await ManagedClient(h); var schedule = await SendCreate(client); string id = schedule.GetProperty("id").GetString()!;
        async Task Check(string state)
        {
            var authority = await Response(await client.GetAsync($"/api/schedules/{id}/authorization"));
            var legacy = await Response(await client.GetAsync("/api/management/schedule"));
            var item = legacy.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("task").GetString() == "fixture_task");
            Assert.Equal(state, authority.GetProperty("state").GetString()); Assert.Equal(state, item.GetProperty("grantStatus").GetString());
            Assert.Equal(authority.GetProperty("effective").GetBoolean(), item.GetProperty("authorizationEffective").GetBoolean());
            Assert.Equal((await Response(await client.GetAsync($"/api/schedules/{id}"))).GetRawText(), item.GetProperty("schedule").GetRawText());
        }
        await Check("Absent"); var grant = await GrantManaged(client, id); await Check("Active");
        File.AppendAllText(h.Fixture.YamlPath, "\n# changed scope"); await Check("Stale");
        await Response(await client.PutAsJsonAsync($"/api/schedules/{id}", new { expectedRevision = 1, enabled = false, trigger = Interval() })); await Check("Invalidated");
        string owner = await Account(h); long version = h.Store.GetScheduleAuthority(owner, id).Version;
        int count = h.Store.ListGrantTransitions(owner, id).Count;
        var terminal = await Response(await client.PostAsJsonAsync($"/api/schedules/{id}/grants/{grant.GetProperty("id").GetString()}/revoke", new { expectedAuthorizationVersion = 0 }));
        Assert.Equal("Invalidated", terminal.GetProperty("state").GetString()); Assert.Equal(version, h.Store.GetScheduleAuthority(owner, id).Version);
        Assert.Equal(count, h.Store.ListGrantTransitions(owner, id).Count); await Check("Invalidated");
    }
}
