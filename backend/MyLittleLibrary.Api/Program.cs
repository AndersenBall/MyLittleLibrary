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

var library = api.MapGroup("/library").WithTags("Library");
library.MapGet("/books", LibraryHandler.GetBooks)
    .WithName("getLibraryBooks");
library.MapGet("/books/{workId}", LibraryHandler.GetBookDetails)
    .WithName("getLibraryBookDetails")
    .Produces<BookDetails>()
    .Produces(StatusCodes.Status404NotFound);
library.MapPost("/books", LibraryHandler.AddBook)
    .WithName("addLibraryBook")
    .Produces<GalleryBook>(StatusCodes.Status201Created)
    .Produces<GalleryBook>(StatusCodes.Status200OK)
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
library.MapPut("/books/{workId}/copy", LibraryHandler.UpdateCopy)
    .WithName("updateLibraryBookCopy")
    .Produces<GalleryBook>()
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType);
library.MapPost("/bulk-import", BulkImportHandler.Import)
    .WithName("bulkImportLibraryBooks")
    .Produces<BulkImportResponse>()
    .Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status415UnsupportedMediaType);
library.MapDelete("/books/{workId}", LibraryHandler.RemoveBook)
    .WithName("removeLibraryBook");

var readingHistory = api.MapGroup("/reading-history").WithTags("Reading History");
readingHistory.MapGet("/books", ReadingHistoryHandler.GetReadBooks)
    .WithName("getReadBooks");
readingHistory.MapGet("/books/{workId}", ReadingHistoryHandler.GetBookDetails)
    .WithName("getReadBookDetails")
    .Produces<BookDetails>()
    .Produces(StatusCodes.Status404NotFound);
readingHistory.MapPost("/books", ReadingHistoryHandler.MarkAsRead)
    .WithName("markBookAsRead")
    .Produces<ReadGalleryBook>(StatusCodes.Status201Created)
    .Produces<ReadGalleryBook>(StatusCodes.Status200OK)
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
readingHistory.MapPut("/books/{workId}/copy", ReadingHistoryHandler.UpdateCopy)
    .WithName("updateReadBookCopy")
    .Produces<ReadGalleryBook>()
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .Produces(StatusCodes.Status415UnsupportedMediaType);
readingHistory.MapDelete("/books/{workId}", ReadingHistoryHandler.RemoveReadBook)
    .WithName("removeReadBook");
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

app.Run();

public partial class Program { }
