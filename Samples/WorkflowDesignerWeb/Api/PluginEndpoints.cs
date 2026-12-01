using AITaskAgent.NugetLoader;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Plugins;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// Body of <c>POST /api/plugins</c>: a NuGet plugin (<c>id</c> + <c>version</c>) or a folder plugin (<c>folder</c>, optionally <c>id</c> to name it when it
/// has no manifest) to install or approve and, in the second step, what the user approved.
/// </summary>
/// <param name="Id">NuGet id (or, with <paramref name="Folder"/>, the id for a folder without manifest).</param>
/// <param name="Version">NuGet: a version or range, never floating (send back the exact <c>pending.version</c> when approving). Not allowed with a folder.</param>
/// <param name="Folder">A folder plugin to approve: it has to be inside one of the plugin roots (<c>GET /api/plugins</c> → <c>roots</c>), as <c>pending[].folder</c> says.</param>
/// <param name="ApprovedSha512">The <c>pending.sha512</c> the user approved (the <c>.nupkg</c>'s, or the folder's tree hash); absent in the first step.</param>
/// <param name="ApprovedClosure">The <c>pending.closure</c> the user approved; optional (the server compares the closure with the one it showed anyway).</param>
public sealed record PluginInstallRequest(string? Id, string? Version, string? Folder, string? ApprovedSha512, string? ApprovedClosure);

/// <summary>Response of <c>POST /api/plugins</c> (200 installed, 202 waiting for approval).</summary>
/// <param name="Installed">True when the plugin is recorded (its contributions are in the catalog now, or load at the next start when <paramref name="RestartRequired"/>).</param>
/// <param name="RestartRequired">True when the installed version only takes effect after a restart.</param>
/// <param name="Report">What the loader did.</param>
/// <param name="Pending">On a 202: what would be loaded, for the user to approve; nothing was loaded.</param>
public sealed record PluginInstallResponse(
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("restartRequired")] bool RestartRequired,
    [property: JsonPropertyName("report")] LoadReportDto Report,
    [property: JsonPropertyName("pending")] TrustRequestDto? Pending = null);

/// <summary>Response of <c>DELETE /api/plugins/{id}</c>.</summary>
public sealed record PluginRemoveResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("removed")] bool Removed,
    [property: JsonPropertyName("restartRequired")] bool RestartRequired,
    [property: JsonPropertyName("message")] string Message);

/// <summary>Response of <c>POST /api/plugins/rescan</c>: one report per folder looked at that was not recorded, and the list as it is now.</summary>
public sealed record PluginRescanResponse(
    [property: JsonPropertyName("reports")] IReadOnlyList<LoadReportDto> Reports,
    [property: JsonPropertyName("list")] PluginListDto List);

/// <summary>Response of <c>DELETE /api/plugins/repo/{id}/{version}</c>.</summary>
public sealed record NupkgRemoveResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("removed")] bool Removed);

/// <summary>
/// Plugins of the open workspace over <see cref="PluginService"/> (architecture §25.9, §25.10): NuGet plugins installed while the backend runs
/// and folder plugins found in the plugin roots, both live. Installing or approving is two steps: the first <c>POST</c> answers 202 with what
/// would be loaded (hashes, assemblies, what it contributes) and loads nothing; the second, with <c>approvedSha512</c>, installs only that exact
/// content. <c>.nupkg</c> files go to the local repository with their own routes (<c>/api/plugins/files</c>, <c>/api/plugins/repo</c>): uploading
/// registers and loads nothing. The mutating routes are covered, like every other one, by the loopback-only binding and the cross-site guard
/// (<c>Sec-Fetch-Site</c>).
/// </summary>
public static partial class PluginEndpoints
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^sha512-[A-Za-z0-9+/]{86}==$")]
    private static partial Regex Sha512Pattern();

    [GeneratedRegex("^sha256-[0-9a-f]{64}$")]
    private static partial Regex ClosurePattern();

    public static void MapPluginEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugins", async (PluginService plugins, CancellationToken cancellation)
            => Results.Json(await plugins.ListAsync(cancellation)));

        // Allowed while runs are in progress: a run uses the engine collection built when it started, the catalog is swapped whole and
        // nothing is ever removed from a registry, so an install can only add.
        app.MapPost("/api/plugins", async (HttpContext context, PluginService plugins) =>
        {
            var body = await RequestBody.ReadAsync<PluginInstallRequest>(context);
            var (id, version, folder, approval) = Validate(body, plugins);
            var result = folder != null
                ? await plugins.InstallFolderAsync(folder, id, approval, context.RequestAborted)
                : await plugins.InstallAsync(id!, version!, approval, context.RequestAborted);
            var report = LoadReportDto.From(result.Report);
            if (result.Installed)
            {
                return Results.Json(new PluginInstallResponse(true, report.RestartRequired, report));
            }

            if (result.Pending is { } pending)
            {
                if (approval != null)
                {
                    // Approved something else (another hash or closure) or a request this backend did not show (expired, restarted): review again.
                    throw new ApiException(new ApiError("The plugin to approve is not the one you reviewed (or the review expired): review it again.")
                    {
                        Status = StatusCodes.Status409Conflict,
                        Code = "trust_stale",
                        Extra = new() { ["pending"] = TrustRequestDto.From(pending), ["report"] = report }
                    });
                }

                return Results.Json(new PluginInstallResponse(false, false, report, TrustRequestDto.From(pending)), statusCode: StatusCodes.Status202Accepted);
            }

            var first = result.Report.Problems.FirstOrDefault();
            throw new ApiException(ApiErrors.Unprocessable(first?.Message ?? $"Plugin '{result.Report.Id}' was not installed.") with
            {
                Code = "plugin_install_failed",
                Extra = new() { ["report"] = report }
            });
        });

        app.MapDelete("/api/plugins/{id}", async (string id, PluginService plugins, CancellationToken cancellation) =>
        {
            if (!IdPattern().IsMatch(id))
            {
                throw new ApiException(new ApiError($"'{id}' is not a valid plugin id.") { Code = "invalid_plugin" });
            }

            var result = await plugins.RemoveAsync(id, cancellation);
            if (!result.Removed)
            {
                throw new ApiException(ApiErrors.NotFound(result.Message) with { Code = "plugin_not_found" });
            }

            return Results.Json(new PluginRemoveResponse(result.Id, true, result.RestartRequired, result.Message));
        });

        // The prompts a loaded plugin brings (its templates/ folder), read-only: there is no PUT or DELETE. Same name rules and containment as the
        // package's own prompts; a plugin that is not loaded (pending, failed, only recorded) is a 404.
        app.MapGet("/api/plugins/{id}/prompts", (string id, PluginService plugins)
            => Results.Json(PluginPrompts.List(RequireLoaded(id, plugins))));
        app.MapGet("/api/plugins/{id}/prompts/{name}", (string id, string name, PluginService plugins)
            => Results.Json(new PromptBody(PluginPrompts.Read(RequireLoaded(id, plugins), name))));

        // Looks at the plugin roots again: a folder that appeared (published into <workspace>/plugins, say) is listed as waiting for trust.
        app.MapPost("/api/plugins/rescan", async (PluginService plugins, CancellationToken cancellation) =>
        {
            var reports = await plugins.RescanAsync(cancellation);
            return Results.Json(new PluginRescanResponse([.. reports.Select(LoadReportDto.From)], plugins.Describe()));
        });

        // The raw .nupkg as the body (octet-stream or zip; multipart is a 415), streamed to a temporary file of the local repository with a
        // cap (WorkflowDesigner:MaxPluginUploadBytes, 100 MiB). Nothing is installed or loaded: the install is the two-step flow above.
        // Errors: 400 invalid_nupkg, 409 package_conflict (same id and version, other bytes), 413, 415 (see ApiPipeline.Map).
        app.MapPost("/api/plugins/files", async (HttpContext context, PluginService plugins) =>
        {
            var result = await plugins.AddNupkgAsync(context.Request.Body, context.RequestAborted);
            return Results.Json(result, statusCode: StatusCodes.Status201Created);
        });

        app.MapGet("/api/plugins/repo", (PluginService plugins) => Results.Json(plugins.ListRepository()));

        // Removes a file from the local repository only: what is installed from it is not touched.
        app.MapDelete("/api/plugins/repo/{id}/{version}", (string id, string version, PluginService plugins) =>
        {
            bool removed;
            try
            {
                removed = plugins.RemoveFromRepository(id, version);
            }
            catch (ArgumentException ex)
            {
                throw new ApiException(new ApiError(ex.Message.Split('\n')[0].Trim()) { Code = "invalid_plugin" });
            }

            return removed
                ? Results.Json(new NupkgRemoveResponse(id, version, true))
                : throw new ApiException(ApiErrors.NotFound($"'{id}' {version} is not in the local repository.") with { Code = "repo_package_not_found" });
        });
    }

    /// <summary>The loaded plugin <paramref name="id"/>: 400 <c>invalid_plugin</c> for a bad id, 404 <c>plugin_not_found</c> when it is not loaded.</summary>
    private static AITaskAgent.NugetLoader.LoadedPlugin RequireLoaded(string id, PluginService plugins)
    {
        if (!IdPattern().IsMatch(id))
        {
            throw new ApiException(new ApiError($"'{id}' is not a valid plugin id.") { Code = "invalid_plugin" });
        }

        return plugins.FindLoaded(id)
            ?? throw new ApiException(ApiErrors.NotFound($"Plugin '{id}' is not loaded.") with { Code = "plugin_not_found" });
    }

    /// <summary>
    /// The id, version, folder and approval of a request, or a 400 <c>invalid_plugin</c> listing what is wrong (<c>problems</c>); a folder outside the
    /// plugin roots is a 422 <c>folder_not_allowed</c> (the browser cannot name an arbitrary path: the CLI installs those).
    /// </summary>
    private static (string? Id, string? Version, string? Folder, PluginApproval? Approval) Validate(PluginInstallRequest body, PluginService plugins)
    {
        var id = string.IsNullOrWhiteSpace(body.Id) ? null : body.Id.Trim();
        var version = string.IsNullOrWhiteSpace(body.Version) ? null : body.Version.Trim();
        var folder = string.IsNullOrWhiteSpace(body.Folder) ? null : body.Folder.Trim();
        List<string> problems = [];
        if (id != null && !IdPattern().IsMatch(id))
        {
            problems.Add($"'{id}' is not a valid plugin id (letters, digits, '.', '_' and '-', starting with a letter or digit).");
        }

        if (folder != null)
        {
            if (version != null)
            {
                problems.Add("A folder plugin has no version to ask for: send 'folder' (and 'id' only when it has no manifest).");
            }
        }
        else if (id == null)
        {
            problems.Add("'id' and 'version' (a NuGet plugin) or 'folder' (a folder plugin) are required.");
        }
        else if (version == null)
        {
            problems.Add("A version is required (an exact version or a range, never floating).");
        }
        else if (problems.Count == 0 && new NugetRequirement(id, version).Problem() is { } invalid)
        {
            problems.Add(invalid);
        }

        var sha512 = string.IsNullOrWhiteSpace(body.ApprovedSha512) ? null : body.ApprovedSha512.Trim();
        var closure = string.IsNullOrWhiteSpace(body.ApprovedClosure) ? null : body.ApprovedClosure.Trim();
        if (sha512 != null && !Sha512Pattern().IsMatch(sha512))
        {
            problems.Add("approvedSha512 must be the 'sha512-…' value of the pending request.");
        }

        if (closure != null && (sha512 == null || !ClosurePattern().IsMatch(closure)))
        {
            problems.Add(sha512 == null ? "approvedClosure needs approvedSha512." : "approvedClosure must be the 'sha256-…' value of the pending request.");
        }

        if (problems.Count > 0)
        {
            throw new ApiException(new ApiError(string.Join(" ", problems)) { Code = "invalid_plugin", Extra = new() { ["problems"] = problems } });
        }

        if (folder != null)
        {
            folder = InsideRoots(folder, plugins) ?? throw new ApiException(ApiErrors.Unprocessable(
                $"'{folder}' is not inside a plugin folder root: only folders the backend searches can be approved from here (see 'roots' of GET /api/plugins); use the command line for another path.")
                with { Code = "folder_not_allowed" });
        }

        return (id, version, folder, sha512 == null ? null : new PluginApproval(sha512, closure));
    }

    /// <summary>The full path of <paramref name="folder"/> when it is a plugin root or a folder inside one; null otherwise (UNC and device paths included).</summary>
    private static string? InsideRoots(string folder, PluginService plugins)
    {
        string full;
        try
        {
            full = Path.GetFullPath(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (PluginFolder.IsNetworkPath(full))
        {
            return null;
        }

        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var root in plugins.Roots)
        {
            var path = root.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, path, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(path + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }
        }

        return null;
    }
}
