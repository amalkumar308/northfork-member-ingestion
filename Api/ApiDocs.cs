using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

static class ApiDocs
{
    public static void AddApiDocs(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "Northfork member service",
                Version = "v1",
                Description = """
                    1. In **Authorize**, enter your private key under **AccessKey** without the Bearer prefix.
                    2. Execute **POST /session** with no body. Copy the returned token, then log out of AccessKey.
                    3. Authorize **MemberToken** for a member key or **OperatorToken** for an operator key.
                    Tokens expire after 15 idle minutes or a restart. Do not share responses or generated commands.

                    Examples are fictitious. Use the supplied synthetic exports for matching inputs.
                    Use local data for writes: outcomes and corrections persist. Refresh to clear authorization.
                    """
            });
            void Bearer(string name, string description) => options.AddSecurityDefinition(name,
                new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = description });
            Bearer("AccessKey", "Private member or operator key. Only for POST /session.");
            Bearer("MemberToken", "Session token from a member key. Only for /api routes.");
            Bearer("OperatorToken", "Session token from a separate operator key. Only for /ops routes.");
            options.SupportNonNullableReferenceTypes();
            options.NonNullableReferenceTypesAsRequired();
            options.OperationFilter<AccessDocumentation>();
            options.SchemaFilter<ExampleSchemas>();
        });
    }

    public static void UseApiDocs(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/swagger"))
                context.Response.Headers.ContentSecurityPolicy =
                    "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'";
            await next();
        });
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/swagger/v1/swagger.json", "Northfork v1");
            options.ConfigObject.PersistAuthorization = false;
            options.ConfigObject.ValidatorUrl = "none";
        });
    }
}

sealed class AccessDocumentation : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var api = context.ApiDescription;
        var session = api.ActionDescriptor.EndpointMetadata.OfType<RequiresSession>().SingleOrDefault();
        if (session == null && api.RelativePath != "session") return;
        var scheme = session == null ? "AccessKey" : session.Operator ? "OperatorToken" : "MemberToken";
        operation.Security = [new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(scheme, context.Document)] = []
        }];
        if (session == null) return;
        var responses = operation.Responses!;
        responses["401"] = new OpenApiResponse { Description = "Missing, expired or wrong-role session" };
        responses["503"] = new OpenApiResponse { Description = "Import not yet committed" };
        if (operation.RequestBody != null)
        {
            responses["400"] = new OpenApiResponse { Description = "Invalid JSON or request fields" };
            responses["415"] = new OpenApiResponse { Description = "Expected application/json" };
        }
    }
}

sealed class ExampleSchemas : ISchemaFilter
{
    public void Apply(IOpenApiSchema model, SchemaFilterContext context)
    {
        if (model is not OpenApiSchema schema) return;
        if (context.Type == typeof(LookupRequest))
            schema.Example = new JsonObject { ["mbr_id"] = "demo-member" };
        if (context.Type == typeof(ManagerRequest))
            schema.Example = new JsonObject { ["care_manager"] = "Demo Team" };
        if (context.Type == typeof(Contact))
        {
            schema.Required = new HashSet<string> { "mbr_id", "at", "outcome" };
            schema.Example = new JsonObject
            {
                ["mbr_id"] = "demo-member", ["at"] = "2026-12-11T12:00:00Z",
                ["outcome"] = "reached", ["channel"] = "phone"
            };
            schema.Properties!["outcome"] = new OpenApiSchema
            {
                Type = JsonSchemaType.String, Enum = ["reached", "voicemail", "no_answer", "wrong_number"]
            };
            schema.Properties["channel"] = new OpenApiSchema
            {
                Type = JsonSchemaType.String | JsonSchemaType.Null, Description = "phone or unknown; defaults to unknown."
            };
        }
        if (context.Type == typeof(Correction))
        {
            schema.Required = new HashSet<string> { "ticket", "corrected" };
            schema.Properties!["corrected"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object, AdditionalPropertiesAllowed = true,
                Description = "Corrected export member, claim, or contact pair according to the ticket feed."
            };
            schema.Example = new JsonObject
            {
                ["ticket"] = "00000000-0000-0000-0000-000000000000",
                ["corrected"] = new JsonObject
                {
                    ["last_contact_at"] = "2026-12-11T12:00:00Z", ["last_contact_outcome"] = "no_answer"
                }
            };
        }
        if (context.Type == typeof(AuditEntry))
            schema.Properties!["details"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object, AdditionalPropertiesAllowed = true,
                Description = "Decision-specific merge evidence or contact time, channel and outcome."
            };
    }
}
