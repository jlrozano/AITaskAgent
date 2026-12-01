using AITaskAgent.NugetLoader;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesignerWeb.Hosting;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// Packages (specification §9.2): the list, create, import / export, the edit session (open, save, save as, close, rename,
/// delete) and everything inside an open package (workflow, yaml, config, schemas, prompts, validate, tools, trust).
/// The routes that need an edit session answer 404 <c>package_not_open</c> when the package is not open.
/// </summary>
public static class PackageEndpoints
{
    public static void MapPackageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/packages");

        // ── The packages of the workspace ────────────────────────────────────

        group.MapGet("", (PackageStore store) => Results.Json(store.List()));

        // `fromConfig` (RF-01, RF-13): a copy of a library configuration, secrets as they are (the verifier travels with them).
        group.MapPost("", async (HttpContext context, PackageStore store, LibraryStore library) =>
        {
            var body = await RequestBody.ReadAsync<CreatePackageRequest>(context);
            var name = body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' is required."));
            var created = string.IsNullOrEmpty(body.FromConfig)
                ? store.Create(name, body.Description)
                : library.CreatePackage(name, body.FromConfig, body.Description);
            return Results.Json(created, statusCode: StatusCodes.Status201Created);
        });

        // The only route with a zip body (20 MiB, CrossSiteGuard like every POST): validated whole before anything is written.
        group.MapPost("/import", async (HttpContext context, PackageStore store) =>
        {
            var bytes = await RequestBody.ReadBytesAsync(context, ApiPipeline.ImportLimit, ApiPipeline.ZipTooLarge);
            var name = context.Request.Query["name"].FirstOrDefault();
            using var stream = new MemoryStream(bytes);
            return Results.Json(store.Import(stream, string.IsNullOrWhiteSpace(name) ? null : name), statusCode: StatusCodes.Status201Created);
        });

        // Two zips with the same id (a copy made by hand) are listed with `duplicate-id`; the id is ambiguous, so the zip is
        // named by its file name: it gets a new id (specification §4.5). Not in the §9.2 table: added for that flow.
        group.MapPost("/new-id", async (HttpContext context, PackageStore store) =>
        {
            var body = await RequestBody.ReadAsync<PackageNameRequest>(context);
            var name = body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' (the file name of the zip, without .zip) is required."));
            return Results.Json(store.AssignNewId(name));
        });

        // ── One package ──────────────────────────────────────────────────────

        group.MapGet("/{id}", (string id, PackageStore store, PackageTrust trust) =>
        {
            var summary = store.Get(Valid(id));
            var session = store.GetOpen(id);
            return Results.Json(new PackageDetailResponse(summary, session == null ? null : Describe(store, trust, session), trust.Describe(id)));
        });

        group.MapPost("/{id}/open", async (string id, HttpContext context, PackageStore store, PackageTrust trust) =>
        {
            var body = await RequestBody.ReadOptionalAsync<OpenPackageRequest>(context);
            var recovery = (body?.Recovery ?? "ask").ToLowerInvariant() switch
            {
                "ask" => RecoveryChoice.Ask,
                "recover" => RecoveryChoice.Recover,
                "discard" => RecoveryChoice.Discard,
                _ => throw new ApiException(ApiErrors.BadRequest("'recovery' must be ask, recover or discard."))
            };

            var result = store.Open(Valid(id), recovery);
            return result.Session == null
                ? Results.Json(new PackageOpenResponse(null, false, null, null, true, null, null))
                : Results.Json(Describe(store, trust, result.Session));
        });

        group.MapPost("/{id}/save", async (string id, HttpContext context, PackageStore store) =>
        {
            var body = await RequestBody.ReadOptionalAsync<SavePackageRequest>(context);
            var result = store.Save(Session(store, id), body?.Force == true);
            return Results.Json(new SavePackageResponse(result.Changed, result.Package, result.Warnings ?? []));
        });

        group.MapPost("/{id}/save-as", async (string id, HttpContext context, PackageStore store, PackageTrust trust) =>
        {
            var body = await RequestBody.ReadAsync<PackageNameRequest>(context);
            var name = body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' is required."));
            var session = Session(store, id);
            var wasTrusted = trust.Describe(session).Trusted;
            var summary = store.SaveAs(session, name);
            if (wasTrusted)
            {
                // The copy comes from this designer's own session: it keeps the trust of the package it was made from.
                trust.Record(session.PackageId, trust.Describe(session).Hash);
            }

            return Results.Json(summary, statusCode: StatusCodes.Status201Created);
        });

        group.MapPost("/{id}/close", async (string id, HttpContext context, PackageStore store) =>
        {
            var body = await RequestBody.ReadOptionalAsync<ClosePackageRequest>(context);
            store.Close(Session(store, id), body?.Discard == true);
            return Results.NoContent();
        });

        group.MapPost("/{id}/rename", async (string id, HttpContext context, PackageStore store) =>
        {
            var body = await RequestBody.ReadAsync<PackageNameRequest>(context);
            var name = body.Name ?? throw new ApiException(ApiErrors.BadRequest("'name' is required."));
            return Results.Json(store.Rename(Valid(id), name));
        });

        group.MapDelete("/{id}", (string id, PackageStore store) =>
            store.Delete(Valid(id)) ? Results.NoContent() : PackageMissing(id).ToResult());

        // The saved zip (unsaved edits of an open package are not in it). `secrets=strip` removes every key (specification §5.6):
        // each one becomes ${WD_<SERVER>_<KEY>} (`style=variables`, default) or empty (`style=empty`), the `Secrets` section goes,
        // and the variables the recipient must define travel in `X-Required-Variables` (comma separated), or in the body with
        // `format=json` ({ fileName, contentBase64, requiredVariables, blanked }). No password is needed to strip.
        group.MapGet("/{id}/export", (string id, HttpContext context, PackageStore store) =>
        {
            var secrets = (context.Request.Query["secrets"].FirstOrDefault() ?? "keep").ToLowerInvariant();
            if (secrets != "keep" && secrets != "strip")
            {
                return ApiErrors.BadRequest("'secrets' must be keep or strip.").ToResult();
            }

            var style = ExportResponses.Style(context);
            if (style.Error != null)
            {
                return style.Error.ToResult();
            }

            var exported = secrets == "strip" ? store.Export(Valid(id), SecretsExportMode.Strip, style.Value) : store.Export(Valid(id));
            return ExportResponses.Respond(context, exported, secrets == "strip");
        });

        // ── Inside an open package ───────────────────────────────────────────

        group.MapGet("/{id}/workflow", (string id, PackageStore store, YamlReader reader) =>
        {
            var workspace = Session(store, id).Workspace;
            var yaml = workspace.ReadWorkflow();
            var document = reader.Read(yaml).Document;
            return Results.Json(new WorkflowFileResponse(document, workspace.ReadLayout() ?? new WorkflowLayout(), yaml));
        });

        group.MapPut("/{id}/workflow", async (string id, HttpContext context, PackageStore store, PackageTrust trust, StepCatalog catalog) =>
        {
            var session = Session(store, id);
            var body = await RequestBody.ReadAsync<SaveWorkflowRequest>(context);
            var document = body.Document ?? throw new ApiException(ApiErrors.BadRequest("'document' is required."));
            var yaml = YamlEmitter.Emit(document);
            var wasTrusted = trust.Describe(session).Trusted;
            session.Workspace.SaveWorkflow(yaml, body.Layout);
            if (wasTrusted)
            {
                // Edited here by the user of an already trusted package: its commands (a new ExecStep, a changed one) are theirs.
                trust.Record(session.PackageId, trust.Describe(session).Hash);
            }

            // The plugins the steps need are derived here, by id (architecture §25.9), and travel in the manifest with the workflow.
            store.DeclarePlugins(session, PluginRequirements.Derive(document, catalog, PluginRequirements.Of(session.Manifest)));
            store.SaveEntries(session, [PackageFormat.WorkflowEntry, PackageFormat.LayoutEntry]);
            return Results.Json(new YamlResponse(yaml));
        });

        group.MapGet("/{id}/yaml", (string id, PackageStore store) =>
        {
            var session = Session(store, id);
            return Results.File(Encoding.UTF8.GetBytes(session.Workspace.ReadWorkflow()), "text/yaml; charset=utf-8", session.PackageName + ".yaml");
        });

        group.MapGet("/{id}/config", (string id, PackageStore store) => Results.Json(Session(store, id).Config.Read()));

        group.MapPut("/{id}/config", async (string id, HttpContext context, PackageStore store, PackageTrust trust) =>
        {
            var session = Session(store, id);
            var config = await RequestBody.ReadAsync<JsonObject>(context);
            var wasTrusted = trust.Describe(session).Trusted;
            // 423 secrets_locked when a new secret has to be encrypted and no master password is unlocked (RequireMasterKeyForNewSecrets);
            // 422 wrong_master_key when the unlocked password is not this package's. Nothing is written in either case.
            var saved = session.Config.SaveWithReport(config);
            if (wasTrusted)
            {
                // Edited here by the user of an already trusted package: the new MCP servers and folders are theirs.
                trust.Record(session.PackageId, trust.Describe(session).Hash);
            }

            // The zip is brought up to date with this entry alone (the sessions' turns run the saved zip): a workflow, schema or prompt
            // edited and not saved stays unsaved. 409 when the zip was changed from outside, like saving the package.
            var packed = store.SaveEntries(session, [PackageFormat.ConfigEntry]);
            IReadOnlyList<string> warnings = [.. saved.Warnings.Concat(packed.Warnings ?? []).Distinct()];

            // 204 as always (the zip is already updated), unless the save has something to say (a secret kept as enc:v1, a value that could not be resealed): then 200.
            return warnings.Count == 0 ? Results.NoContent() : Results.Json(new WarningsResponse(warnings, saved.Changed, SavedToPackage: true));
        });

        var schemas = group.MapGroup("/{id}/schemas");
        schemas.MapGet("", (string id, PackageStore store) => Results.Json(Session(store, id).Workspace.ListSchemas()));
        schemas.MapGet("/{name}", (string id, string name, PackageStore store) =>
            Results.Content(Session(store, id).Workspace.ReadSchema(name), "application/json; charset=utf-8"));
        schemas.MapPut("/{name}", async (string id, string name, HttpContext context, PackageStore store) =>
        {
            var session = Session(store, id);
            WorkspaceStore.ValidateName(name);
            var schema = await RequestBody.ReadAsync<JsonObject>(context);
            try
            {
                await session.Workspace.SaveSchemaAsync(name, schema.ToJsonString());
            }
            catch (ArgumentException ex) when (ex is not InvalidWorkspaceNameException)
            {
                throw new ApiException(ApiErrors.Unprocessable(ex.Message));
            }

            store.SaveEntries(session, [SchemaEntry(name)]);
            return Results.NoContent();
        });
        schemas.MapDelete("/{name}", (string id, string name, PackageStore store) =>
        {
            var session = Session(store, id);
            WorkspaceStore.ValidateName(name);
            if (!session.Workspace.DeleteSchema(name))
            {
                return ApiErrors.NotFound($"Schema '{name}' does not exist.").ToResult();
            }

            store.SaveEntries(session, [], [SchemaEntry(name)]);
            return Results.NoContent();
        });

        var prompts = group.MapGroup("/{id}/prompts");
        prompts.MapGet("", (string id, PackageStore store) => Results.Json(Session(store, id).Workspace.ListPrompts()));
        prompts.MapGet("/{name}", (string id, string name, PackageStore store) =>
            Results.Json(new PromptBody(Session(store, id).Workspace.ReadPrompt(name))));
        prompts.MapPut("/{name}", async (string id, string name, HttpContext context, PackageStore store) =>
        {
            var session = Session(store, id);
            WorkspaceStore.ValidateName(name);
            var body = await RequestBody.ReadAsync<PromptBody>(context);
            session.Workspace.SavePrompt(name, body.Text ?? throw new ApiException(ApiErrors.BadRequest("'text' is required.")));
            store.SaveEntries(session, [PromptEntry(name)]);
            return Results.NoContent();
        });
        prompts.MapDelete("/{name}", (string id, string name, PackageStore store) =>
        {
            var session = Session(store, id);
            WorkspaceStore.ValidateName(name);
            if (!session.Workspace.DeletePrompt(name))
            {
                return ApiErrors.NotFound($"Prompt '{name}' does not exist.").ToResult();
            }

            store.SaveEntries(session, [], [PromptEntry(name)]);
            return Results.NoContent();
        });

        // The C# unit of the package (architecture section 15.6): the shared declarations, and the hooks its unit adds to the engine ones.
        group.MapGet("/{id}/csharp/shared", (string id, PackageStore store) =>
            Results.Json(new SharedCSharpBody(Session(store, id).Workspace.ReadSharedCSharp())));

        group.MapPut("/{id}/csharp/shared", async (string id, HttpContext context, PackageStore store, PackageTrust trust) =>
        {
            var session = Session(store, id);
            var body = await RequestBody.ReadAsync<SharedCSharpBody>(context);
            var text = body.Text ?? throw new ApiException(ApiErrors.BadRequest("'text' is required."));
            var wasTrusted = trust.Describe(session).Trusted;
            if (text.Length == 0)
            {
                session.Workspace.DeleteSharedCSharp();
                if (wasTrusted)
                {
                    trust.Record(session.PackageId, trust.Describe(session).Hash);
                }

                store.SaveEntries(session, [], [PackageFormat.SharedCSharpEntry]);
            }
            else
            {
                session.Workspace.SaveSharedCSharp(text);
                if (wasTrusted)
                {
                    // Edited here by the user of an already trusted package: the code is theirs (the hash covers it, so a zip edited outside asks again).
                    trust.Record(session.PackageId, trust.Describe(session).Hash);
                }

                store.SaveEntries(session, [PackageFormat.SharedCSharpEntry]);
            }

            return Results.NoContent();
        });

        // The package's JavaScript (architecture section 18.5): libraries as entries of the zip, and the request for host functions.
        // Since 2026-10-23 (architecture §18.7) it also lists the methods of the plugins' script objects (with `object`) and the libraries of the
        // host and of the plugins' js/ folders (with `source`).
        app.MapGet("/api/script/catalog", (WorkflowDesigner.Core.WorkflowDesignerOptions options) =>
        {
            (var hostFunctions, var libraries) = PackageScripts.Catalog(options);
            return Results.Json(new { hostFunctions, libraries });
        });

        group.MapGet("/{id}/scripts", (string id, PackageStore store) =>
        {
            var session = Session(store, id);
            var libraries = session.Workspace.ListScripts().Select(n =>
            {
                var text = session.Workspace.ReadScript(n) ?? string.Empty;
                return new { name = n, text, sha256 = PackageArchive.Sha256Of(Encoding.UTF8.GetBytes(text)) };
            });
            return Results.Json(new { libraries, hostFunctions = PackageScripts.Requested(session.Manifest) });
        });

        group.MapPut("/{id}/scripts/{name}", async (string id, string name, HttpContext context, PackageStore store) =>
        {
            var session = Session(store, id);
            RequireScriptName(name);
            var body = await RequestBody.ReadAsync<ScriptTextBody>(context);
            var text = body.Text ?? throw new ApiException(ApiErrors.BadRequest("'text' is required."));
            if (text.Length == 0)
            {
                session.Workspace.DeleteScript(name);
                store.SaveEntries(session, [], [ScriptEntry(name)]);
            }
            else
            {
                session.Workspace.SaveScript(name, text);
                store.SaveEntries(session, [ScriptEntry(name)]);
            }

            return Results.NoContent();
        });

        group.MapDelete("/{id}/scripts/{name}", (string id, string name, PackageStore store) =>
        {
            var session = Session(store, id);
            RequireScriptName(name);
            if (!session.Workspace.DeleteScript(name))
            {
                return ApiErrors.NotFound($"The library '{name}' does not exist.").ToResult();
            }

            store.SaveEntries(session, [], [ScriptEntry(name)]);
            return Results.NoContent();
        });

        group.MapPut("/{id}/script-host", async (string id, HttpContext context, PackageStore store) =>
        {
            var session = Session(store, id);
            var body = await RequestBody.ReadAsync<ScriptHostBody>(context);
            var names = body.HostFunctions ?? throw new ApiException(ApiErrors.BadRequest("'hostFunctions' is required."));
            var known = PackageScripts.HostFunctions().Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            if (names.Where(n => !known.Contains(n.Trim())).ToList() is { Count: > 0 } unknown)
            {
                throw new ApiException(new ApiError($"Unknown host function(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", known.Order(StringComparer.Ordinal))}.")
                {
                    Code = "unknown_host_function",
                    Extra = new() { ["unknown"] = unknown }
                });
            }

            // Asking for functions changes what the package needs trust for: the hash changes and the user is asked again (nothing re-recorded here).
            store.SaveScriptHost(session, names);
            return Results.Json(new { hostFunctions = PackageScripts.Requested(session.Manifest) });
        });

        // NuGet packages of the package (architecture section 16.5): declarations and lock; restoring resolves and downloads, so it needs trust.

        group.MapGet("/{id}/nuget", (string id, PackageStore store, PackageNuget nuget) =>
            Results.Json(NugetStateDto.Of(PackageNuget.Describe(Session(store, id)), nuget.Sources)));

        group.MapPut("/{id}/nuget", async (string id, HttpContext context, PackageStore store, PackageNuget nuget, PackageTrust trust) =>
        {
            var session = Session(store, id);
            var body = await RequestBody.ReadAsync<NugetRequirementsBody>(context);
            var requires = body.Requires ?? throw new ApiException(ApiErrors.BadRequest("'requires' is required."));
            if (NugetRequirement.Problems(requires) is { Count: > 0 } problems)
            {
                throw new ApiException(new ApiError(string.Join(" ", problems)) { Code = "invalid_nuget_requirement", Extra = new() { ["problems"] = problems } });
            }

            var wasTrusted = trust.Describe(session).Trusted;
            // The lock stays only while it is the one of these declarations; otherwise the package is «not restored» until the user restores it.
            var kept = PackageNuget.Describe(session).Lock is { } existing && existing.Matches(requires) ? existing : null;
            store.SaveNuget(session, requires, kept);
            if (wasTrusted)
            {
                // Declared here by the user of an already trusted package; the hash covers them, so a zip edited outside asks again.
                trust.Record(session.PackageId, trust.Describe(session).Hash);
            }

            return Results.Json(NugetStateDto.Of(PackageNuget.Describe(session), nuget.Sources));
        });

        group.MapPost("/{id}/nuget/restore", async (string id, HttpContext context, PackageStore store, PackageNuget nuget, PackageTrust trust, CancellationToken cancellation) =>
        {
            var session = Session(store, id);
            var body = await RequestBody.ReadOptionalAsync<NugetRestoreBody>(context);
            trust.Require(trust.Describe(session));
            PackageRestoreOutcome outcome;
            var requires = PackageNuget.RequirementsOf(session.Manifest);
            try
            {
                outcome = await nuget.RestoreAsync(requires, session.Workspace.ReadNugetLock(), body?.Force == true, cancellation);
            }
            catch (NugetException ex)
            {
                var invalid = ex.Code == "invalid";
                throw new ApiException(new ApiError(ex.Message)
                {
                    Status = invalid ? StatusCodes.Status400BadRequest : StatusCodes.Status502BadGateway,
                    Code = invalid ? "invalid_nuget_requirement" : "nuget_restore_failed",
                    Extra = new() { ["reason"] = ex.Code }
                });
            }

            // The lock the designer itself produced for a package the user trusted keeps it trusted (as every edit made here does).
            store.SaveNuget(session, requires, outcome.Lock);
            trust.Record(session.PackageId, trust.Describe(session).Hash);
            return Results.Json(NugetStateDto.Of(PackageNuget.Describe(session), nuget.Sources, outcome.Notes, outcome.Resolved));
        });

        group.MapGet("/{id}/hooks", async (string id, PackageStore store, HookCatalog hooks, CancellationToken cancellation) =>
            Results.Json(await hooks.ListForAsync(Session(store, id), cancellation)));

        // Validating a workflow that names tools lists them (an MCP server is started or called): trusted packages only.
        group.MapPost("/{id}/validate", async (string id, HttpContext context, PackageStore store, WorkflowValidator validator, PackageTrust trust) =>
        {
            var session = Session(store, id);
            var body = await RequestBody.ReadAsync<DocumentRequest>(context);
            var document = body.Document ?? throw new ApiException(ApiErrors.BadRequest("'document' is required."));
            if (document.AllSteps().Any(s => s.Properties["tools"] is JsonArray { Count: > 0 }))
            {
                trust.Require(trust.Describe(session));
            }

            return Results.Json(await validator.ValidateAsync(session, document));
        });

        // The tools LLM steps can name in `tools` with the package's configuration (file tools, MCP servers); the servers that
        // could not be listed are only logged (architecture §10.2). Trusted packages only.
        group.MapGet("/{id}/tools", async (string id, PackageStore store, ToolCatalog tools, PackageTrust trust, ILoggerFactory loggers, CancellationToken cancellation) =>
        {
            var session = Session(store, id);
            trust.Require(trust.Describe(session));
            var listing = await tools.ListAsync(session.Config, cancellation);
            ToolProblemLog.Write(loggers.CreateLogger("WorkflowDesignerWeb.Api"), listing.Problems);

            return Results.Json(listing.Tools);
        });

        // The models a provider of the package lists, asked to its LLM service (ILlmService.ListModelsAsync: an API call, or a fixed list for a
        // service with nothing to ask) with the key of the saved configuration: it is decrypted here and never returned or logged (423
        // secrets_locked like a run). Trusted packages only: the key, or the environment variable a `${VAR}` names, is sent to the provider's
        // BaseUrl, which an imported package chooses.
        group.MapPost("/{id}/providers/{name}/models", async (string id, string name, PackageStore store, ProviderModelCatalog models, PackageTrust trust, CancellationToken cancellation) =>
        {
            var session = Session(store, id);
            trust.Require(trust.Describe(session));
            return Results.Json(await models.ListAsync(session.Config, name, cancellation));
        });

        // §7.7: where the steps came from. Informative: `status` is unchanged | changed (the template differs from what was
        // inserted: «la plantilla ha cambiado desde la inserción») | missing (no such template in the library any more).
        // Works on the open package (its working copy) or, when it is not open, on the saved zip.
        group.MapGet("/{id}/template-origins", (string id, PackageStore store, LibraryStore library) =>
        {
            var manifest = store.GetOpen(Valid(id))?.Manifest ?? store.ReadSaved(id).Manifest;
            return Results.Json(library.TemplateOrigins(manifest));
        });

        // Trust (specification §8): what the package would start or open, and the confirmation.
        group.MapGet("/{id}/trust", (string id, PackageStore store, PackageTrust trust) =>
        {
            Valid(id);
            return Results.Json(trust.Describe(id));
        });

        group.MapPost("/{id}/trust", async (string id, HttpContext context, PackageStore store, PackageTrust trust) =>
        {
            var body = await RequestBody.ReadOptionalAsync<TrustRequest>(context);
            Valid(id);
            var current = trust.Describe(id, body?.Document);
            if (!string.IsNullOrEmpty(body?.Hash) && !string.Equals(body.Hash, current.Hash, StringComparison.Ordinal))
            {
                throw new ApiException(new ApiError("The package's MCP servers, folders or commands changed since you reviewed them: review them again.")
                {
                    Status = StatusCodes.Status409Conflict,
                    Code = "trust_stale",
                    Extra = new() { ["trust"] = current }
                });
            }

            trust.Record(id, current.Hash);
            return Results.Json(trust.Describe(id, body?.Document));
        });
    }

    // Entry names inside the zip (specification §4.1).
    private static string SchemaEntry(string name) => $"{PackageFormat.SchemasFolder}/{name}.json";

    private static string PromptEntry(string name) => $"{PackageFormat.PromptsFolder}/{name}.md";

    private static string ScriptEntry(string name) => $"{PackageFormat.ScriptsFolder}/{name}.js";

    private static void RequireScriptName(string name)
    {
        if (!WorkspaceStore.IsValidName(name))
        {
            throw new ApiException(new ApiError($"'{name}' is not a valid library name (letters, digits, '-' and '_').") { Code = "invalid_script_name" });
        }
    }

    /// <summary>A package id of the URL: anything that is not 32 hex digits cannot exist (and never reaches a path).</summary>
    internal static string Valid(string id) =>
        PackageFormat.IsValidId(id) ? id : throw new ApiException(PackageMissing(id));

    private static ApiError PackageMissing(string id) =>
        ApiErrors.NotFound($"Package '{id}' does not exist.") with { Code = "package_not_found" };

    /// <summary>The edit session of the package, or the 404 <c>package_not_open</c>.</summary>
    internal static PackageSession Session(PackageStore store, string id) => store.RequireOpen(Valid(id));

    private static PackageOpenResponse Describe(PackageStore store, PackageTrust trust, PackageSession session) =>
        new(session.EditId, session.ReadOnly, session.LockedBy, session.Recovered ? true : null, null, store.HasChanges(session), trust.Describe(session));
}
