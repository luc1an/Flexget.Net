using Microsoft.AspNetCore.Authentication.Cookies;

namespace FlexGet.Api.Auth
{
    // Preserve existing HTTPS sessions and keep HTTP session cookies in a separate namespace.
    public sealed class SchemeCookieManager : ICookieManager
    {
        private readonly ChunkingCookieManager inner = new();
        private static string Name(HttpContext context, string name) => context.Request.IsHttps ? "__Host-" + name : name;
        public string? GetRequestCookie(HttpContext context, string key) => inner.GetRequestCookie(context, Name(context, key));
        public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
            => inner.AppendResponseCookie(context, Name(context, key), value, options);
        public void DeleteCookie(HttpContext context, string key, CookieOptions options)
            => inner.DeleteCookie(context, Name(context, key), options);
    }
}
