using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FlexGet.Api.Auth
{
    public static class BootstrapAdmin
    {
        public static async Task InitializeAsync(IServiceProvider services, IConfiguration configuration)
        {
            using var scope = services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
            // Initial local-only schema creation; switch to EF migrations before evolving schema.
            await database.Database.EnsureCreatedAsync();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            if (await users.Users.AnyAsync()) return;

            var password = configuration["FLEXGET_BOOTSTRAP_ADMIN_PASSWORD"];
            if (string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("No administrator exists. Set FLEXGET_BOOTSTRAP_ADMIN_PASSWORD for the first startup, then remove it.");

            var username = configuration["FLEXGET_BOOTSTRAP_ADMIN_USERNAME"] ?? "admin";
            var result = await users.CreateAsync(new IdentityUser { UserName = username }, password);
            if (!result.Succeeded)
                throw new InvalidOperationException("Admin bootstrap failed: " + string.Join("; ", result.Errors.Select(e => e.Code)));
        }
    }
}
