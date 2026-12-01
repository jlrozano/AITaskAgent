namespace WorkflowDesignerWeb.Api;

/// <summary>
/// The routes of the flat workspace (before packages, specification §9.2) answer <c>410 Gone</c> with the route that
/// replaced them: <c>{ error, code: "gone", replacement }</c>. The stateless <c>POST /workflows/to-yaml</c> and
/// <c>/from-yaml</c> stay (see <see cref="WorkflowEndpoints"/>), and so do <c>/catalog</c>, <c>/runs</c> and <c>/sessions</c>.
/// </summary>
public static class LegacyRoutes
{
    private static readonly string[] Methods = ["GET", "POST", "PUT", "DELETE", "PATCH"];

    public static void MapLegacyRoutes(this IEndpointRouteBuilder app)
    {
        foreach (var root in new[] { "/api/workflows", "/api/schemas", "/api/prompts" })
        {
            app.MapMethods(root, Methods, (HttpContext context) => Gone(context));
            app.MapMethods(root + "/{**rest}", Methods, (HttpContext context) => Gone(context));
        }

        app.MapMethods("/api/environment", Methods, (HttpContext context) => Gone(context));
        app.MapMethods("/api/tools", Methods, (HttpContext context) => Gone(context));
    }

    private static IResult Gone(HttpContext context)
    {
        var method = context.Request.Method.ToUpperInvariant();
        var path = context.Request.Path.Value!.TrimEnd('/');
        var replacement = Replacement(method, path);
        return ApiErrors.Gone($"This route no longer exists: workflows now live in packages. Use {replacement}.", replacement).ToResult();
    }

    /// <summary>The new route (method and path with <c>{id}</c> the package id) for an old one.</summary>
    public static string Replacement(string method, string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries); // api, <area>, <name>?
        var area = segments.Length > 1 ? segments[1] : string.Empty;
        var hasName = segments.Length > 2;
        return area switch
        {
            "workflows" when !hasName => method == "GET" ? "GET /api/packages" : "POST /api/packages",
            "workflows" when segments[2] == "validate" => "POST /api/packages/{id}/validate",
            "workflows" => method switch
            {
                "PUT" => "PUT /api/packages/{id}/workflow",
                "DELETE" => "DELETE /api/packages/{id}",
                _ => "GET /api/packages/{id}/workflow"
            },
            "environment" => method == "PUT" ? "PUT /api/packages/{id}/config" : "GET /api/packages/{id}/config",
            "schemas" or "prompts" => $"{method} /api/packages/{{id}}/{area}" + (hasName ? "/{name}" : string.Empty),
            "tools" => "GET /api/packages/{id}/tools",
            _ => "/api/packages"
        };
    }
}
