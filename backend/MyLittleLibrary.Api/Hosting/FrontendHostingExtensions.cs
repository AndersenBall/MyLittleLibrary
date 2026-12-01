internal static class FrontendHostingExtensions
{
    public static void UseFrontendHosting(this WebApplication app)
    {
        if (!app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists) return;

        var staticFiles = new StaticFileOptions
        {
            OnPrepareResponse = response =>
            {
                if (response.File.Name == "index.html") response.Context.Response.Headers.CacheControl = "no-cache";
            }
        };
        app.UseStaticFiles(staticFiles);
        app.MapFallbackToFile("index.html", staticFiles).AllowAnonymous();
        app.MapFallback("{**path:file}", () => Results.NotFound()).AllowAnonymous();
        foreach (var prefix in new[] { "api", "swagger", "health" })
            app.MapFallback($"/{prefix}/{{**path}}", () => Results.NotFound());

        app.MapGet("/app-config.json", (HttpContext context, IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var settings = new
            {
                Domain = configuration["Auth0:Domain"]?.Trim(),
                ClientId = configuration["Auth0:ClientId"]?.Trim(),
                Audience = configuration["Auth0:Audience"]?.Trim()
            };
            return new[] { settings.Domain, settings.ClientId, settings.Audience }.Any(string.IsNullOrEmpty)
                ? Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(settings);
        }).AllowAnonymous().ExcludeFromDescription();
    }
}