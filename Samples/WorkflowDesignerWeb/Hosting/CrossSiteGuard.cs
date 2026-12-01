using WorkflowDesignerWeb.Api;

namespace WorkflowDesignerWeb.Hosting;

/// <summary>
/// Under <c>/api</c>, any method other than GET/HEAD with a <c>Sec-Fetch-Site</c> header that is neither
/// <c>same-origin</c> nor <c>none</c> is a 403. Without the header (non-browser clients, tests) it passes: browsers
/// always send it and a page cannot remove or forge it. The Vite proxy does not trip it because the browser talks
/// to its own origin.
/// </summary>
public static class CrossSiteGuard
{
    public const string HeaderName = "Sec-Fetch-Site";

    public static IApplicationBuilder UseCrossSiteGuard(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsRejected(context.Request))
            {
                await ApiErrors.CrossSite().ToResult().ExecuteAsync(context);
                return;
            }

            await next(context);
        });

    public static bool IsRejected(HttpRequest request)
    {
        if (!request.Path.StartsWithSegments("/api") || HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            return false;
        }

        if (!request.Headers.TryGetValue(HeaderName, out var values))
        {
            return false;
        }

        var site = values.ToString().Trim();
        return !string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(site, "none", StringComparison.OrdinalIgnoreCase);
    }
}
