using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesignerWeb.Hosting;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// The library of the workspace (specification §6, §9.2): configurations and step templates, always reused by copy. Both kinds
/// share list, delete, rename, import and export; configurations add read, edit, save from a package and apply; templates add
/// read, save from a selection, suggest parameters, edit and instantiate. Errors: 404 <c>library_item_not_found</c>, 409
/// <c>library_name_conflict</c>, 422 <c>invalid_template</c> / <c>invalid_parameters</c> / <c>invalid_selection</c> (see <c>ApiPipeline.Map</c>).
/// </summary>
public static class LibraryEndpoints
{
    public static void MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/library");

        // ── Common to both kinds: {kind} is `configs` or `templates` ─────────────────────────

        group.MapGet("/{kind}", (string kind, LibraryStore library) => Results.Json(library.List(Kind(kind))));

        // Zip body, like POST /packages/import (20 MiB, same checks); `?name=` overrides the manifest's name.
        group.MapPost("/{kind}/import", async (string kind, HttpContext context, LibraryStore library) =>
        {
            var parsed = Kind(kind);
            var bytes = await RequestBody.ReadBytesAsync(context, ApiPipeline.ImportLimit, ApiPipeline.ZipTooLarge);
            var name = context.Request.Query["name"].FirstOrDefault();
            using var stream = new MemoryStream(bytes);
            return Results.Json(library.Import(parsed, stream, string.IsNullOrWhiteSpace(name) ? null : name), statusCode: StatusCodes.Status201Created);
        });

        // The zip as stored. A configuration also takes `secrets=strip` (and `style`, `format=json`), like a package's export.
        group.MapGet("/{kind}/{name}/export", (string kind, string name, HttpContext context, LibraryStore library) =>
        {
            var parsed = Kind(kind);
            var secrets = (context.Request.Query["secrets"].FirstOrDefault() ?? "keep").ToLowerInvariant();
            if (secrets is not ("keep" or "strip"))
            {
                return ApiErrors.BadRequest("'secrets' must be keep or strip.").ToResult();
            }

            if (secrets == "strip" && parsed != LibraryKind.Config)
            {
                return ApiErrors.BadRequest("'secrets=strip' only applies to configurations.").ToResult();
            }

            var style = ExportResponses.Style(context);
            if (style.Error != null)
            {
                return style.Error.ToResult();
            }

            var exported = library.Export(parsed, name);
            if (secrets == "strip")
            {
                var contents = PackageArchive.Read(exported.Content);
                var stripped = PackageSecrets.Strip(contents, style.Value);
                exported = new ExportedPackage(exported.FileName, PackageArchive.Write(contents), stripped.RequiredVariables, stripped.Blanked);
            }

            return ExportResponses.Respond(context, exported, secrets == "strip");
        });

        group.MapDelete("/{kind}/{name}", (string kind, string name, LibraryStore library) =>
        {
            var parsed = Kind(kind);
            return library.Delete(parsed, name) ? Results.NoContent() : Missing(parsed, name).ToResult();
        });

        group.MapPost("/{kind}/{name}/rename", async (string kind, string name, HttpContext context, LibraryStore library) =>
        {
            var parsed = Kind(kind);
            var body = await RequestBody.ReadAsync<RenameRequest>(context);
            return Results.Json(library.Rename(parsed, name, body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' is required."))));
        });

        // ── Configurations (RF-10..14) ──────────────────────────────────────────────────────

        // The configuration with its secrets masked, as the package's editor gets it.
        group.MapGet("/configs/{name}", (string name, LibraryStore library) => Results.Json(library.ReadConfig(name)));

        // 204, or 200 { warnings, changed } when the save has something to say. 423 secrets_locked / 422 wrong_master_key as a package's.
        group.MapPut("/configs/{name}", async (string name, HttpContext context, LibraryStore library) =>
        {
            var config = await RequestBody.ReadAsync<JsonObject>(context);
            var saved = library.SaveConfig(name, config);
            return saved.Warnings.Count == 0 ? Results.NoContent() : Results.Json(new WarningsResponse(saved.Warnings, saved.Changed));
        });

        // «Guardar como configuración»: the open package's configuration (as the user sees it), keeping or stripping the keys.
        group.MapPost("/configs", async (HttpContext context, PackageStore packages, LibraryStore library) =>
        {
            var body = await RequestBody.ReadAsync<CreateConfigRequest>(context);
            var name = body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' is required."));
            var session = PackageEndpoints.Session(packages, body.FromPackage ?? throw new ApiException(ApiErrors.BadRequest("'fromPackage' (an open package id) is required.")));
            var mode = (body.Secrets ?? "keep").ToLowerInvariant() switch
            {
                "keep" => SecretsExportMode.Keep,
                "strip" => SecretsExportMode.Strip,
                _ => throw new ApiException(ApiErrors.BadRequest("'secrets' must be keep or strip."))
            };
            var style = (body.Style ?? "variables").ToLowerInvariant() switch
            {
                "variables" => StripStyle.Variables,
                "empty" => StripStyle.Empty,
                _ => throw new ApiException(ApiErrors.BadRequest("'style' must be variables or empty."))
            };
            var summary = library.SaveConfigFromPackage(name, session, mode, style, body.Description, body.Overwrite == true);
            return Results.Json(summary, statusCode: StatusCodes.Status201Created);
        });

        // «Aplicar configuración…»: writes the working copy's config.json (unsaved until «Guardar»). The result lists the conflicts
        // kept (merge), the secrets to type again and warnings; applying a configuration with MCP servers leaves the package
        // untrusted until the user confirms them (trust is not recorded here).
        group.MapPost("/configs/{name}/apply", async (string name, HttpContext context, PackageStore packages, LibraryStore library) =>
        {
            var body = await RequestBody.ReadAsync<ApplyConfigRequest>(context);
            var session = PackageEndpoints.Session(packages, body.Package ?? throw new ApiException(ApiErrors.BadRequest("'package' (an open package id) is required.")));
            var mode = (body.Mode ?? "replace").ToLowerInvariant() switch
            {
                "replace" => ApplyMode.Replace,
                "merge" => ApplyMode.Merge,
                _ => throw new ApiException(ApiErrors.BadRequest("'mode' must be replace or merge."))
            };
            return Results.Json(ApplyChecked(() => library.ApplyConfig(name, session, mode, body.Sections)));
        });

        // The sections a library configuration has, with their counts: the checkboxes of «Aplicar configuración…» (§20.1).
        group.MapGet("/configs/{name}/sections", (string name, LibraryStore library) => Results.Json(library.DescribeConfigSections(name)));

        // The same for the saved config.json of another package of the workspace («Otro paquete»).
        group.MapGet("/configs/from-package/{id}/sections", (string id, LibraryStore library) => Results.Json(library.DescribePackageConfigSections(id)));

        // «Importar de otro paquete»: the same as apply, but the source is the saved config.json of another package of the workspace
        // (providers, profiles, Timeouts, Storage...), so nothing has to be typed again. Keys travel as stored (never in plaintext).
        group.MapPost("/configs/from-package", async (HttpContext context, PackageStore packages, LibraryStore library) =>
        {
            var body = await RequestBody.ReadAsync<ApplyConfigFromPackageRequest>(context);
            var session = PackageEndpoints.Session(packages, body.Package ?? throw new ApiException(ApiErrors.BadRequest("'package' (an open package id) is required.")));
            var source = body.FromPackage ?? throw new ApiException(ApiErrors.BadRequest("'fromPackage' (a package id) is required."));
            var mode = (body.Mode ?? "merge").ToLowerInvariant() switch
            {
                "replace" => ApplyMode.Replace,
                "merge" => ApplyMode.Merge,
                _ => throw new ApiException(ApiErrors.BadRequest("'mode' must be replace or merge."))
            };
            return Results.Json(ApplyChecked(() => library.ApplyConfigFromPackage(source, session, mode, body.Sections)));
        });

        // ── Templates (RF-20..25, §7) ───────────────────────────────────────────────────────

        // { manifest, template, layout?, parameters?, requires, schemas[], prompts[], sha256, warnings[] }.
        group.MapGet("/templates/{name}", async (string name, LibraryStore library) => Results.Json(await library.GetTemplateAsync(name)));

        // «Guardar como plantilla», step 1: the candidates for parameters of a selection (one step with its subtree, or consecutive
        // siblings). The document is the one being edited (it may have unsaved steps); by default the working copy's.
        group.MapPost("/templates/suggest", async (HttpContext context, PackageStore packages, LibraryStore library) =>
        {
            var body = await RequestBody.ReadAsync<SuggestTemplateRequest>(context);
            var session = PackageEndpoints.Session(packages, body.Package ?? throw new ApiException(ApiErrors.BadRequest("'package' (an open package id) is required.")));
            var stepIds = body.StepIds is { Count: > 0 } ids ? ids : throw new ApiException(ApiErrors.BadRequest("'stepIds' is required."));
            return Results.Json(library.SuggestTemplateParameters(session, stepIds, body.Document));
        });

        // Step 2: saves the selection as library/templates/<name>.zip with the parameters the user chose (keys of the candidates).
        group.MapPost("/templates", async (HttpContext context, PackageStore packages, LibraryStore library) =>
        {
            var body = await RequestBody.ReadAsync<SaveTemplateRequest>(context);
            var name = body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' is required."));
            var session = PackageEndpoints.Session(packages, body.FromPackage ?? throw new ApiException(ApiErrors.BadRequest("'fromPackage' (an open package id) is required.")));
            var stepIds = body.StepIds is { Count: > 0 } ids ? ids : throw new ApiException(ApiErrors.BadRequest("'stepIds' is required."));
            var request = new CreateTemplateRequest
            {
                Name = name,
                Description = body.Description,
                StepIds = stepIds,
                Parameters = body.Parameters ?? [],
                Document = body.Document,
                Overwrite = body.Overwrite == true
            };
            return Results.Json(await library.CreateTemplateFromSelectionAsync(session, request), statusCode: StatusCodes.Status201Created);
        });

        // RF-24 / RF-25: replaces the whole content (description, parameters, steps, layout, schemas and prompts) of a template.
        group.MapPut("/templates/{name}", async (string name, HttpContext context, LibraryStore library) =>
        {
            var content = await RequestBody.ReadAsync<TemplateContent>(context);
            return Results.Json(await library.SaveTemplateAsync(name, content));
        });

        // RF-21..22: validates the values, substitutes, remaps ids, copies or reuses schemas and prompts and records the origin in the
        // working copy; the steps go back for the frontend to insert (one undo step). `availableTools` comes from the package's
        // configuration only when the template names tools and the package is trusted (listing starts MCP servers): otherwise the
        // tools are not checked, and an untrusted package gets a warning saying so.
        group.MapPost("/templates/{name}/instantiate", async (string name, HttpContext context, PackageStore packages, LibraryStore library,
            ToolCatalog tools, PackageTrust trust, ILoggerFactory loggers, CancellationToken cancellation) =>
        {
            var body = await RequestBody.ReadAsync<InstantiateTemplateRequest>(context);
            var session = PackageEndpoints.Session(packages, body.Package ?? throw new ApiException(ApiErrors.BadRequest("'package' (an open package id) is required.")));

            string? skipped = null;
            IReadOnlyCollection<string>? available = null;
            if ((await library.GetTemplateAsync(name)).Requires.Tools.Count > 0)
            {
                if (trust.Describe(session).Trusted)
                {
                    var listing = await tools.ListAsync(session.Config, cancellation);
                    ToolProblemLog.Write(loggers.CreateLogger("WorkflowDesignerWeb.Api"), listing.Problems);

                    available = [.. listing.Tools.Select(t => t.Name)];
                }
                else
                {
                    skipped = "No se han comprobado las tools de la plantilla: el paquete no es de confianza (confía en él para listarlas).";
                }
            }

            var request = new InstantiateRequest
            {
                Params = body.Params,
                Prefix = body.Prefix,
                ExistingIds = body.ExistingIds,
                X = body.X,
                Y = body.Y
            };
            var result = await library.InstantiateAsync(name, session, request, available);
            return Results.Json(skipped == null ? result : result with { Warnings = [.. result.Warnings, skipped] });
        });
    }

    // 400 for unknown or empty `sections` (ConfigSections.Normalize throws ArgumentException).
    private static ConfigApplyResult ApplyChecked(Func<ConfigApplyResult> apply)
    {
        try
        {
            return apply();
        }
        catch (ArgumentException ex)
        {
            throw new ApiException(ApiErrors.BadRequest(ex.Message));
        }
    }

    private static LibraryKind Kind(string segment) =>
        LibraryKinds.TryParse(segment, out var kind)
            ? kind
            : throw new ApiException(ApiErrors.NotFound($"Unknown library kind '{segment}': use configs or templates.") with { Code = "library_kind_unknown" });

    private static ApiError Missing(LibraryKind kind, string name) =>
        ApiErrors.NotFound(new LibraryItemNotFoundException(kind, name).Message) with { Code = "library_item_not_found" };
}
