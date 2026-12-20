using System.Text.Json.Nodes;
using AITaskAgent.Agents;
using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.Options;

namespace KitsDemo.Agents;

/// <summary>
/// The Skills, Agents and Commands sub-tabs of the Configuration tab: who may call each skill, agent and command
/// (<c>user-invocable</c>, <c>disable-model-invocation</c>), the content of the user skills and the instructions of every
/// agent.
/// </summary>
/// <remarks>
/// <para>
/// <c>GET /api/invocation</c> lists <c>skills</c> (shipped and the user's), <c>agents</c> (of the system, the catalog and
/// the library), <c>commands</c>, the <c>profiles</c> an agent may name and the <c>tools</c> a library agent may have, in
/// the language of the request. <c>PUT /api/invocation/{section}/{name}</c> changes the flags of one item (and, for an
/// agent, its description, profile, system prompt and, in the library, its tools and skills) and returns it;
/// <c>DELETE</c> restores the flags of a built-in one. The editor's own endpoints (the content of skills, the detail of
/// an agent, its content override, the coordinator's prompts) are in <c>InvocationEndpoints.Editor.cs</c>.
/// </para>
/// <para>
/// Built-in items (the shipped skills, the agents of the catalog and of the system, the coordinator's commands) are
/// changed through <see cref="InvocationOverrides"/> (flags) and <see cref="AgentOverrides"/> (instructions), never in
/// their files. The user's items are their own files: a library agent through the library
/// (<see cref="IAgentLibrary.TryUpdateAsync"/>), a user skill through <see cref="DemoSkillStore"/>. Nothing is cached:
/// the next flow, and the <c>/</c> menu, read the change.
/// </para>
/// </remarks>
public static partial class InvocationEndpoints
{
    /// <summary>Longest description of an agent (as the agent creator allows).</summary>
    public const int MaxDescriptionLength = 1000;

    /// <summary>Longest system prompt the tab saves, in characters.</summary>
    public const int MaxPromptLength = 64 * 1024;

    /// <summary>Largest request body the endpoints read, in bytes (a skill is at most <see cref="DemoSkillStore.MaxSkillFileBytes"/>).</summary>
    public const int MaxRequestBytes = 512 * 1024;

    /// <summary>Maps the endpoints under <c>/api/invocation</c>.</summary>
    public static IEndpointRouteBuilder MapInvocationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        RouteGroupBuilder group = app.MapGroup("/api/invocation");
        group.MapGet("", ListAsync);
        group.MapPut("/{section}/{name}", PutAsync);
        group.MapDelete("/{section}/{name}", DeleteAsync);
        MapEditorEndpoints(group);
        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, CancellationToken cancellationToken)
    {
        Context c = new(http.RequestServices, DemoLanguage.Of(http.Request));
        JsonArray agents = [.. c.SystemAgents.Select(c.SystemItem), .. c.Catalog.Select(c.CatalogItem)];
        foreach (AgentSpecification agent in await c.LibraryAsync(cancellationToken))
        {
            agents.Add(c.LibraryItem(agent));
        }

        JsonObject body = new()
        {
            ["skills"] = new JsonArray([.. c.Skills.Select(c.SkillItem)]),
            ["agents"] = agents,
            ["commands"] = new JsonArray([.. c.Commands.Select(c.CommandItem)]),
            ["profiles"] = new JsonArray([.. c.Profiles().Select(p => (JsonNode)p)]),
            ["tools"] = new JsonArray([.. c.ToolNames.Select(t => (JsonNode)t)])
        };
        return Results.Content(body.ToJsonString(), "application/json");
    }

    private static async Task<IResult> PutAsync(string section, string name, HttpContext http, CancellationToken cancellationToken)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        Context c = new(http.RequestServices, language);
        (JsonObject? body, bool tooLarge) = await ReadBodyAsync(http.Request, cancellationToken);
        if (tooLarge)
        {
            return TooLarge(language);
        }

        if (body is null
            || !TryFlag(body, "userInvocable", out bool? userInvocable)
            || !TryFlag(body, "modelInvocable", out bool? modelInvocable)
            || !TryFlag(body, "enabled", out bool? enabled)
            || !TryText(body, "description", out string? description)
            || !TryText(body, "profile", out string? profile)
            || !TryText(body, "systemPrompt", out string? systemPrompt)
            || !TryNames(body, "tools", out IReadOnlyList<string>? toolNames)
            || !TryNames(body, "skills", out IReadOnlyList<string>? skillNames))
        {
            return Error(StatusCodes.Status400BadRequest, "request.invalid", language.Pick(
                "A JSON object was expected: userInvocable, modelInvocable and enabled are booleans; description, profile and systemPrompt are text; tools and skills are lists of names.",
                "Se esperaba un objeto JSON: userInvocable, modelInvocable y enabled son booleanos; description, profile y systemPrompt, texto; tools y skills, listas de nombres."));
        }

        AgentChange change = new(userInvocable, modelInvocable, description, profile, systemPrompt, toolNames, skillNames);
        switch (section)
        {
            case InvocationOverrides.Skills when c.Skills.FirstOrDefault(s => s.Skill.Name == name) is { } skill:
                if (description is not null || profile is not null || systemPrompt is not null || toolNames is not null || skillNames is not null)
                {
                    return NotEditable(language);
                }

                if (skill.Origin == DemoSkillOrigin.User && c.SkillStore is { } store)
                {
                    // The user's file holds its flags: written there, and any override of the name dropped so the file is the truth.
                    DemoSkillEntry changed = await store.SetFlagsAsync(name, userInvocable, modelInvocable, cancellationToken);
                    await c.Overrides.RemoveAsync(InvocationOverrides.Skills, name, cancellationToken);
                    return Json(c.SkillItem(changed));
                }

                await c.Overrides.SetAsync(InvocationOverrides.Skills, name, Merge(c.Overrides.Get(InvocationOverrides.Skills, name),
                    userInvocable, modelInvocable, skill.Skill.UserInvocable, skill.Skill.DisableModelInvocation != true), cancellationToken);
                return Json(c.SkillItem(skill));

            case InvocationOverrides.Agents when c.SystemAgents.FirstOrDefault(a => a.Name == name) is { } system:
                if (userInvocable is not null || modelInvocable is not null)
                {
                    return Error(StatusCodes.Status400BadRequest, "invocation.flagsNotApplicable", language.Pick(
                        $"'{name}' is an agent of the system: nobody launches it with / nor as a tool, so its flags do not apply.",
                        $"«{name}» es un agente del sistema: nadie lo lanza con / ni como herramienta, así que sus indicadores no se aplican."));
                }

                return await UpdateContentAsync(c, system, change, cancellationToken) ?? Json(c.SystemItem(system));

            case InvocationOverrides.Agents when c.Catalog.FirstOrDefault(a => a.Name == name) is { } agent:
                if (await UpdateContentAsync(c, agent, change, cancellationToken) is { } refused)
                {
                    return refused;
                }

                if (userInvocable is not null || modelInvocable is not null)
                {
                    await c.Overrides.SetAsync(InvocationOverrides.Agents, name, Merge(c.Overrides.Get(InvocationOverrides.Agents, name),
                        userInvocable, modelInvocable, agent.UserInvocable, !agent.DisableModelInvocation), cancellationToken);
                }

                return Json(c.CatalogItem(agent));

            case InvocationOverrides.Agents when c.Library is { } library && await library.GetAsync(name, cancellationToken) is { } kept:
                return await UpdateLibraryAgentAsync(c, library, kept, change, cancellationToken);

            case InvocationOverrides.Commands when c.Commands.Any(e => e.Name == name):
                if (description is not null || profile is not null || systemPrompt is not null || toolNames is not null || skillNames is not null)
                {
                    return NotEditable(language);
                }

                if (enabled is not null)
                {
                    // Enabled is the default: only "off" is kept.
                    await c.Overrides.SetAsync(InvocationOverrides.Commands, name, new InvocationOverrides.Flags(enabled.Value ? null : false, null), cancellationToken);
                }

                return Json(c.CommandItem(c.Commands.First(e => e.Name == name)));

            default:
                return NotFound(language, section, name);
        }
    }

    private static async Task<IResult> DeleteAsync(string section, string name, HttpContext http, CancellationToken cancellationToken)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        Context c = new(http.RequestServices, language);
        switch (section)
        {
            case InvocationOverrides.Skills when c.Skills.FirstOrDefault(s => s.Skill.Name == name) is { } skill:
                await c.Overrides.RemoveAsync(section, name, cancellationToken);
                return Json(c.SkillItem(skill));
            case InvocationOverrides.Agents when c.SystemAgents.Any(a => a.Name == name):
                return Error(StatusCodes.Status400BadRequest, "invocation.flagsNotApplicable", language.Pick(
                    $"'{name}' is an agent of the system: it has no flags to restore (its instructions are restored on their own).",
                    $"«{name}» es un agente del sistema: no tiene indicadores que restaurar (sus instrucciones se restauran aparte)."));
            case InvocationOverrides.Agents when c.Catalog.FirstOrDefault(a => a.Name == name) is { } agent:
                await c.Overrides.RemoveAsync(section, name, cancellationToken);
                return Json(c.CatalogItem(agent));
            case InvocationOverrides.Agents when c.Library is { } library && await library.GetAsync(name, cancellationToken) is not null:
                return Error(StatusCodes.Status400BadRequest, "invocation.notRestorable", language.Pick(
                    $"'{name}' is an agent of the library: its file is the user's and has no defaults to restore.",
                    $"«{name}» es un agente de la biblioteca: su fichero es del usuario y no tiene valores por defecto que restaurar."));
            case InvocationOverrides.Commands when c.Commands.FirstOrDefault(e => e.Name == name) is { } command:
                await c.Overrides.RemoveAsync(section, name, cancellationToken);
                return Json(c.CommandItem(command));
            default:
                return NotFound(language, section, name);
        }
    }

    /// <summary>What a <c>PUT</c> asks of an agent (null: unchanged).</summary>
    private sealed record AgentChange(
        bool? UserInvocable, bool? ModelInvocable, string? Description, string? Profile, string? SystemPrompt, IReadOnlyList<string>? Tools, IReadOnlyList<string>? Skills)
    {
        public bool ChangesContent => Description is not null || Profile is not null || SystemPrompt is not null;
    }

    /// <summary>
    /// The description, profile and system prompt of a shipped agent (catalog or system) written to its override, merged
    /// with what the override said; an override equal to the shipped file is removed. Null when done (or nothing asked);
    /// the refusal otherwise.
    /// </summary>
    private static async Task<IResult?> UpdateContentAsync(Context c, AgentSpecification shipped, AgentChange change, CancellationToken cancellationToken)
    {
        UiLanguage language = c.Language;
        if (change.Tools is not null || change.Skills is not null)
        {
            return Error(StatusCodes.Status400BadRequest, "invocation.notEditable", language.Pick(
                "The tools and skills of a shipped agent are those of its file; only its description, profile and system prompt can be changed.",
                "Las herramientas y las skills de un agente de serie son las de su fichero; solo se cambian su descripción, su perfil y su prompt de sistema."));
        }

        if (!change.ChangesContent || c.AgentOverrides is not { } store)
        {
            return null;
        }

        if (change.Profile is not null && shipped.Name == AgentsDemoCatalog.PrincipalName)
        {
            return Error(StatusCodes.Status400BadRequest, "invocation.profileNotEditable", language.Pick(
                "The principal runs on the profile chosen for each flow (the profile selector of the Agents tab).",
                "El principal usa el perfil que se elige en cada flujo (el selector de perfil de la pestaña Agentes)."));
        }

        AgentSpecification current = store.Apply(shipped);
        if (Checked(c, change, current.Description, current.SystemPrompt, out string description, out string prompt) is { } invalid)
        {
            return invalid;
        }

        string? profile = current.Profile;
        if (change.Profile is { } asked)
        {
            if (asked.Length > 0 && !c.Profiles().Contains(asked, StringComparer.Ordinal))
            {
                return ProfileUnknown(language, asked);
            }

            profile = asked.Length == 0 ? null : asked;
        }

        AgentSpecification over = shipped with { Description = description, SystemPrompt = prompt, Profile = profile, Provider = profile is null ? shipped.Provider : null, Model = profile is null ? shipped.Model : null };
        if (string.Equals(description, shipped.Description, StringComparison.Ordinal)
            && string.Equals(prompt.ReplaceLineEndings("\n").Trim('\n'), shipped.SystemPrompt.ReplaceLineEndings("\n").Trim('\n'), StringComparison.Ordinal)
            && string.Equals(profile, shipped.Profile, StringComparison.Ordinal))
        {
            store.Remove(shipped.Name);
            return null;
        }

        try
        {
            await store.SaveAsync(over, cancellationToken);
        }
        catch (AgentFormatException e)
        {
            return Invalid(language, e.Message);
        }

        return null;
    }

    /// <summary>A library agent with the fields asked changed and every other kept, written to its own file.</summary>
    private static async Task<IResult> UpdateLibraryAgentAsync(Context c, IAgentLibrary library, AgentSpecification kept, AgentChange change, CancellationToken cancellationToken)
    {
        UiLanguage language = c.Language;
        if (Checked(c, change, kept.Description, kept.SystemPrompt, out string description, out string prompt) is { } invalid)
        {
            return invalid;
        }

        AgentSpecification changed = kept with
        {
            UserInvocable = change.UserInvocable ?? kept.UserInvocable,
            DisableModelInvocation = change.ModelInvocable is { } model ? !model : kept.DisableModelInvocation,
            Description = description,
            SystemPrompt = prompt,
        };

        if (change.Profile is { Length: > 0 } profile && !string.Equals(profile, kept.Profile, StringComparison.Ordinal))
        {
            if (!c.Profiles().Contains(profile, StringComparer.Ordinal))
            {
                return ProfileUnknown(language, profile);
            }

            // A profile replaces the provider and model the agent named (the two ways cannot go together).
            changed = changed with { Profile = profile, Provider = null, Model = null };
        }

        if (change.Tools is { } tools)
        {
            string[] unknown = [.. tools.Where(t => !c.ToolNames.Contains(t, StringComparer.Ordinal))];
            if (unknown.Length > 0)
            {
                return Error(StatusCodes.Status400BadRequest, "invocation.toolUnknown", language.Pick(
                    $"This demo has no tool {string.Join(", ", unknown.Select(t => $"'{t}'"))}.",
                    $"Esta demo no tiene la herramienta {string.Join(", ", unknown.Select(t => $"«{t}»"))}."));
            }

            changed = changed with { Tools = tools };
        }

        if (change.Skills is { } skills)
        {
            string[] unknown = [.. skills.Where(s => c.Skills.All(k => k.Skill.Name != s))];
            string[] closed = [.. skills.Where(s => c.Skills.FirstOrDefault(k => k.Skill.Name == s)?.Skill.DisableModelInvocation == true)];
            if (unknown.Length > 0 || closed.Length > 0)
            {
                return Error(StatusCodes.Status400BadRequest, "invocation.skillNotGrantable", language.Pick(
                    $"These skills cannot be given to an agent: {string.Join(", ", unknown.Concat(closed).Select(s => $"'{s}'"))} (unknown, or disable-model-invocation: true).",
                    $"Estas skills no se pueden dar a un agente: {string.Join(", ", unknown.Concat(closed).Select(s => $"«{s}»"))} (no existen, o tienen disable-model-invocation: true)."));
            }

            changed = changed with { Skills = skills };
        }

        // The framework's parser has the last word: what it would not read back is never written.
        if (!AgentSpecification.TryParseMarkdown(changed.ToMarkdown(), AgentOrigin.Library, kept.Name + ".md", out _, out string? problem))
        {
            return Invalid(language, problem!);
        }

        if (!changed.Equals(kept) && !await library.TryUpdateAsync(changed, cancellationToken))
        {
            return NotFound(language, InvocationOverrides.Agents, kept.Name);
        }

        return Json(c.LibraryItem(changed));
    }

    /// <summary>The description and system prompt asked (or <paramref name="description"/>/<paramref name="prompt"/> kept), checked; the refusal or null.</summary>
    private static IResult? Checked(Context c, AgentChange change, string keptDescription, string keptPrompt, out string description, out string prompt)
    {
        description = keptDescription;
        prompt = keptPrompt;
        if (change.Description is { } asked)
        {
            string trimmed = asked.Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxDescriptionLength)
            {
                return Error(StatusCodes.Status400BadRequest, "invocation.descriptionInvalid", c.Language.Pick(
                    $"The description is required and takes at most {MaxDescriptionLength} characters.",
                    $"La descripción es obligatoria y admite como mucho {MaxDescriptionLength} caracteres."));
            }

            description = trimmed;
        }

        if (change.SystemPrompt is { } text)
        {
            string normalized = text.ReplaceLineEndings("\n").Trim('\n');
            if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > MaxPromptLength)
            {
                return Error(StatusCodes.Status400BadRequest, "invocation.promptInvalid", c.Language.Pick(
                    $"The system prompt is required and takes at most {MaxPromptLength} characters.",
                    $"El prompt de sistema es obligatorio y admite como mucho {MaxPromptLength} caracteres."));
            }

            prompt = normalized;
        }

        return null;
    }

    /// <summary>
    /// The override of an item after a change: each flag asked replaces the one kept, and a flag equal to what the item's
    /// file says is not kept (so going back to it leaves nothing overridden).
    /// </summary>
    private static InvocationOverrides.Flags Merge(InvocationOverrides.Flags? kept, bool? userInvocable, bool? modelInvocable, bool defaultUser, bool defaultModel)
    {
        bool? user = userInvocable is { } u ? (u == defaultUser ? null : u) : kept?.UserInvocable;
        bool? disable = modelInvocable is { } m ? (m == defaultModel ? null : !m) : kept?.DisableModelInvocation;
        return new InvocationOverrides.Flags(user, disable);
    }

    /// <summary>The JSON object of the request, read up to <see cref="MaxRequestBytes"/>; null when it is not one, tooLarge past the limit.</summary>
    private static async Task<(JsonObject? Body, bool TooLarge)> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxRequestBytes)
        {
            return (null, true);
        }

        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxRequestBytes)
            {
                return (null, true);
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return (JsonNode.Parse(buffer.ToArray()) as JsonObject, false);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, false);
        }
    }

    private static bool TryFlag(JsonObject body, string name, out bool? value)
    {
        value = null;
        switch (body[name])
        {
            case null:
                return true;
            case JsonValue v when v.TryGetValue(out bool flag):
                value = flag;
                return true;
            default:
                return false;
        }
    }

    private static bool TryText(JsonObject body, string name, out string? value)
    {
        value = null;
        switch (body[name])
        {
            case null:
                return true;
            case JsonValue v when v.TryGetValue(out string? text):
                value = text;
                return true;
            default:
                return false;
        }
    }

    /// <summary>A list of names (trimmed, without blanks or repeats, in the order given); absent is null.</summary>
    private static bool TryNames(JsonObject body, string name, out IReadOnlyList<string>? value)
    {
        value = null;
        switch (body[name])
        {
            case null:
                return true;
            case JsonArray list when list.All(n => n is JsonValue v && v.TryGetValue(out string? _)):
                value = [.. list.Select(n => ((string)n!).Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)];
                return true;
            default:
                return false;
        }
    }

    private static IResult Json(JsonObject item, int status = StatusCodes.Status200OK) => Results.Content(item.ToJsonString(), "application/json", statusCode: status);

    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);

    private static IResult NotFound(UiLanguage language, string section, string name) =>
        Error(StatusCodes.Status404NotFound, "invocation.notFound", language.Pick(
            $"There is no '{name}' among the {section}.",
            $"No hay ningún «{name}» entre {section switch { InvocationOverrides.Skills => "las skills", InvocationOverrides.Agents => "los agentes", InvocationOverrides.Commands => "los comandos", _ => section }}."));

    private static IResult NotEditable(UiLanguage language) =>
        Error(StatusCodes.Status400BadRequest, "invocation.notEditable", language.Pick(
            "Only the flags of a skill or a command change here; the content of a user skill is edited on its own.",
            "Aquí solo cambian los indicadores de una skill o de un comando; el contenido de una skill propia se edita aparte."));

    private static IResult ProfileUnknown(UiLanguage language, string profile) =>
        Error(StatusCodes.Status400BadRequest, "invocation.profileUnknown", language.Pick(
            $"The profile '{profile}' does not exist in the configuration.",
            $"El perfil «{profile}» no existe en la configuración."));

    private static IResult Invalid(UiLanguage language, string problem) =>
        Error(StatusCodes.Status400BadRequest, "invocation.invalid", language.Pick(
            $"The agent file would not be valid: {problem}",
            $"El fichero del agente no sería válido: {problem}"));

    private static IResult TooLarge(UiLanguage language) =>
        Error(StatusCodes.Status413PayloadTooLarge, "request.tooLarge", language.Pick(
            $"The request takes more than {MaxRequestBytes} bytes.",
            $"La petición ocupa más de {MaxRequestBytes} bytes."));

    /// <summary>What one request reads: the services, the overrides and the items as their files say.</summary>
    private sealed class Context
    {
        private readonly IServiceProvider _services;
        private readonly IAgentFlowFactory _factory;

        public Context(IServiceProvider services, UiLanguage language)
        {
            _services = services;
            Language = language;
            Overrides = services.GetRequiredService<InvocationOverrides>();
            AgentOverrides = services.GetService<AgentOverrides>();
            _factory = services.GetRequiredService<IAgentFlowFactory>();
            SkillStore = services.GetService<DemoSkillStore>();
            ISkillRegistry? skills = services.GetService<ISkillRegistry>();
            Skills = SkillStore?.Entries()
                ?? [.. ((skills is OverriddenSkillRegistry overridden ? overridden.Inner : skills)?.GetAllSkills() ?? [])
                    .Select(s => new DemoSkillEntry(s, DemoSkillOrigin.Builtin, string.Empty, null))];
            DemoCatalog = _factory as AgentsDemoCatalog;
            Catalog = DemoCatalog?.CatalogAgents ?? [];
            SystemAgents = DemoCatalog?.SystemAgents ?? [];
            List<SlashEntry> commands = [.. DemoCatalog?.CoordinatorCommands(language) ?? []];
            int own = commands.Count;
            if (services.GetService<ICommandRegistry>() is { } host)
            {
                commands.AddRange(host.GetSlashEntries().Where(e => e.UserInvocable && commands.All(k => k.Name != e.Name)));
            }

            HostCommands = new HashSet<string>(commands.Skip(own).Select(e => e.Name), StringComparer.Ordinal);
            Commands = [.. commands.OrderBy(e => e.Name, StringComparer.Ordinal)];
            Library = services.GetService<IAgentLibrary>();
            ToolNames = [.. (services.GetService<KitsDemo.Tools.ToolCatalog>()?.All ?? []).Select(t => t.Name).Order(StringComparer.Ordinal)];
        }

        public UiLanguage Language { get; }

        public InvocationOverrides Overrides { get; }

        public AgentOverrides? AgentOverrides { get; }

        public DemoSkillStore? SkillStore { get; }

        public AgentsDemoCatalog? DemoCatalog { get; }

        /// <summary>The skills as their files say (the user's over the shipped ones).</summary>
        public IReadOnlyList<DemoSkillEntry> Skills { get; }

        /// <summary>The agents of the catalog as their files say.</summary>
        public IReadOnlyList<AgentSpecification> Catalog { get; }

        /// <summary>The principal and the creator as their files say.</summary>
        public IReadOnlyList<AgentSpecification> SystemAgents { get; }

        public IReadOnlyList<SlashEntry> Commands { get; }

        /// <summary>The commands of the host (not the coordinator's own).</summary>
        public IReadOnlySet<string> HostCommands { get; }

        public IAgentLibrary? Library { get; }

        /// <summary>The tools of the demo, by name.</summary>
        public IReadOnlyList<string> ToolNames { get; }

        public async Task<IReadOnlyList<AgentSpecification>> LibraryAsync(CancellationToken cancellationToken) =>
            Library is null ? [] : await Library.ListAsync(cancellationToken);

        /// <summary>The profiles of the configuration saved now; none when it cannot be read.</summary>
        public IReadOnlyList<string> Profiles()
        {
            try
            {
                IEnumerable<string> names = _services.GetService<IOptionsSnapshot<LlmEnvironment>>()?.Value.Names ?? [];
                return [.. names.Order(StringComparer.Ordinal)];
            }
            catch (Exception e) when (e is InvalidOperationException or OptionsValidationException)
            {
                return [];
            }
        }

        /// <summary>An agent with its instructions override (description, system prompt, profile), when it has one.</summary>
        public AgentSpecification Content(AgentSpecification agent) => AgentOverrides?.Apply(agent) ?? agent;

        public JsonObject SkillItem(DemoSkillEntry entry)
        {
            SkillDefinition raw = entry.Skill;
            SkillDefinition effective = Overrides.Apply(raw);
            SlashEntry slash = _factory.Describe(new SlashEntry(SlashEntryKind.Skill, raw.Name, raw.Description,
                raw.ArgumentHint is { Length: > 0 } hint ? $"/{raw.Name} {hint}" : null), Language);
            bool user = entry.Origin == DemoSkillOrigin.User;
            return new JsonObject
            {
                ["name"] = raw.Name,
                // The English texts of the demo describe the shipped examples; a user's skill is shown as its file says.
                ["description"] = user ? raw.Description : slash.Description,
                ["usage"] = user ? (raw.ArgumentHint is { Length: > 0 } h ? $"/{raw.Name} {h}" : null) : slash.Usage,
                ["origin"] = user ? "user" : "builtin",
                ["customized"] = entry.Customized,
                ["editable"] = user,
                ["userInvocable"] = effective.UserInvocable,
                ["modelInvocable"] = effective.DisableModelInvocation != true,
                ["defaults"] = new JsonObject { ["userInvocable"] = raw.UserInvocable, ["modelInvocable"] = raw.DisableModelInvocation != true },
                ["overridden"] = Overrides.Get(InvocationOverrides.Skills, raw.Name) is not null
            };
        }

        /// <summary>The skill as the list shows it, with its file (fields and body), its files, the parser's warnings and, when customized, the shipped original.</summary>
        public JsonObject SkillDetail(DemoSkillEntry entry)
        {
            JsonObject item = SkillItem(entry);
            item["file"] = SkillFile(entry.Skill);
            IReadOnlyList<string> resources;
            try
            {
                resources = entry.Skill.Resources?.List() ?? [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                resources = [];
            }

            item["resources"] = new JsonArray([.. resources.Select(r => (JsonNode)r.Replace('\\', '/'))]);
            item["warnings"] = new JsonArray([.. entry.Skill.Warnings.Select(w => (JsonNode)w)]);
            item["original"] = entry.Shipped is { } shipped ? SkillFile(shipped) : null;
            return item;

            static JsonObject SkillFile(SkillDefinition s) => new()
            {
                ["name"] = s.Name,
                ["description"] = s.Description,
                ["argumentHint"] = s.ArgumentHint,
                ["userInvocable"] = s.UserInvocable,
                ["disableModelInvocation"] = s.DisableModelInvocation,
                ["body"] = s.Instructions
            };
        }

        /// <summary>
        /// The agent as the list shows it (<paramref name="item"/>), with its instructions in effect (<paramref name="effective"/>),
        /// the shipped <paramref name="shipped"/> ones when an override changes them, and the texts added after them.
        /// </summary>
        public JsonObject AgentDetail(JsonObject item, AgentSpecification effective, AgentSpecification? shipped)
        {
            item["systemPrompt"] = effective.SystemPrompt;
            item["tools"] = new JsonArray([.. effective.Tools.Select(t => (JsonNode)t)]);
            item["skills"] = new JsonArray([.. effective.Skills.Select(s => (JsonNode)s)]);
            item["mode"] = AgentSpecification.ModeText(effective.Mode);
            item["original"] = shipped is not null && AgentOverrides?.Has(shipped.Name) == true
                ? new JsonObject { ["description"] = shipped.Description, ["systemPrompt"] = shipped.SystemPrompt, ["profile"] = shipped.Profile }
                : null;
            JsonArray added = [];
            if (DemoCatalog is { } catalog && shipped is not null)
            {
                if (shipped.Name == AgentsDemoCatalog.PrincipalName && catalog.CreationAvailable)
                {
                    added.Add(new JsonObject { ["name"] = "principal-creation", ["text"] = catalog.PrincipalCreationPrompt });
                }
                else if (shipped.Name == AgentsDemoCatalog.CreatorName)
                {
                    added.Add(new JsonObject { ["name"] = AgentPromptNames.Creator, ["text"] = CoordinatorPrompt(catalog, AgentPromptNames.Creator) });
                }
            }

            item["addedPrompts"] = added;
            return item;
        }

        /// <summary>A coordinator prompt as the flows of this language get it (the demo's folder first, then the package's).</summary>
        private string CoordinatorPrompt(AgentsDemoCatalog catalog, string name)
        {
            try
            {
                return AgentPromptProvider.Load(catalog.CoordinatorPromptsDirectory(Language)).Get(name);
            }
            catch (Exception e) when (e is AgentPromptException or IOException or UnauthorizedAccessException)
            {
                return AgentPromptProvider.Embedded.Get(name);
            }
        }

        public JsonObject SystemItem(AgentSpecification raw)
        {
            bool principal = raw.Name == AgentsDemoCatalog.PrincipalName;
            return AgentItem(Content(raw), "system", principal ? "principal" : "creator", defaults: null, overridden: false, editable: false,
                flagsApplicable: false, profileEditable: !principal);
        }

        public JsonObject CatalogItem(AgentSpecification raw) =>
            AgentItem(Overrides.Apply(Content(raw)), "catalog", null, new JsonObject { ["userInvocable"] = raw.UserInvocable, ["modelInvocable"] = !raw.DisableModelInvocation },
                Overrides.Get(InvocationOverrides.Agents, raw.Name) is not null, editable: false, flagsApplicable: true, profileEditable: true);

        public JsonObject LibraryItem(AgentSpecification agent) =>
            AgentItem(agent, "library", null, null, overridden: false, editable: true, flagsApplicable: true, profileEditable: true);

        private JsonObject AgentItem(AgentSpecification agent, string origin, string? role, JsonObject? defaults, bool overridden, bool editable, bool flagsApplicable, bool profileEditable) => new()
        {
            ["name"] = agent.Name,
            ["description"] = agent.Description,
            ["origin"] = origin,
            ["role"] = role,
            ["profile"] = agent.Profile,
            ["model"] = agent.HasExplicitModel ? $"{agent.Provider}/{agent.Model}" : null,
            ["userInvocable"] = agent.UserInvocable,
            ["modelInvocable"] = !agent.DisableModelInvocation,
            ["defaults"] = defaults,
            ["overridden"] = overridden,
            ["contentOverridden"] = origin != "library" && AgentOverrides?.Has(agent.Name) == true,
            ["editable"] = editable,
            ["flagsApplicable"] = flagsApplicable,
            ["profileEditable"] = profileEditable
        };

        public JsonObject CommandItem(SlashEntry command)
        {
            bool overridden = Overrides.Get(InvocationOverrides.Commands, command.Name) is not null;
            (string runs, string? agent) = command.Name switch
            {
                _ when HostCommands.Contains(command.Name) => ("host", (string?)null),
                AgentCommandNames.CreateAgent => ("agent", AgentsDemoCatalog.CreatorName),
                _ => ("deterministic", null),
            };
            return new JsonObject
            {
                ["name"] = command.Name,
                ["description"] = command.Description,
                ["usage"] = command.Usage,
                ["runs"] = runs,
                ["agent"] = agent,
                ["enabled"] = !Overrides.DisabledCommands().Contains(command.Name),
                ["defaults"] = new JsonObject { ["enabled"] = true },
                ["overridden"] = overridden
            };
        }
    }
}
