using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace HedgehogPanel.Extensions;

public static class NoStoreExtensions
{
    /// <summary>
    /// For endpoints that show a secret or take one: neither the browser nor anything on the way
    /// keeps a copy of the answer.
    /// </summary>
    public static RouteHandlerBuilder NoStore(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
}
