using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesignerWeb.Hosting;

namespace WorkflowDesignerWeb.Api;

/// <summary>Body of <c>POST /sessions</c>.</summary>
public sealed record CreateSessionRequest(string? Package, string? Title);

/// <summary>Body of <c>POST /sessions/{id}/turns</c>: the input of the turn's run (any JSON).</summary>
public sealed record StartTurnRequest(JsonNode? Input);

/// <summary>
/// Sessions (architecture §11): multi-turn conversations with a workflow. Each turn is a run whose events are followed with
/// <c>/runs/{runId}/events</c>; the turn is completed on the server whether or not anyone follows them.
/// </summary>
public static class SessionEndpoints
{
    public static void MapSessionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/sessions");

        group.MapGet("", (HttpContext context, SessionManager sessions) =>
        {
            if (context.Request.Query.ContainsKey("workflow"))
            {
                throw new ApiException(ApiErrors.BadRequest("'workflow' no longer filters sessions: use ?package=<package id>."));
            }

            var package = context.Request.Query["package"].FirstOrDefault();
            if (!string.IsNullOrEmpty(package) && !PackageFormat.IsValidId(package))
            {
                throw new ApiException(ApiErrors.BadRequest("'package' must be a package id."));
            }

            return Results.Json(sessions.List(string.IsNullOrEmpty(package) ? null : package));
        });

        group.MapPost("", async (HttpContext context, SessionManager sessions) =>
        {
            var body = await RequestBody.ReadAsync<CreateSessionRequest>(context);
            var package = body.Package ?? throw new ApiException(ApiErrors.BadRequest("'package' (the package id) is required."));
            if (!PackageFormat.IsValidId(package))
            {
                throw new ApiException(ApiErrors.NotFound($"Package '{package}' does not exist.") with { Code = "package_not_found" });
            }

            var session = sessions.Create(package, body.Title);
            return Results.Json(session, statusCode: StatusCodes.Status201Created);
        });

        group.MapGet("/{id}", (string id, SessionManager sessions) => Results.Json(sessions.Get(id)));

        group.MapDelete("/{id}", async (string id, HttpContext context, SessionManager sessions) =>
        {
            var raw = context.Request.Query["conversation"].FirstOrDefault();
            var conversation = false;
            if (!string.IsNullOrEmpty(raw) && !bool.TryParse(raw, out conversation))
            {
                return ApiErrors.BadRequest("'conversation' must be true or false.").ToResult();
            }

            await sessions.DeleteAsync(id, conversation, context.RequestAborted);
            return Results.NoContent();
        });

        group.MapPost("/{id}/turns", async (string id, HttpContext context, SessionManager sessions, PackageTrust trust) =>
        {
            var body = await RequestBody.ReadAsync<StartTurnRequest>(context);
            // Turns run the saved package: it must be trusted like any run (specification §8).
            var session = sessions.Get(id);
            if (session.Orphaned != true && session.PackageId != null)
            {
                trust.Require(trust.ForRun(session.PackageId, PackageSource.Saved));
            }

            // Not the request's token: once accepted, the turn belongs to the server, not to this connection. Past the check above
            // (an orphaned session fails in StartTurnAsync), the engine's policy may let ExecStep run.
            var started = await sessions.StartTurnAsync(id, body.Input, CancellationToken.None, execTrusted: true);
            return Results.Json(started, statusCode: StatusCodes.Status202Accepted);
        });
    }
}
