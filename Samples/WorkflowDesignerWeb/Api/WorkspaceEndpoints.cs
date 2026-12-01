using WorkflowDesigner.Core.Packages;
using WorkflowDesignerWeb.Hosting;

namespace WorkflowDesignerWeb.Api;

/// <summary>Workspace-level routes: the open workspace, opening another one, and migration of a flat workspace to packages.</summary>
public static class WorkspaceEndpoints
{
    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        // The workspace that is open, the recent ones and whether it sits inside a git repository (architecture §13.5).
        app.MapGet("/api/workspace", (WorkspaceSwitcher switcher) => Results.Json(switcher.Describe()));

        // Opens an existing workspace or, with `create`, makes one in a new or empty folder. 409 `runs_active` while a run is in
        // progress, 409 `unsaved_changes` while a package has unsaved changes (unless `discard`).
        app.MapPost("/api/workspace/open", async (HttpContext context, WorkspaceSwitcher switcher) =>
        {
            var body = await RequestBody.ReadAsync<OpenWorkspaceRequest>(context);
            return Results.Json(await switcher.OpenAsync(body));
        });

        // Specification §11: validates everything before writing; the originals go to legacy/<date>/.
        app.MapPost("/api/workspace/migrate", async (HttpContext context, WorkspaceMigration migration) =>
        {
            var body = await RequestBody.ReadAsync<MigrateRequest>(context);
            return Results.Json(migration.Run(dryRun: body.DryRun ?? true));
        });
    }
}
