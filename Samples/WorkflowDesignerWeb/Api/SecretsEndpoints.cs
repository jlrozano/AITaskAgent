using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// The master password of the portable encryption (specification §5.4) over <see cref="SecretsManager"/>. The password only
/// travels in the body of <c>unlock</c>, lives in the memory of the process and is never returned nor logged; no response
/// carries a secret, its encryption or the password.
/// </summary>
public static class SecretsEndpoints
{
    public static void MapSecretsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/secrets");

        // { unlocked, source: "environment" | "configuration" | "session" | null, hasEncryptedSecrets, firstTime }.
        // `firstTime`: the workspace knows no verifier yet, so the dialog asks for the password twice and warns that losing it
        // means typing every key again (the second entry is the client's check: unlock takes one password).
        group.MapGet("/status", (SecretsManager secrets) => Results.Json(secrets.Status()));

        // 422 wrong_master_key when the workspace has verifiers and the password opens none; nothing changes then.
        group.MapPost("/unlock", async (HttpContext context, SecretsManager secrets) =>
        {
            var body = await RequestBody.ReadAsync<UnlockRequest>(context);
            if (string.IsNullOrEmpty(body.Password))
            {
                throw new ApiException(ApiErrors.BadRequest("'password' is required."));
            }

            secrets.Unlock(body.Password);
            return Results.Json(secrets.Status());
        });

        // Forgets the password and every derived key, wherever it came from (a configured one is back after a restart).
        group.MapPost("/lock", (SecretsManager secrets) =>
        {
            secrets.Lock();
            return Results.Json(secrets.Status());
        });
    }
}

/// <summary>Zip responses of the exports (packages and library configurations): with or without keys, as a file or as JSON.</summary>
internal static class ExportResponses
{
    /// <summary>The name of the header that lists the variables a stripped export asks the recipient to define.</summary>
    public const string RequiredVariablesHeader = "X-Required-Variables";

    /// <summary><c>style=variables</c> (default) or <c>empty</c>.</summary>
    public static (StripStyle Value, ApiError? Error) Style(HttpContext context)
    {
        var raw = context.Request.Query["style"].FirstOrDefault()?.ToLowerInvariant();
        return raw switch
        {
            null or "" or "variables" => (StripStyle.Variables, null),
            "empty" => (StripStyle.Empty, null),
            _ => (StripStyle.Variables, ApiErrors.BadRequest("'style' must be variables or empty."))
        };
    }

    /// <summary>The zip as a download, or (<c>format=json</c>) as <see cref="ExportJsonResponse"/>; a stripped one lists its variables in the header.</summary>
    public static IResult Respond(HttpContext context, ExportedPackage exported, bool stripped)
    {
        var format = (context.Request.Query["format"].FirstOrDefault() ?? "zip").ToLowerInvariant();
        if (format is not ("zip" or "json"))
        {
            return ApiErrors.BadRequest("'format' must be zip or json.").ToResult();
        }

        var variables = exported.RequiredVariables ?? [];
        if (stripped)
        {
            // Variable names are [A-Z0-9_] (WD_<SERVER>_<KEY>): safe in a header.
            context.Response.Headers[RequiredVariablesHeader] = string.Join(",", variables);
        }

        return format == "json"
            ? Results.Json(new ExportJsonResponse(exported.FileName, Convert.ToBase64String(exported.Content), variables, exported.Blanked ?? []))
            : Results.File(exported.Content, "application/zip", exported.FileName);
    }
}
