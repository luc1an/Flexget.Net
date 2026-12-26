using System.Security.Claims;
using FlexGet.Api.Auth;
using FlexGet.Api.Execution;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.Authority;

internal sealed class AuthorityProblem(string code, int status = 409) : Exception(code)
{
    internal int Status => status;
}

internal sealed record PairingAdoptionRequest(string RequestId, string Revision, string ExpectedLedger, string Statement,
    string Reconciliation, bool StoresAreOneInstallation, bool CompletenessNotProven, bool Confirm);

/// <summary>
/// Installation authority and store pairing (S1D, S2A). Both are of the installation, not of an
/// owner or a series, and have their own operators.
/// </summary>
public static class AuthorityEndpoints
{
    public static void MapAuthority(this RouteGroupBuilder api)
    {
        static string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException();
        static IResult Error(string code, int status) => Results.Json(new { error = code }, statusCode: status);

        static async Task<IResult> Guard(Func<Task<object>> action)
        {
            try { return Results.Ok(await action()); }
            catch (AuthorityProblem e) { return Error(e.Message, e.Status); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            { return Error("authority-unavailable", 503); }
        }

        static async Task<IResult> Post<T>(HttpContext context, Func<T, Task<object>> action) where T : class
        {
            T? body;
            try { body = await context.Request.ReadFromJsonAsync<T>(); }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            { return Error("authority-input-invalid", 400); }
            return body is null ? Error("authority-input-invalid", 400) : await Guard(() => action(body));
        }

        // Reading it needs no writable or paired store.
        var pairing = api.MapGroup("/management/pairing").RequireAuthorization(InstallationOperators.Policy);
        pairing.MapGet("", (HttpContext context, CancellationToken _) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var stores = context.RequestServices.GetRequiredService<StorePairing>();
            return Guard(() => Task.FromResult<object>(new
            {
                status = stores.Inspect(),
                history = stores.History().Select(a => new { a.Operator, a.Revision, a.Statement, a.Reconciliation, a.At })
            }));
        });
        pairing.MapPost("/adopt", (HttpContext context, CancellationToken _) => Post<PairingAdoptionRequest>(context, async body =>
            await Adopt(context.RequestServices, Owner(context), body, context.RequestAborted)));

        // S1D: which history the installation executes from, and its one transition.
        var authority = api.MapGroup("/management/installation").RequireAuthorization(InstallationOperators.Policy);
        authority.MapGet("", (HttpContext context, CancellationToken _) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Guard(() => Task.FromResult(InstallationTransition.Read(context.RequestServices)));
        });
        authority.MapPost("/transition", (HttpContext context, CancellationToken _) => Post<InstallationTransitionRequest>(context, body =>
            InstallationTransition.Transition(Owner(context), Owner(context), body, context.RequestServices, context.RequestAborted)));
    }

    private static bool Text(string? value, int minimum, int maximum) =>
        value is not null && value.Trim().Length >= minimum && value.Length <= maximum && !value.Any(c => char.IsControl(c) && c is not ('\n' or '\r'));

    /// <summary>
    /// An installation operator's statement that two unpaired, used stores belong together
    /// (<see cref="StorePairing.Adopt"/>), recorded only while nothing executes.
    /// </summary>
    private static async Task<object> Adopt(IServiceProvider services, string operatorId, PairingAdoptionRequest request,
        CancellationToken cancellation)
    {
        if (!request.Confirm) throw new AuthorityProblem("authority-confirmation-required", 400);
        if (!Guid.TryParse(request.RequestId, out _)) throw new AuthorityProblem("authority-input-invalid", 400);
        if (!request.StoresAreOneInstallation || !request.CompletenessNotProven)
            throw new AuthorityProblem("pairing-acknowledgement-required", 400);
        if (request.Revision is not { Length: 64 } || request.ExpectedLedger is not { Length: > 0 and <= 128 } ||
            !Text(request.Statement, 10, 1000) || !Text(request.Reconciliation, 20, 4000))
            throw new AuthorityProblem("authority-input-invalid", 400);
        var gate = services.GetRequiredService<ExecutionGate>();
        if (!await gate.Semaphore.WaitAsync(0, cancellation)) throw new AuthorityProblem("execution-busy");
        try
        {
            using var ownership = services.GetRequiredService<IExecutionHistoryStore>().AcquireExecutionLease();
            try
            {
                return services.GetRequiredService<StorePairing>().Adopt(operatorId, new(request.RequestId, request.Revision,
                    request.ExpectedLedger, request.Statement.Trim(), request.Reconciliation.Trim()));
            }
            catch (InvalidOperationException e) when (e.Message.StartsWith("pairing-", StringComparison.Ordinal))
            { throw new AuthorityProblem(e.Message); }
        }
        finally { gate.Semaphore.Release(); }
    }
}
