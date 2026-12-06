using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

internal sealed class NullableEnumSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema { Properties: { } properties }) return;
        var type = context.Type;
        if (type == typeof(BookDetails) || type == typeof(BookGalleryEntry) || type == typeof(CatalogWork) || type == typeof(CatalogEditionPage))
        {
            MakeNullable("readingState");
            schema.Required?.Add("readingState");
        }
        if (type == typeof(SaveBookRequest))
            MakeNullable("state");
        if (type == typeof(BookGalleryEntry))
            schema.Required?.Add("addedToLibraryAt");
        if (type == typeof(BookDetails) || type == typeof(BookGalleryEntry) ||
            type == typeof(BulkImportRow) || typeof(CopyDetails).IsAssignableFrom(type) || type == typeof(CatalogEdition))
            MakeNullable("format");

        void MakeNullable(string property)
        {
            // OpenAPI 3.0 cannot attach nullability directly to an enum reference.
            if (properties.TryGetValue(property, out var value))
                properties[property] = new OpenApiSchema
                {
                    AnyOf = [value, new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null, Enum = [null!] }]
                };
        }
    }
}
