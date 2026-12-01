using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesignerWeb.Hosting;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// The application's NuGet settings (architecture §20.2): where packages are downloaded from and where they are cached. They belong to the
/// user, not to a workspace or a package: <c>nuget.sources</c> and <c>nuget.cacheDirectory</c> of <c>settings.json</c>. Sources given by the host
/// (<c>WorkflowDesigner:NuGetSources</c>) or the environment are listed read-only; saving applies the change to the running backend.
/// </summary>
public sealed class NugetSettings(Func<WorkflowDesignerOptions> current, UserSettingsStore store, IReadOnlyList<string> explicitSources, string? explicitCache)
{
    /// <summary>The settings file's NuGet part with the old plain list folded in.</summary>
    public NuGetUserSettings Stored()
    {
        var settings = store.Load();
        return new NuGetUserSettings { Sources = settings.AllNuGetSources(), CacheDirectory = settings.NuGet?.CacheDirectory };
    }

    /// <summary>What <c>GET /api/nuget/sources</c> returns.</summary>
    public NugetSettingsDto Describe()
    {
        var settings = store.Load();
        var views = NugetUserConfig.Describe(explicitSources, settings);
        var resolved = NugetUserConfig.ResolveCache(explicitCache, settings);
        var origin = !string.IsNullOrWhiteSpace(explicitCache) ? NugetUserConfig.OriginAppSettings : resolved != null ? NugetUserConfig.OriginSettings : "default";
        var options = current();
        var effective = resolved ?? Path.GetFullPath(Path.Combine(options.ResolveDataDirectory(), "nuget"));
        return new NugetSettingsDto(
            [.. options.NuGetSources],
            views,
            effective,
            origin,
            origin == NugetUserConfig.OriginSettings ? settings.NuGet?.CacheDirectory : null,
            store.Path);
    }

    /// <summary>Validates, saves and applies the list and the cache folder.</summary>
    public NugetSettingsDto Save(IReadOnlyList<NuGetSourceEntry> entries, string? cacheDirectory)
    {
        cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory) ? null : cacheDirectory.Trim();
        var cleaned = entries.Select(e => new NuGetSourceEntry { Name = e.Name?.Trim() ?? string.Empty, Source = e.Source?.Trim() ?? string.Empty, Enabled = e.Enabled }).ToList();
        if (NugetUserConfig.Validate(cleaned, cacheDirectory) is { Count: > 0 } problems)
        {
            throw new ApiException(new ApiError(string.Join(" ", problems)) { Code = "invalid_nuget_settings", Extra = new() { ["problems"] = problems } });
        }

        if (!store.SaveNuGet(new NuGetUserSettings { Sources = cleaned, CacheDirectory = cacheDirectory }))
        {
            throw new ApiException(new ApiError("No se pudo escribir el fichero de ajustes del usuario.") { Code = "settings_not_writable" });
        }

        var settings = store.Load();
        // The options of the open workspace (a clone of the start-up ones: the next workspace opened carries these over).
        var options = current();
        options.NuGetSources = NugetSourceConfig.Resolve(explicitSources, settings);
        options.NuGetCacheDirectory = NugetUserConfig.ResolveCache(explicitCache, settings);
        return Describe();
    }
}

/// <summary>Response of <c>GET /api/nuget/sources</c>.</summary>
/// <param name="Sources">The sources in use (enabled ones, in order): the same list the package sections show.</param>
/// <param name="Entries">Every source with its origin and whether it can be edited.</param>
/// <param name="CacheDirectory">The cache folder in use.</param>
/// <param name="CacheOrigin"><c>appsettings</c> (read-only), <c>settings</c> or <c>default</c> (<c>&lt;data&gt;/nuget</c>).</param>
/// <param name="CacheSetting">What the settings file has for the cache folder (to edit), or null.</param>
/// <param name="SettingsFile">The user's settings file.</param>
public sealed record NugetSettingsDto(
    List<string> Sources,
    IReadOnlyList<NuGetSourceView> Entries,
    string CacheDirectory,
    string CacheOrigin,
    string? CacheSetting,
    string SettingsFile);

/// <summary>Body of <c>PUT /api/nuget/sources</c>: the sources of the settings file and the cache folder (null = default).</summary>
public sealed record NugetSettingsRequest(List<NuGetSourceEntry>? Sources, string? CacheDirectory);

/// <summary>Body of <c>POST /api/nuget/sources/test</c>.</summary>
public sealed record NugetProbeRequest(string? Source);

public static class NugetSettingsEndpoints
{
    public static void MapNugetSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/nuget/sources", (NugetSettings settings) => Results.Json(settings.Describe()));

        app.MapPut("/api/nuget/sources", async (HttpContext context, NugetSettings settings) =>
        {
            var body = await RequestBody.ReadAsync<NugetSettingsRequest>(context);
            return Results.Json(settings.Save(body.Sources ?? [], body.CacheDirectory));
        });

        // «Probar»: a folder must exist, an https feed answers one GET (5 s). No credentials, nothing is written.
        app.MapPost("/api/nuget/sources/test", async (HttpContext context, CancellationToken cancellation) =>
        {
            var body = await RequestBody.ReadAsync<NugetProbeRequest>(context);
            return Results.Json(await NugetUserConfig.ProbeAsync(body.Source ?? string.Empty, cancellationToken: cancellation));
        });

        // «Ver tamaño»: files, packages and bytes of the cache folder in use.
        app.MapGet("/api/nuget/cache", (NugetSettings settings) => Results.Json(NugetUserConfig.InspectCache(settings.Describe().CacheDirectory)));
    }
}
