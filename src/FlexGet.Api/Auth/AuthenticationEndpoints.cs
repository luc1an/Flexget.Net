using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;

namespace FlexGet.Api.Auth
{
    public static class AuthenticationEndpoints
    {
        public static void MapAuthentication(this WebApplication app)
        {
            app.MapGet("/api/auth/csrf", (HttpContext context, IAntiforgery antiforgery) =>
            {
                var tokens = antiforgery.GetAndStoreTokens(context);
                return Results.Ok(new { token = tokens.RequestToken });
            }).AllowAnonymous();
            app.MapPost("/api/auth/login", async (LoginRequest request, SignInManager<IdentityUser> signIn) =>
            {
                if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
                    return Results.BadRequest();
                var result = await signIn.PasswordSignInAsync(request.Username, request.Password, false, true);
                return result.Succeeded ? Results.Ok(new { username = request.Username }) : Results.Unauthorized();
            }).AllowAnonymous();
            app.MapPost("/api/auth/logout", async (SignInManager<IdentityUser> signIn) =>
            {
                await signIn.SignOutAsync();
                return Results.NoContent();
            }).RequireAuthorization();
            // The caller's own stable id, which operator settings name. Never anyone else's.
            app.MapGet("/api/auth/me", (HttpContext context) => Results.Ok(new
            {
                id = context.User.FindFirstValue(ClaimTypes.NameIdentifier),
                username = context.User.Identity?.Name
            })).RequireAuthorization();
        }
    }
}
