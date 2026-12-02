using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

internal sealed class ReadingStateSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(BookDetails) && context.Type != typeof(CatalogEdition)) return;
        if (schema is not OpenApiSchema { Properties: { } properties, Required: { } required }) return;

        // OpenAPI 3.0 cannot attach nullability directly to an enum reference.
        properties["readingState"] = new OpenApiSchema
        {
            AnyOf = [properties["readingState"], new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null, Enum = [null!] }]
        };
        required.Add("readingState");
    }
}