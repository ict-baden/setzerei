// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Setzerei.Api;
using Setzerei.Core;

namespace Setzerei.Hosting;

/// <summary>Maschinenlesbare Beschreibung der API, aus den Endpunkten erzeugt.</summary>
internal static class OpenApi
{
    public const string Path = "/openapi.json";
    private const string DocumentName = "v1";
    private const string ErrorSchema = "Error";

    public static IServiceCollection AddSetzereiOpenApi(this IServiceCollection services) => services.AddOpenApi(DocumentName, options =>
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo { Title = $"{ProductInfo.Name} API", Version = ProductInfo.Version, Description = "Errors always have the form { \"error\": { \"code\", \"key\", \"args\", \"fields\"?, \"requestId\" } }." };
            document.Servers = [new OpenApiServer { Url = "/" }];
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                ["apiKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Key of an API client." },
                ["session"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = SessionCookie.Name, Description = "Browser session. Writing requests also need the header X-Setzerei: 1." },
            };
            return Task.CompletedTask;
        });
        options.CreateSchemaReferenceId = info => info.Type.IsGenericType && info.Type.GetGenericTypeDefinition() == typeof(Optional<>) ? null : OpenApiOptions.CreateDefaultSchemaReferenceId(info);
        options.AddOperationTransformer(DescribeAsync);
        options.AddSchemaTransformer(FixSchemaAsync);
    });

    /// <summary>Ergänzt Anmeldung, nötiges Recht, Parameter von Listen und die Form der Fehler.</summary>
    private static async Task DescribeAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<EndpointAccess>().LastOrDefault() is { AllowAnonymous: false } access)
        {
            operation.Security =
            [
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("apiKey", context.Document)] = [] },
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("session", context.Document)] = [] },
            ];
            if (access.AnyOf.Count > 0) operation.Description = $"Permission: {string.Join(" or ", access.AnyOf.Select(p => $"`{p}`"))}";
        }
        var parameters = context.Description.ParameterDescriptions;
        if (parameters.Any(p => p.Type == typeof(ListRequest)) || context.Description.RelativePath == "api/v1/audit/export")
        {
            operation.RequestBody = null;
            operation.Parameters = [.. (operation.Parameters ?? []).Where(p => p.In is ParameterLocation.Path || p.Name is "format")];
            foreach (var (name, type, description) in new[]
            {
                ("q", JsonSchemaType.String, "Search text."),
                ("sort", JsonSchemaType.String, "Field to sort by, with a leading - for descending."),
                ("limit", JsonSchemaType.Integer, "Items per page, 1 to 500, default 100."),
                ("cursor", JsonSchemaType.String, "Value of next from the previous page."),
            })
            {
                operation.Parameters.Add(new OpenApiParameter { Name = name, In = ParameterLocation.Query, Description = description, Schema = new OpenApiSchema { Type = type } });
            }
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "filter", In = ParameterLocation.Query, Description = "Conditions as filter.<field>=<condition>.", Style = ParameterStyle.DeepObject, Explode = true,
                Schema = new OpenApiSchema { Type = JsonSchemaType.Object, AdditionalProperties = new OpenApiSchema { Type = JsonSchemaType.String } },
            });
        }
        var schema = await context.GetOrCreateSchemaAsync(typeof(ErrorBody), null, ct);
        context.Document?.AddComponent(ErrorSchema, schema);
        operation.Responses ??= [];
        operation.Responses["default"] = new OpenApiResponse
        {
            Description = "Error",
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = new OpenApiSchemaReference(ErrorSchema, context.Document) } },
        };
    }

    /// <summary>Typen mit eigener JSON-Form, die der Erzeuger nicht von selbst erkennt.</summary>
    private static async Task FixSchemaAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken ct)
    {
        var type = context.JsonTypeInfo.Type;
        if (Nullable.GetUnderlyingType(type) is { } inner && inner == typeof(DateTimeOffset))
        {
            schema.Type = JsonSchemaType.String | JsonSchemaType.Null;
            schema.Format = "date-time";
        }
        else if (type == typeof(DateTimeOffset))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = "date-time";
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Optional<>))
        {
            var value = await context.GetOrCreateSchemaAsync(type.GetGenericArguments()[0], null, ct);
            schema.Type = value.Type;
            schema.Format = value.Format;
            schema.Items = value.Items;
            schema.Properties = value.Properties;
            schema.AdditionalProperties = value.AdditionalProperties;
            schema.Enum = value.Enum;
            schema.Required = value.Required;
        }
    }
}
