namespace FlexGet.Api.Auth
{
    // Cookie token lookup and creation must use the same per-request name. The accessor
    // uses AsyncLocal; never mutate shared options while processing concurrent requests.
    public sealed class SchemeCookieBuilder(IHttpContextAccessor accessor) : CookieBuilder
    {
        public override string? Name
        {
            get => accessor.HttpContext?.Request.IsHttps == true ? "__Host-" + base.Name : base.Name;
            set => base.Name = value;
        }
    }
}
