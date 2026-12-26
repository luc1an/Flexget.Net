using FlexGet.Scheduling;
using Microsoft.AspNetCore.Identity;

namespace FlexGet.Api.Execution;

/// <summary>Owner is the existing ASP.NET Identity user ID, never a browser session.</summary>
public sealed record ScheduledExecutionOwner(string UserId);

/// <summary>Verify a current, revocable standing grant for this owner, schedule and revision.
/// Implementations must not infer consent from account existence or a previous manual confirmation.</summary>
public interface IScheduledExecutionAuthorization
{
    bool IsAuthorized(ScheduledExecutionOwner owner, ScheduleOccurrence occurrence, CancellationToken cancellation);
}

/// <summary>Fresh Identity account check and persisted standing consent. Handoff rechecks the
/// grant under the receipt transaction to serialize execution against revocation.</summary>
internal sealed class ScheduledExecutionAuthorization(IServiceScopeFactory scopes, IScheduleGrantRepository grants) : IScheduledExecutionAuthorization
{
    public bool IsAuthorized(ScheduledExecutionOwner owner, ScheduleOccurrence occurrence, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = users.FindByIdAsync(owner.UserId).GetAwaiter().GetResult();
        if (user is null || users.IsLockedOutAsync(user).GetAwaiter().GetResult()) return false;
        cancellation.ThrowIfCancellationRequested();
        return grants.HasStandingGrant(owner.UserId, occurrence, cancellation);
    }
}

public interface IScheduledExecutionStore
{
    ScheduleOccurrence BeginScheduledExecution(ScheduledExecutionOwner owner, ScheduleClaimResult claim,
        string fingerprint, ExecutionRecord receipt, bool notificationsRequired, CancellationToken cancellation = default);
    ScheduleOccurrence FinishScheduledExecution(string owner, string occurrenceId, ExecutionRecord receipt);
    void RequireScheduledReconciliation(string owner, string occurrenceId);
    ScheduleOccurrence AcknowledgeScheduledRecovery(string owner, string occurrenceId, ScheduleOccurrenceState expected);
}
