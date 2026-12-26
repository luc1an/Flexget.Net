using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FlexGet.Api.Auth
{
    public static class AuthenticationServices
    {
        internal static string DatabasePath(IConfiguration configuration, string contentRoot) =>
            Path.GetFullPath(configuration["FLEXGET_AUTH_DB"] ?? Path.Combine(contentRoot, "data", "auth.sqlite"));

        public static IServiceCollection AddApplicationAuthentication(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            var cookiePrefix = "FlexGet";
            if (environment.IsDevelopment() && configuration["FLEXGET_ASPIRE_ISOLATED"] == "1")
                cookiePrefix += ".Aspire." + FlexGet.Development.DevelopmentConfiguration.ValidateInstance(configuration["FLEXGET_ASPIRE_INSTANCE"] ?? "");
            // Provisioning creates the database (S4B.2); a missing one is never replaced here.
            var authDb = DatabasePath(configuration, environment.ContentRootPath);
            services.AddDbContext<AuthDbContext>(options => options.UseSqlite($"Data Source={authDb};Mode=ReadWrite"));
            services.AddIdentityCore<IdentityUser>(options =>
            {
                options.Password.RequiredLength = 12;
                options.Password.RequireDigit = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.AllowedForNewUsers = true;
            }).AddEntityFrameworkStores<AuthDbContext>().AddSignInManager();
            services.AddAuthentication(IdentityConstants.ApplicationScheme)
                .AddCookie(IdentityConstants.ApplicationScheme, options =>
                {
                    options.Cookie.Name = cookiePrefix + ".Auth";
                    options.CookieManager = new SchemeCookieManager();
                    options.Cookie.HttpOnly = true;
                    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                    options.Cookie.SameSite = SameSiteMode.Strict;
                    options.Cookie.Path = "/";
                    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
                    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
                    options.ExpireTimeSpan = TimeSpan.FromHours(8);
                    options.SlidingExpiration = true;
                });
            services.AddAuthorization();
            services.AddSeriesImportOperatorPolicy();
            services.AddRecoveryOperatorPolicy();
            services.AddInstallationOperatorPolicy();
            services.AddHttpContextAccessor();
            services.AddAntiforgery(options =>
            {
                options.HeaderName = "X-CSRF-TOKEN";
            });
            services.AddOptions<AntiforgeryOptions>().Configure<IHttpContextAccessor>((options, accessor) =>
            {
                options.Cookie = new SchemeCookieBuilder(accessor)
                {
                    Name = cookiePrefix + ".Csrf",
                    Path = "/",
                    SecurePolicy = CookieSecurePolicy.SameAsRequest,
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    IsEssential = true
                };
            });
            var keysDirectory = configuration["FLEXGET_DATA_PROTECTION_KEYS_DIR"];
            var dataProtection = services.AddDataProtection().SetApplicationName("FlexGet.NET");
            if (!string.IsNullOrWhiteSpace(keysDirectory))
            {
                Directory.CreateDirectory(keysDirectory);
                dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
            }
            return services;
        }
    }
}
