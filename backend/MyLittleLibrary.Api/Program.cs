using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SupportNonNullableReferenceTypes();
    options.NonNullableReferenceTypesAsRequired();
    options.SchemaFilter<NullableEnumSchemaFilter>();
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" });
});
builder.AddLibraryAuthentication();
builder.AddRavenDb();
var contact = builder.Configuration["OpenLibrary:ContactEmail"]?.Trim();
if (!MailAddress.TryCreate(contact, out var address) || address.Address != contact ||
    contact!.Any(c => c is < '!' or > '~' or '(' or ')' or '\\')) contact = null;
builder.Services.AddOpenLibrary(contact);

var app = builder.Build();

app.UseFrontendHosting();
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

var catalog = api.MapGroup("/catalog").WithTags("Catalog");
catalog.MapGet("/search", CatalogHandler.SearchCatalog)
    .WithName("searchCatalog")
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
catalog.MapGet("/works/{workId}/editions", CatalogHandler.GetCatalogEditions)
    .WithName("getCatalogEditions")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

var readingHistory = api.MapGroup("/reading-history").WithTags("Reading History");
readingHistory.MapGet("/books", ReadingHistoryHandler.ListBooks)
    .WithName("listBooks");
readingHistory.MapGet("/books/{workId}", ReadingHistoryHandler.GetBookDetails)
    .WithName("getBookDetails");
readingHistory.MapPost("/books", ReadingHistoryHandler.SaveBook)
    .WithName("saveBook")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
readingHistory.MapPut("/books/{workId}/copy", ReadingHistoryHandler.UpdateCopy)
    .WithName("updateBookCopy")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType);
readingHistory.MapDelete("/books/{workId}/library", ReadingHistoryHandler.RemoveFromLibrary)
    .WithName("removeFromLibrary")
    .ProducesProblem(StatusCodes.Status409Conflict);
readingHistory.MapDelete("/books/{workId}/state", ReadingHistoryHandler.RemoveReadingState)
    .WithName("removeReadingState")
    .ProducesProblem(StatusCodes.Status409Conflict);
readingHistory.MapPost("/bulk-import", BulkImportHandler.Import)
    .WithName("bulkImportBooks")
    .Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status415UnsupportedMediaType);
readingHistory.MapPut("/books/{workId}", ReadingHistoryHandler.UpdateReadingState)
    .WithName("updateBookReadingState")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType);
readingHistory.MapPut("/books/{workId}/review", ReadingHistoryHandler.UpdateReview)
    .WithName("updateBookReview")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType);

api.MapGet("/stats", StatsHandler.GetStats)
    .WithName("getLibraryStats")
    .WithTags("Stats");

var bookShelf = api.MapGroup("/book-shelf").WithTags("Book Shelf");
bookShelf.MapGet("", BookShelfHandler.Get).WithName("getBookShelf");
bookShelf.MapPut("", BookShelfHandler.Save).WithName("saveBookShelf")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status409Conflict);
bookShelf.MapGet("/pages", BookShelfHandler.ListPages).WithName("listBookShelfPages");
bookShelf.MapPost("/pages", BookShelfHandler.CreatePage).WithName("createBookShelfPage")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status409Conflict);
bookShelf.MapGet("/pages/{pageId:guid}", BookShelfHandler.GetPage).WithName("getBookShelfPage");
bookShelf.MapPut("/pages/{pageId:guid}", BookShelfHandler.SavePage).WithName("saveBookShelfPage")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict);

app.Run();

public partial class Program { }
