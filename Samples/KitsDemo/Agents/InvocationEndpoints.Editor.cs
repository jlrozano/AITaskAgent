using System.Text.Json.Nodes;
using AITaskAgent.Agents;
using AITaskAgent.LLM.Skills;

namespace KitsDemo.Agents;

/// <summary>
/// The editor's endpoints of the Configuration tab: the content of the skills, the detail and the instructions override
/// of the agents, and the coordinator's own prompts (read only).
/// </summary>
/// <remarks>
/// <list type="table">
/// <item><term><c>GET /api/invocation/skills/{name}</c></term><description>The skill as the list shows it, plus its <c>file</c>
/// (<c>name</c>, <c>description</c>, <c>argumentHint</c>, <c>userInvocable</c>, <c>disableModelInvocation</c>, <c>body</c>),
/// its <c>resources</c> (files of its folder), the parser's <c>warnings</c> and, for a customized one, the shipped
/// <c>original</c>.</description></item>
/// <item><term><c>POST /api/invocation/skills</c></term><description>Creates a user skill from a <c>file</c> object; 201 with the detail.</description></item>
/// <item><term><c>PUT /api/invocation/skills/{name}/content</c></term><description>Rewrites a user skill (another <c>name</c> renames it).</description></item>
/// <item><term><c>DELETE /api/invocation/skills/{name}/content</c></term><description>Deletes a user skill; for a customized one, the shipped skill is back.</description></item>
/// <item><term><c>POST /api/invocation/skills/{name}/duplicate</c></term><description>Copies a shipped skill to the user skills; 201 with the detail.</description></item>
/// <item><term><c>GET /api/invocation/agents/{name}</c></term><description>The agent as the list shows it, plus <c>systemPrompt</c>,
/// <c>tools</c>, <c>skills</c>, <c>mode</c>, the shipped <c>original</c> when it has an override, and the <c>addedPrompts</c>
/// the host or the coordinator put after its instructions.</description></item>
/// <item><term><c>DELETE /api/invocation/agents/{name}/content</c></term><description>Removes the instructions override of a shipped agent.</description></item>
/// <item><term><c>GET /api/invocation/prompts</c></term><description>The coordinator's prompts in the request's language, and the demo's own.</description></item>
/// </list>
/// </remarks>
public static partial class InvocationEndpoints
{
    private static void MapEditorEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/skills/{name}", SkillDetail);
        group.MapPost("/skills", CreateSkillAsync);
        group.MapPut("/skills/{name}/content", UpdateSkillAsync);
        group.MapDelete("/skills/{name}/content", DeleteSkillAsync);
        group.MapPost("/skills/{name}/duplicate", DuplicateSkillAsync);
        group.MapGet("/agents/{name}", AgentDetailAsync);
        group.MapDelete("/agents/{name}/content", RestoreAgentContent);
        group.MapGet("/prompts", Prompts);
    }

    // ------------------------------------------------------------------ skills

    private static IResult SkillDetail(string name, HttpContext http)
    {
        Context c = new(http.RequestServices, DemoLanguage.Of(http.Request));
        return c.Skills.FirstOrDefault(s => s.Skill.Name == name) is { } entry
            ? Json(c.SkillDetail(entry))
            : NotFound(c.Language, InvocationOverrides.Skills, name);
    }

    private static async Task<IResult> CreateSkillAsync(HttpContext http, CancellationToken cancellationToken) =>
        await SkillWriteAsync(http, async (c, store, draft) =>
        {
            DemoSkillEntry created = await store.CreateAsync(draft!, cancellationToken);
            await c.Overrides.RemoveAsync(InvocationOverrides.Skills, created.Skill.Name, cancellationToken);
            return Json(c.SkillDetail(created), StatusCodes.Status201Created);
        }, needsDraft: true, cancellationToken);

    private static async Task<IResult> UpdateSkillAsync(string name, HttpContext http, CancellationToken cancellationToken) =>
        await SkillWriteAsync(http, async (c, store, draft) =>
        {
            DemoSkillEntry updated = await store.UpdateAsync(name, draft!, cancellationToken);
            // The file is the truth of a user skill: no override of its name (nor of the old one, after a rename) is kept.
            await c.Overrides.RemoveAsync(InvocationOverrides.Skills, name, cancellationToken);
            await c.Overrides.RemoveAsync(InvocationOverrides.Skills, updated.Skill.Name, cancellationToken);
            return Json(c.SkillDetail(updated));
        }, needsDraft: true, cancellationToken);

    private static async Task<IResult> DeleteSkillAsync(string name, HttpContext http, CancellationToken cancellationToken) =>
        await SkillWriteAsync(http, async (c, store, _) =>
        {
            if (!store.Delete(name))
            {
                return store.Find(name) is { Origin: DemoSkillOrigin.Builtin }
                    ? SkillError(c.Language, new SkillStoreException(DemoSkillStore.NotEditableCode, string.Empty), name)
                    : NotFound(c.Language, InvocationOverrides.Skills, name);
            }

            await c.Overrides.RemoveAsync(InvocationOverrides.Skills, name, cancellationToken);
            DemoSkillEntry? shipped = store.Find(name);
            return Json(new JsonObject { ["deleted"] = name, ["item"] = shipped is null ? null : c.SkillItem(shipped) });
        }, needsDraft: false, cancellationToken);

    private static async Task<IResult> DuplicateSkillAsync(string name, HttpContext http, CancellationToken cancellationToken) =>
        await SkillWriteAsync(http, async (c, store, _) =>
        {
            // The copy takes the flags in effect (the shipped file with its overrides), and the overrides go: from now on
            // the user's file is the truth.
            SkillDefinition? effective = store.Find(name) is { Origin: DemoSkillOrigin.Builtin } shipped ? c.Overrides.Apply(shipped.Skill) : null;
            DemoSkillEntry copy = await store.DuplicateAsync(name, cancellationToken);
            if (effective is not null && (effective.UserInvocable != copy.Skill.UserInvocable || effective.DisableModelInvocation != copy.Skill.DisableModelInvocation))
            {
                SkillDefinition s = copy.Skill;
                copy = await store.UpdateAsync(name, new SkillDraft(s.Name, s.Description, s.ArgumentHint, effective.UserInvocable, effective.DisableModelInvocation, s.Instructions), cancellationToken);
            }

            await c.Overrides.RemoveAsync(InvocationOverrides.Skills, name, cancellationToken);
            return Json(c.SkillDetail(copy), StatusCodes.Status201Created);
        }, needsDraft: false, cancellationToken);

    /// <summary>The shared part of a write: the store, the body (when it carries a draft) and the mapping of the store's refusals.</summary>
    private static async Task<IResult> SkillWriteAsync(HttpContext http, Func<Context, DemoSkillStore, SkillDraft?, Task<IResult>> write, bool needsDraft, CancellationToken cancellationToken)
    {
        Context c = new(http.RequestServices, DemoLanguage.Of(http.Request));
        if (c.SkillStore is not { } store)
        {
            return NotFound(c.Language, InvocationOverrides.Skills, string.Empty);
        }

        SkillDraft? draft = null;
        if (needsDraft)
        {
            (JsonObject? body, bool tooLarge) = await ReadBodyAsync(http.Request, cancellationToken);
            if (tooLarge)
            {
                return TooLarge(c.Language);
            }

            if (body is null || !TryDraft(body, out draft))
            {
                return Error(StatusCodes.Status400BadRequest, "request.invalid", c.Language.Pick(
                    "A JSON object was expected: name, description and body are text, argumentHint text or null, userInvocable a boolean and disableModelInvocation a boolean or null.",
                    "Se esperaba un objeto JSON: name, description y body son texto; argumentHint, texto o null; userInvocable, un booleano; y disableModelInvocation, un booleano o null."));
            }
        }

        try
        {
            return await write(c, store, draft);
        }
        catch (SkillStoreException e)
        {
            return SkillError(c.Language, e, draft?.Name ?? string.Empty);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Error(StatusCodes.Status500InternalServerError, "skills.io", c.Language.Pick(
                $"The skill could not be written: {e.Message}", $"No se pudo escribir la skill: {e.Message}"));
        }
    }

    private static bool TryDraft(JsonObject body, out SkillDraft? draft)
    {
        draft = null;
        if (!TryText(body, "name", out string? name) || name is null
            || !TryText(body, "description", out string? description)
            || !TryText(body, "argumentHint", out string? hint)
            || !TryText(body, "body", out string? text)
            || !TryFlag(body, "userInvocable", out bool? user)
            || !TryFlag(body, "disableModelInvocation", out bool? disable))
        {
            return false;
        }

        draft = new SkillDraft(name, description ?? string.Empty, hint, user ?? true, disable, text ?? string.Empty);
        return true;
    }

    private static IResult SkillError(UiLanguage language, SkillStoreException e, string name) => e.Code switch
    {
        DemoSkillStore.InvalidCode => Error(StatusCodes.Status400BadRequest, e.Code, language.Pick(
            $"The skill is not valid: {e.Message}", $"La skill no es válida: {e.Message}")),
        DemoSkillStore.ExistsCode => Error(StatusCodes.Status409Conflict, e.Code, language.Pick(
            $"There is already a skill with that name ({e.Message})", $"Ya hay una skill con ese nombre ({e.Message})")),
        DemoSkillStore.NotFoundCode => NotFound(language, InvocationOverrides.Skills, name),
        DemoSkillStore.TooLargeCode => Error(StatusCodes.Status413PayloadTooLarge, e.Code, language.Pick(
            $"The skill is too large: {e.Message}", $"La skill es demasiado grande: {e.Message}")),
        _ => Error(StatusCodes.Status400BadRequest, DemoSkillStore.NotEditableCode, language.Pick(
            "A shipped skill is read only: duplicate it to edit the copy.",
            "Una skill de serie es de solo lectura: duplícala para editar la copia.")),
    };

    // ------------------------------------------------------------------ agents

    private static async Task<IResult> AgentDetailAsync(string name, HttpContext http, CancellationToken cancellationToken)
    {
        Context c = new(http.RequestServices, DemoLanguage.Of(http.Request));
        if (c.SystemAgents.FirstOrDefault(a => a.Name == name) is { } system)
        {
            return Json(c.AgentDetail(c.SystemItem(system), c.Content(system), system));
        }

        if (c.Catalog.FirstOrDefault(a => a.Name == name) is { } agent)
        {
            return Json(c.AgentDetail(c.CatalogItem(agent), c.Content(agent), agent));
        }

        return c.Library is { } library && await library.GetAsync(name, cancellationToken) is { } kept
            ? Json(c.AgentDetail(c.LibraryItem(kept), kept, null))
            : NotFound(c.Language, InvocationOverrides.Agents, name);
    }

    private static IResult RestoreAgentContent(string name, HttpContext http)
    {
        Context c = new(http.RequestServices, DemoLanguage.Of(http.Request));
        AgentSpecification? shipped = c.SystemAgents.FirstOrDefault(a => a.Name == name) ?? c.Catalog.FirstOrDefault(a => a.Name == name);
        if (shipped is null)
        {
            return NotFound(c.Language, InvocationOverrides.Agents, name);
        }

        c.AgentOverrides?.Remove(name);
        JsonObject item = c.SystemAgents.Contains(shipped) ? c.SystemItem(shipped) : c.CatalogItem(shipped);
        return Json(c.AgentDetail(item, shipped, shipped));
    }

    // ------------------------------------------------------------------ prompts

    private static IResult Prompts(HttpContext http)
    {
        Context c = new(http.RequestServices, DemoLanguage.Of(http.Request));
        string? directory = c.DemoCatalog?.CoordinatorPromptsDirectory(c.Language);
        AgentPromptProvider provider;
        string? problem = null;
        try
        {
            provider = AgentPromptProvider.Load(directory);
        }
        catch (Exception e) when (e is AgentPromptException or IOException or UnauthorizedAccessException)
        {
            provider = AgentPromptProvider.Embedded;
            problem = e.Message;
        }

        JsonArray items = [];
        if (c.DemoCatalog is { } catalog)
        {
            items.Add(PromptItem("principal-creation", "host", overridden: false, catalog.PrincipalCreationPrompt));
            items.Add(PromptItem("agent-tool-limit", "host", overridden: false, catalog.ToolLimitPrompt));
        }

        foreach (string name in AgentPromptProvider.Names.Order(StringComparer.Ordinal))
        {
            bool overridden = provider.Overridden.Contains(name);
            items.Add(PromptItem(name, overridden ? "demo" : "framework", overridden, provider.GetTemplate(name) ?? string.Empty));
        }

        return Json(new JsonObject
        {
            ["directory"] = directory is null ? null : Path.GetRelativePath(AppContext.BaseDirectory, directory).Replace('\\', '/'),
            ["problem"] = problem,
            ["items"] = items
        });

        static JsonObject PromptItem(string name, string source, bool overridden, string text) =>
            new() { ["name"] = name, ["source"] = source, ["overridden"] = overridden, ["text"] = text };
    }
}
