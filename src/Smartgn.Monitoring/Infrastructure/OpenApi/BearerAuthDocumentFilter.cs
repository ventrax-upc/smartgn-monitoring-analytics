using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Com.Ventrax.Monitoring.Infrastructure.OpenApi;

public sealed class BearerAuthDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument document, DocumentFilterContext context)
    {
        foreach (var (path, item) in document.Paths)
        {
            if (!path.StartsWith("/api/v1/analytics/", StringComparison.Ordinal) || item.Operations is null)
                continue;

            foreach (var operation in item.Operations.Values)
            {
                operation.Security =
                [
                    new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("bearerAuth", document)] = [] }
                ];
            }
        }
    }
}
