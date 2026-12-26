using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;

namespace FlexGet.Api.Auth
{
    /// <summary>
    /// Who may manage series imports. Being signed in is not enough: the account's Identity
    /// user id has to be listed in <see cref="Setting"/>, a JSON array of ids. Usernames are
    /// never consulted and there are no roles.
    /// <para>
    /// Everything else denies: an absent or empty setting, and a setting with anything wrong in
    /// it, which then lists nobody at all. The setting is read for each request, so an invalid
    /// value does not stop the application.
    /// </para>
    /// </summary>
    internal static class SeriesImportOperators
    {
        internal const string Policy = "SeriesImportOperator";
        internal const string Setting = "FLEXGET_SERIES_IMPORT_OPERATOR_IDS";
        private const int MaximumSettingLength = 4096;
        private const int MaximumOperators = 16;
        private const int MaximumIdLength = 256;

        internal static IServiceCollection AddSeriesImportOperatorPolicy(this IServiceCollection services)
        {
            services.AddScoped<IAuthorizationHandler, Handler>();
            services.AddAuthorizationBuilder().AddPolicy(Policy, policy =>
                policy.RequireAuthenticatedUser().AddRequirements(new Requirement()));
            return services;
        }

        /// <param name="ids">The listed ids, and none when the setting is absent or invalid.</param>
        /// <returns>False when the setting has a value that cannot be accepted.</returns>
        internal static bool TryRead(string? value, out IReadOnlySet<string> ids)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            ids = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(value)) return true;
            if (value.Length > MaximumSettingLength) return false;
            try
            {
                using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 2 });
                if (document.RootElement.ValueKind != JsonValueKind.Array
                    || document.RootElement.GetArrayLength() > MaximumOperators) return false;
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return false;
                    var id = item.GetString()!.Trim();
                    // A wildcard is not an id, and must not be taken for one that matches nobody.
                    if (id.Length is 0 or > MaximumIdLength
                        || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '*' or '?')) return false;
                    result.Add(id);
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
            ids = result;
            return true;
        }

        private sealed class Requirement : IAuthorizationRequirement;

        private sealed class Handler(IConfiguration configuration, UserManager<IdentityUser> users, ILogger<Handler> logger)
            : AuthorizationHandler<Requirement>
        {
            protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, Requirement requirement)
            {
                if (await Listed(context.User, Setting, configuration, users, logger)) context.Succeed(requirement);
            }
        }

        /// <summary>Whether the signed in account is listed in the setting and may still act.</summary>
        internal static async Task<bool> Listed(ClaimsPrincipal principal, string setting, IConfiguration configuration,
            UserManager<IdentityUser> users, ILogger logger)
        {
            if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } id) return false;
            if (!TryRead(configuration[setting], out var operators))
            {
                // Never the value: it lists accounts.
                logger.LogWarning("The operator setting {Setting} is invalid, so nobody is an operator.", setting);
                return false;
            }
            if (!operators.Contains(id)) return false;
            // A session outlives a removed or locked account, as the schedule endpoints know.
            var user = await users.FindByIdAsync(id);
            return user is not null && !await users.IsLockedOutAsync(user);
        }
    }

    /// <summary>
    /// Who may review conflicts and record recovery decisions, in <see cref="Setting"/>, read
    /// like <see cref="SeriesImportOperators"/>. Being allowed to import is not enough: a
    /// recovery can release a reservation. Nobody is listed by default.
    /// </summary>
    internal static class RecoveryOperators
    {
        internal const string Policy = "RecoveryOperator";
        internal const string Setting = "FLEXGET_RECOVERY_OPERATOR_IDS";

        internal static IServiceCollection AddRecoveryOperatorPolicy(this IServiceCollection services)
        {
            services.AddScoped<IAuthorizationHandler, Handler>();
            services.AddAuthorizationBuilder().AddPolicy(Policy, policy =>
                policy.RequireAuthenticatedUser().AddRequirements(new Requirement()));
            return services;
        }

        private sealed class Requirement : IAuthorizationRequirement;

        private sealed class Handler(IConfiguration configuration, UserManager<IdentityUser> users, ILogger<Handler> logger)
            : AuthorizationHandler<Requirement>
        {
            protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, Requirement requirement)
            {
                if (await SeriesImportOperators.Listed(context.User, Setting, configuration, users, logger)) context.Succeed(requirement);
            }
        }
    }

    /// <summary>
    /// Who may state that two unpaired stores are one installation, in <see cref="Setting"/>,
    /// read like <see cref="SeriesImportOperators"/>. It concerns every owner, so managing the
    /// authority of one's own series does not permit it.
    /// </summary>
    internal static class InstallationOperators
    {
        internal const string Policy = "InstallationOperator";
        internal const string Setting = "FLEXGET_INSTALLATION_OPERATOR_IDS";

        internal static IServiceCollection AddInstallationOperatorPolicy(this IServiceCollection services)
        {
            services.AddScoped<IAuthorizationHandler, Handler>();
            services.AddAuthorizationBuilder().AddPolicy(Policy, policy =>
                policy.RequireAuthenticatedUser().AddRequirements(new Requirement()));
            return services;
        }

        private sealed class Requirement : IAuthorizationRequirement;

        private sealed class Handler(IConfiguration configuration, UserManager<IdentityUser> users, ILogger<Handler> logger)
            : AuthorizationHandler<Requirement>
        {
            protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, Requirement requirement)
            {
                if (await SeriesImportOperators.Listed(context.User, Setting, configuration, users, logger)) context.Succeed(requirement);
            }
        }
    }
}
