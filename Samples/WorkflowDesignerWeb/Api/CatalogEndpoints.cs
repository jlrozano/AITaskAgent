using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Engine;

namespace WorkflowDesignerWeb.Api;

public static class CatalogEndpoints
{
    public static void MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/catalog", (StepCatalog catalog) => Results.Json(catalog.Catalog));

        // Named hooks and validators a step can bind (architecture §14.5): the engine's IHookRegistry plus IStepValidator services.
        app.MapGet("/api/hooks", (HookCatalog hooks) => Results.Json(new { hooks = hooks.List() }));
    }
}
