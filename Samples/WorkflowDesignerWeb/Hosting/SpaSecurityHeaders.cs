using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace WorkflowDesignerWeb.Hosting;

/// <summary>
/// Headers of the SPA's <c>index.html</c> (served by default files, static files or the fallback): a CSP that admits
/// the Vite build (own scripts, inline styles for xyflow, <c>data:</c>/<c>blob:</c> images, blob workers for code
/// editors), no frames, no plugins. Assets and the API do not carry it.
/// </summary>
public static class SpaSecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "font-src 'self' data:; connect-src 'self'; worker-src 'self' blob:; frame-src 'none'; object-src 'none'; " +
        "base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public const string IndexFileName = "index.html";

    /// <summary>Static file options that put the CSP on <c>index.html</c> and nothing else.</summary>
    public static StaticFileOptions StaticFileOptions() => new()
    {
        OnPrepareResponse = context =>
        {
            if (string.Equals(context.File.Name, IndexFileName, StringComparison.OrdinalIgnoreCase))
            {
                var headers = context.Context.Response.Headers;
                headers[HeaderNames.ContentSecurityPolicy] = ContentSecurityPolicy;
                headers[HeaderNames.XContentTypeOptions] = "nosniff";
                // Hashes change on every build: index.html must always be revalidated.
                headers[HeaderNames.CacheControl] = "no-cache";
            }
        }
    };
}
