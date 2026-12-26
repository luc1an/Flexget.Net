using FlexGet.Api.Execution;
using FlexGet.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private static ScheduleGrant Grant(Ledger f, string? requestId = null, long version = 0, long revision = 1, string fingerprint = Fingerprint) =>
        f.Store.CreateScheduleGrant("owner", "series-hourly", revision, fingerprint, version, requestId ?? Guid.NewGuid().ToString("N"));

    [Fact]
    public void HandoffCannotBeAuthorizedByAClaimWithoutDurableConsent()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); f.Clock.Now = Anchor.AddHours(1);
        var claim = f.Store.ClaimOccurrence("owner", "series-hourly", 1, f.Clock.Now, Fingerprint);
        Assert.Equal(ScheduleLedgerCodes.DispatchUnauthorized, Assert.Throws<ScheduleLedgerException>(() =>
            f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true)).Code);
        Assert.Null(f.Store.Get("owner", "scheduled")); Assert.Null(f.Store.Registration("owner", "scheduled"));
        Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Occurrence!.Id));
    }

    [Fact]
    public void IdempotentGrantRequestsNeverResurrectRevokedAuthorityAcrossRestart()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); string key = Guid.NewGuid().ToString("N");
        var grant = Grant(f, key); Assert.Equal(grant, Grant(f, key));
        Assert.Equal(1, f.Store.GetScheduleAuthority("owner", "series-hourly").Version);
        f.Restart(); Assert.Equal(grant, f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        var revoked = f.Store.RevokeScheduleGrant("owner", "series-hourly", grant.Id, 1);
        Assert.Equal(revoked, f.Store.RevokeScheduleGrant("owner", "series-hourly", grant.Id, 1));
        Assert.Equal(revoked, Grant(f, key)); f.Restart(); Assert.Equal(revoked, Grant(f, key));
        Assert.Null(f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        Assert.Equal(new[] { ScheduleGrantState.Active, ScheduleGrantState.Revoked }, f.Store.ListGrantTransitions("owner", "series-hourly").Select(a => a.To));
        Assert.Throws<ScheduleLedgerException>(() => Grant(f, version: 1));
        var reauthorized = Grant(f, version: 2); Assert.NotEqual(grant.Id, reauthorized.Id);
        Assert.Equal(3, f.Store.GetScheduleAuthority("owner", "series-hourly").Version);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("trigger")]
    [InlineData("fingerprint")]
    public void MaterialChangesAtomicallyInvalidateGrants(string change)
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var grant = Grant(f);
        if (change == "delete") f.Store.DeleteSchedule("owner", "series-hourly", 1);
        else f.Store.UpdateSchedule(Definition() with { Enabled = change != "disable", Trigger = change == "trigger" ? new IntervalTrigger(7200, Anchor) : Definition().Trigger }, change == "fingerprint" ? ChangedFingerprint : Fingerprint);
        Assert.Null(f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        Assert.Equal(ScheduleGrantState.Invalidated, Assert.Single(f.Store.ListScheduleGrants("owner", "series-hourly")).State);
        Assert.Equal(grant.Id, f.Store.ListGrantTransitions("owner", "series-hourly")[1].GrantId);
        Assert.Equal(2, f.Store.GetScheduleAuthority("owner", "series-hourly").Version);
        f.Restart(); Assert.Null(f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
    }

    [Fact]
    public void ExactNoOpPreservesConsentButDisabledAndDeletedScopesCannotBeGranted()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var grant = Grant(f);
        f.Store.UpdateSchedule(Definition(), Fingerprint); Assert.Equal(grant, f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        f.Store.UpdateSchedule(Definition() with { Enabled = false }, Fingerprint);
        Assert.Throws<ScheduleLedgerException>(() => Grant(f, version: 2, revision: 2));
        f.Store.DeleteSchedule("owner", "series-hourly", 2);
        Assert.Throws<ScheduleLedgerException>(() => Grant(f, version: 2, revision: 3));
    }

    [Fact]
    public void GrantOwnershipScopeAndPaginationAreEnforced()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var grant = Grant(f);
        Assert.Empty(f.Store.ListScheduleGrants("other", "series-hourly")); Assert.Empty(f.Store.ListGrantTransitions("other", "series-hourly"));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.GetScheduleAuthority("other", "series-hourly"));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.RevokeScheduleGrant("other", "series-hourly", grant.Id, 1));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.CreateScheduleGrant("other", "series-hourly", 1, Fingerprint, 0, Guid.NewGuid().ToString("N")));
        Assert.Throws<ScheduleLedgerException>(() => f.Store.ListScheduleGrants("owner", "series-hourly", limit: 101));
        Assert.Empty(f.Store.ListGrantTransitions("owner", "series-hourly", afterSequence: 1));
        Assert.Throws<SqliteException>(() => f.Sql($"INSERT INTO schedule_grants VALUES('bad','series-hourly','other','series',1,'{Fingerprint}','Active',0,0,NULL)"));
    }

    [Fact]
    public async Task ConcurrentGrantRequestsProduceOneEffectiveGrant()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        string Attempt() { try { return Grant(f).State.ToString(); } catch (ScheduleLedgerException e) { return e.Code; } }
        var results = await Task.WhenAll(Task.Run(Attempt), Task.Run(Attempt));
        Assert.Single(results, s => s == "Active"); Assert.Single(f.Store.ListScheduleGrants("owner", "series-hourly"));
        Assert.Single(f.Store.ListGrantTransitions("owner", "series-hourly"));
    }

    [Fact]
    public async Task GrantRacingRevocationCannotUseAStaleAuthorizationVersion()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var grant = Grant(f);
        var create = Task.Run(() => Assert.Throws<ScheduleLedgerException>(() => Grant(f, version: 1)));
        var revoke = Task.Run(() => f.Store.RevokeScheduleGrant("owner", "series-hourly", grant.Id, 1));
        await Task.WhenAll(create, revoke);
        Assert.Equal(ScheduleGrantState.Revoked, (await revoke).State);
        Assert.Null(f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        Assert.Single(f.Store.ListScheduleGrants("owner", "series-hourly"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationAndAdmissionHaveOneSqliteTransactionOrder(bool admissionFirst)
    {
        using var f = new Ledger(); var claim = DispatchClaim(f);
        var grant = f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant!;
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); using var contender = new ManualResetEventSlim();
        int reads = 0;
        f.Clock.OnRead = () => { if (Interlocked.Increment(ref reads) == (admissionFirst ? 2 : 1)) { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(15))); } };
        Task? first = null; Task? second = null;
        try
        {
            if (admissionFirst) first = Task.Run(() => f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true));
            else first = Task.Run(() => f.Store.RevokeScheduleGrant("owner", "series-hourly", grant.Id, 1));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            second = Task.Run(() =>
            {
                contender.Set();
                if (admissionFirst) f.Store.RevokeScheduleGrant("owner", "series-hourly", grant.Id, 1);
                else Assert.Equal(ScheduleLedgerCodes.DispatchUnauthorized, Assert.Throws<ScheduleLedgerException>(() =>
                    f.Store.BeginScheduledExecution(new("owner"), claim, Fingerprint, DispatchReceipt(), true)).Code);
            });
            Assert.True(contender.Wait(TimeSpan.FromSeconds(10))); release.Set(); await Task.WhenAll(first, second);
        }
        finally { release.Set(); if (first is not null) await first; if (second is not null) await second; f.Clock.OnRead = null; }
        Assert.Null(f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        Assert.Equal(admissionFirst ? ScheduleOccurrenceState.Running : ScheduleOccurrenceState.Claimed, f.Store.GetOccurrence("owner", claim.Occurrence!.Id)!.State);
        Assert.Equal(admissionFirst ? 1 : 0, f.Scalar("SELECT count(*) FROM executions"));
        Assert.Equal(admissionFirst ? 1 : 0, f.Scalar("SELECT count(*) FROM schedule_execution_authorizations"));
    }

    [Fact]
    public void GrantAuditFailuresRollBackGrantAndScheduleChanges()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint);
        f.Sql("CREATE TRIGGER fail_grant BEFORE INSERT ON schedule_grant_transitions BEGIN SELECT RAISE(ABORT,'test'); END");
        Assert.Throws<SqliteException>(() => Grant(f)); Assert.Empty(f.Store.ListScheduleGrants("owner", "series-hourly"));
        f.Sql("DROP TRIGGER fail_grant"); var grant = Grant(f);
        f.Sql("CREATE TRIGGER fail_grant BEFORE INSERT ON schedule_grant_transitions BEGIN SELECT RAISE(ABORT,'test'); END");
        Assert.Throws<SqliteException>(() => f.Store.UpdateSchedule(Definition() with { Enabled = false }, Fingerprint));
        Assert.Equal(1, f.Store.GetSchedule("owner", "series-hourly")!.Definition.Revision);
        Assert.Equal(grant, f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        Assert.Throws<SqliteException>(() => f.Store.RevokeScheduleGrant("owner", "series-hourly", grant.Id, 1));
        Assert.Equal(grant, f.Store.GetScheduleAuthority("owner", "series-hourly").ActiveGrant);
        Assert.Single(f.Store.ListGrantTransitions("owner", "series-hourly"));
    }

    [Fact]
    public void VersionTwoMigrationPreservesReceiptsOccurrencesAndNotificationEvidenceWithoutConsent()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        f.Store.Save("owner", DispatchReceipt() with { Status = "completed", FinishedAt = Anchor.AddHours(1), Entries = [new("E1", "Show", "accepted", "submitted", "fixture")] });
        f.Store.SaveIntent("owner", new("scheduled", "entries.0", "email", "E1", Anchor));
        f.Store.SaveAttempt("owner", new("scheduled", "entries.0", "email", "E1", "delivered", StartedAt: Anchor, FinishedAt: Anchor));
        Assert.True(f.Store.Reserve([f.Store.Identity("migration-reservation")], "scheduled", "E1", new string('a', 40), "fixture"));
        f.Sql("DROP TABLE schedule_execution_authorizations; DROP TABLE schedule_grant_transitions; DROP TABLE schedule_grants; DROP INDEX schedule_grant_binding; UPDATE schedule_schema SET version=2");
        using (var read = new ExecutionHistoryStore(Config(f.Path), readOnly: true))
        {
            Assert.NotNull(read.Get("owner", "scheduled"));
            Assert.Throws<ScheduleLedgerException>(() => read.GetScheduleAuthority("owner", "series-hourly"));
            Assert.Equal(2, f.Scalar("SELECT version FROM schedule_schema"));
        }
        f.Restart(); Assert.Equal(4, f.Scalar("SELECT version FROM schedule_schema"));
        Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id)); Assert.Equal("completed", f.Store.Get("owner", "scheduled")!.Status);
        Assert.Empty(f.Store.ListScheduleGrants("owner", "series-hourly")); Assert.Single(f.Store.GetOccurrenceTransitions("owner", claim.Id));
        Assert.Equal("delivered", Assert.Single(f.Store.Attempts("owner", "scheduled")).Status);
        Assert.True(f.Store.HasIdentity(f.Store.Identity("migration-reservation")));
    }

    [Fact]
    public void FailedGrantMigrationRollsBackSchemaVersionAndRetainsOldData()
    {
        using var f = new Ledger(); f.Store.CreateSchedule(Definition(), Fingerprint); var claim = f.Claim();
        f.Sql("DROP TABLE schedule_execution_authorizations; DROP TABLE schedule_grant_transitions; DROP TABLE schedule_grants; DROP INDEX schedule_grant_binding; CREATE TABLE schedule_grants(wrong_column TEXT); UPDATE schedule_schema SET version=2");
        Assert.Throws<SqliteException>(() => f.Restart()); Assert.Equal(2, f.Scalar("SELECT version FROM schedule_schema"));
        Assert.Equal(1, f.Scalar("SELECT count(*) FROM schedule_occurrences"));
        f.Sql("DROP TABLE schedule_grants"); f.Restart(); Assert.Equal(claim, f.Store.GetOccurrence("owner", claim.Id));
    }
}
