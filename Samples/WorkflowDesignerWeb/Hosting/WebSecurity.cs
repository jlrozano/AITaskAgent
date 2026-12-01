namespace WorkflowDesignerWeb.Hosting;

/// <summary>
/// The designer has no authentication and can run scripts and spend the configured LLM keys, so it only listens on
/// loopback. The rest of the defence is <c>AllowedHosts</c> (DNS rebinding), mandatory JSON bodies (a preflight that
/// is never granted), the absence of CORS, <see cref="CrossSiteGuard"/> and a body size limit.
/// </summary>
public static class WebSecurity
{
    private const string LoopbackOnly =
        "WorkflowDesignerWeb only listens on 127.0.0.1, [::1] or localhost (the three are in AllowedHosts).";

    /// <summary>
    /// Throws when <c>urls</c>, a Kestrel endpoint or <c>HTTP_PORTS</c>/<c>HTTPS_PORTS</c> would listen on a
    /// non-loopback address.
    /// </summary>
    public static void EnsureLoopbackUrls(IConfiguration configuration)
    {
        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren().ToList();
        foreach (var endpoint in endpoints)
        {
            var url = endpoint["Url"];
            if (string.IsNullOrWhiteSpace(url) || !IsLoopbackUrl(url.Trim()))
            {
                throw new InvalidOperationException($"Kestrel endpoint '{endpoint.Key}' ({url}) is not loopback. {LoopbackOnly}");
            }
        }

        var urls = configuration["urls"];
        if (string.IsNullOrWhiteSpace(urls))
        {
            if (endpoints.Count == 0
                && (!string.IsNullOrWhiteSpace(configuration["http_ports"]) || !string.IsNullOrWhiteSpace(configuration["https_ports"])))
            {
                throw new InvalidOperationException(
                    "HTTP_PORTS/HTTPS_PORTS listen on every interface; set 'Urls' to http://127.0.0.1:<port>.");
            }

            return;
        }

        foreach (var raw in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsLoopbackUrl(raw))
            {
                throw new InvalidOperationException($"URL '{raw}' is not loopback. {LoopbackOnly}");
            }
        }
    }

    /// <summary>True for loopback URLs; Kestrel wildcards (<c>*</c>, <c>+</c>) never are.</summary>
    public static bool IsLoopbackUrl(string url)
    {
        if (url.Contains("://*", StringComparison.Ordinal) || url.Contains("://+", StringComparison.Ordinal))
        {
            return false;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;
    }
}
