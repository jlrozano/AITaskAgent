using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesignerWeb.Hosting;
using WorkflowDesignerWeb.Sse;

namespace WorkflowDesignerWeb.Api;

/// <summary>Runs of a package (<c>package</c>, <c>source</c>): start (202), state, SSE event stream with replay, cancel; suspended runs: list, resume (202, new run), discard.</summary>
public static class RunEndpoints
{
    /// <summary>SSE event name of every <c>RunEventDto</c>.</summary>
    public const string EventName = "run";

    public static void MapRunEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/runs");

        group.MapPost("", async (HttpContext context, RunManager runs, PackageTrust trust) =>
        {
            var request = await RequestBody.ReadAsync<RunRequest>(context);
            if (string.IsNullOrEmpty(request.PackageId))
            {
                throw new ApiException(ApiErrors.BadRequest("'package' (the package id) is required: runs by workflow name no longer exist."));
            }

            // A package that starts MCP servers, opens folders or runs external commands must have been confirmed (specification §8).
            // The commands are the ones of the document the run carries (the editor's, saved or not), else the package's own.
            trust.Require(trust.ForRun(request.PackageId, request.Source, request.Document));
            // The engine's policy denies every ExecStep of a run without this (defense in depth); a client cannot set it from JSON.
            var runId = await runs.StartAsync(request with { ExecTrusted = true }, context.RequestAborted);
            return Results.Json(new RunStartedResponse(runId), statusCode: StatusCodes.Status202Accepted);
        });

        // Literal routes win over /{id}: "suspended" is never taken for a run id (run ids are 32 hex digits).
        group.MapGet("/suspended", (RunManager runs) => Results.Json(runs.ListSuspended()));

        group.MapDelete("/suspended/{id}", (string id, RunManager runs) =>
            runs.DiscardSuspended(id)
                ? Results.NoContent()
                : ApiErrors.NotFound($"There is no suspended run '{id}'.").ToResult());

        group.MapPost("/{id}/resume", async (string id, HttpContext context, RunManager runs, PackageStore packages, PackageTrust trust) =>
        {
            var request = await RequestBody.ReadAsync<ResumeRequest>(context);
            // A resumed run replays the snapshot of the suspended one: external commands are allowed only while its package is trusted now.
            var packageId = runs.ListSuspended().FirstOrDefault(s => s.RunId == id)?.PackageId;
            var execTrusted = packageId != null && packages.Exists(packageId) && trust.Describe(packageId).Trusted;
            var runId = await runs.ResumeAsync(id, request.Response, context.RequestAborted, execTrusted);
            return Results.Json(new RunStartedResponse(runId), statusCode: StatusCodes.Status202Accepted);
        });

        group.MapGet("/{id}", (string id, RunManager runs) =>
            runs.GetRun(id) is { } info ? Results.Json(info) : NotFound(id).ToResult());

        group.MapPost("/{id}/cancel", (string id, RunManager runs) =>
        {
            if (runs.GetRun(id) == null)
            {
                return NotFound(id).ToResult();
            }

            // Cancelling a run that already finished is a no-op: the UI may race the end of the run.
            runs.Cancel(id);
            return Results.Json(new RunCancelResponse(id, runs.GetRun(id)?.Status ?? RunStatuses.Cancelled),
                statusCode: StatusCodes.Status202Accepted);
        });

        group.MapGet("/{id}/events", StreamEventsAsync);
    }

    private static ApiError NotFound(string id) => ApiErrors.NotFound($"Run '{id}' does not exist or is no longer retained.");

    private static async Task<IResult> StreamEventsAsync(string id, HttpContext context, RunManager runs, SseOptions sseOptions)
    {
        var log = runs.GetEvents(id);
        if (log == null)
        {
            return NotFound(id).ToResult();
        }

        // `after` wins over Last-Event-ID (the browser sets the header on its own reconnections).
        var raw = context.Request.Query["after"].FirstOrDefault() ?? context.Request.Headers["Last-Event-ID"].FirstOrDefault();
        long after = 0;
        if (!string.IsNullOrWhiteSpace(raw) && (!long.TryParse(raw, out after) || after < 0))
        {
            return ApiErrors.BadRequest("'after' / Last-Event-ID must be a non-negative integer.").ToResult();
        }

        var jsonOptions = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var (replay, live) = log.Subscribe(after);
        using (live)
        {
            await using var sse = await SseWriter.StartAsync(context, jsonOptions, sseOptions);
            try
            {
                foreach (var evt in replay)
                {
                    await sse.WriteEventAsync(EventName, evt, evt.Seq);
                }

                // The reader completes when the run ends; the response ends with it.
                await foreach (var evt in live.Reader.ReadAllAsync(context.RequestAborted))
                {
                    await sse.WriteEventAsync(EventName, evt, evt.Seq);
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected.
            }
        }

        return Results.Empty;
    }
}
