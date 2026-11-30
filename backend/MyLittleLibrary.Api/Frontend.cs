using Microsoft.AspNetCore.StaticFiles;

internal static class Frontend
{
    public static bool IsUiRequest(HttpContext context)
    {
        var path = context.Request.Path;
        return context.GetEndpoint() is null &&
            (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
            !path.StartsWithSegments("/api") && !path.StartsWithSegments("/swagger") && !path.StartsWithSegments("/health");
    }

    public static void SetStaticCachePolicy(StaticFileResponseContext context)
    {
        if (context.File.Name == "index.html") context.Context.Response.Headers.CacheControl = "no-cache";
    }

    public static Task ServeAppShell(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/assets") || Path.HasExtension(path.Value?.TrimEnd('/')))
            return Results.NotFound().ExecuteAsync(context);

        var environment = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
        context.Response.Headers.CacheControl = "no-cache";
        return Results.File(Path.Combine(environment.WebRootPath, "index.html"), "text/html").ExecuteAsync(context);
    }

    public static IResult GetConfiguration(HttpContext context, IConfiguration configuration)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            Domain = configuration["Auth0:Domain"]?.Trim(),
            ClientId = configuration["Auth0:ClientId"]?.Trim(),
            Audience = configuration["Auth0:Audience"]?.Trim()
        });
    }
}
