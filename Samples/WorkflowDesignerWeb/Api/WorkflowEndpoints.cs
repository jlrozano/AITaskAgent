using WorkflowDesigner.Core.Documents;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// The stateless YAML helpers of the editor: <c>POST /workflows/to-yaml</c> and <c>/from-yaml</c>. Everything else that
/// used to live under <c>/workflows</c> belongs to a package now (<see cref="LegacyRoutes"/>).
/// </summary>
public static class WorkflowEndpoints
{
    public static void MapWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/workflows");

        group.MapPost("/to-yaml", async (HttpContext context) =>
        {
            var body = await RequestBody.ReadAsync<DocumentRequest>(context);
            var document = body.Document ?? throw new ApiException(ApiErrors.BadRequest("'document' is required."));
            return Results.Json(new YamlResponse(YamlEmitter.Emit(document)));
        });

        group.MapPost("/from-yaml", async (HttpContext context, YamlReader reader) =>
        {
            var body = await RequestBody.ReadAsync<FromYamlRequest>(context);
            var yaml = body.Yaml ?? throw new ApiException(ApiErrors.BadRequest("'yaml' is required."));
            return Results.Json(new DocumentResponse(reader.Read(yaml).Document));
        });
    }
}
