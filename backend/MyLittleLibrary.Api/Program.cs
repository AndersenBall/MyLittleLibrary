using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SupportNonNullableReferenceTypes();
    options.NonNullableReferenceTypesAsRequired();
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" });
});
builder.AddLibraryAuthentication();
builder.AddRavenDb();
var contact = builder.Configuration["OpenLibrary:ContactEmail"]?.Trim();
if (!MailAddress.TryCreate(contact, out var address) || address.Address != contact ||
    contact!.Any(c => c is < '!' or > '~' or '(' or ')' or '\\')) contact = null;
builder.Services.AddOpenLibrary(contact);

var app = builder.Build();

if (app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists)
{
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
app.UseRouting();
app.Use(async (context, next) =>
{
    if (context.GetEndpoint() is { } endpoint && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
        context.Response.Headers.CacheControl = "private, no-store";
    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();

app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/health", () => Results.Ok()).AllowAnonymous();

var api = app.MapGroup("/api");

api.MapGet("/books/{editionId}", LibraryHandler.GetBookDetails)
    .WithName("getBookDetails")
    .WithTags("Books")
    .Produces<BookDetails>()
    .Produces(StatusCodes.Status404NotFound);

var catalog = api.MapGroup("/catalog").WithTags("Catalog");
catalog.MapGet("/search", CatalogHandler.SearchCatalog)
    .WithName("searchCatalog")
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
catalog.MapGet("/works/{workId}/editions", CatalogHandler.GetCatalogEditions)
    .WithName("getCatalogEditions")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

var library = api.MapGroup("/library").WithTags("Library");
library.MapGet("/books", LibraryHandler.GetBooks)
    .WithName("getLibraryBooks");
library.MapPost("/books", LibraryHandler.AddBook)
    .WithName("addLibraryBook")
    .Produces<GalleryBook>(StatusCodes.Status201Created)
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
library.MapPost("/bulk-import", BulkImportHandler.Import)
    .WithName("bulkImportLibraryBooks")
    .Produces<BulkImportResponse>()
    .Produces(StatusCodes.Status415UnsupportedMediaType);
library.MapDelete("/books/{editionId}", LibraryHandler.RemoveBook)
    .WithName("removeLibraryBook");

var readingHistory = api.MapGroup("/reading-history").WithTags("Reading History");
readingHistory.MapGet("/books", ReadingHistoryHandler.GetReadBooks)
    .WithName("getReadBooks");
readingHistory.MapPost("/books", ReadingHistoryHandler.MarkAsRead)
    .WithName("markBookAsRead")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
readingHistory.MapDelete("/books/{editionId}", ReadingHistoryHandler.RemoveReadBook)
    .WithName("removeReadBook");
readingHistory.MapPut("/books/{editionId}/review", ReadingHistoryHandler.UpdateReview)
    .WithName("updateBookReview")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType);

api.MapGet("/stats", StatsHandler.GetStats)
    .WithName("getLibraryStats")
    .WithTags("Stats");

app.Run();

public partial class Program { }
