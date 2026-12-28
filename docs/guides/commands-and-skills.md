# Commands and skills

A user types `/name arguments` in a chat. That line can mean two different things, and the framework keeps them apart while
sharing one name space:

- A **command** runs code or a step. The model does not see it: the host (a chat endpoint, the agent coordinator) runs it
  instead of sending the line to the model.
- A **skill** is text for the model: instructions for one kind of task, in the Agent Skills format (a folder with a `SKILL.md`),
  that enter the model's context only when they are needed.

Both are listed in the same `/` space (`ISlashCatalog`), so a `/` menu shows them together, and a name belongs to one entry
only.

Commands live in the core (`AITaskAgent.Core.Commands`: contracts in `AITaskAgent.Abstractions`, implementations in
`AITaskAgent.Core`); skills live in the LLM extension (`AITaskAgent.LLM.Skills`).

---

## The `/` input

`SlashInput.TryParse(text, out var input)` reads a line as `/name arguments`:

- The name is made of lowercase letters, digits and hyphens, does not start or end with a hyphen, has no two hyphens in a
  row and is at most 64 characters long (the Agent Skills rule, applied to commands too). `SlashInput.IsValidName` checks it.
- The name must be followed by whitespace or the end of the line, so `/usr/bin` or `/Help` are plain text, not a call.
- Everything after the name is the argument text, trimmed, line breaks included. The command decides how to read it.

```csharp
SlashInput.TryParse("/deploy prod --force", out var input);   // Name "deploy", Arguments "prod --force"
SlashInput.TryParse("/usr/bin is a folder", out _);           // false: plain text
```

---

## Commands

### Writing a command

`ICommand` has a `Name`, a `Description` (one line for the `/` menu), an optional `Usage`, `UserInvocable` and
`ExecuteAsync(CommandContext, CancellationToken)`, which returns a `CommandResult`.

`UserInvocable` (a default interface member, `true`) says whether the user can call the command with `/name`. A command
that says `false` stays in the registry and keeps its name taken in the `/` space, but the catalog leaves it out of the
menu and a host refuses `/name` of it with that reason instead of "unknown" (see [The `/` catalog](#the--catalog)).
`DelegateCommand` and `StepCommand` take it as an `init` property (`new DelegateCommand(...) { UserInvocable = false }`).
`ICommandRegistry.ExecuteAsync` does not check it: the host that reads the user's input does.

`CommandContext` carries the `Input` (name and `Arguments`), the `Pipeline` context of the conversation or run the command
belongs to (null for a host that has none), the `Caller` ("user", an agent id...) and `Services` (the given ones, else the
pipeline context's `ServiceProvider`).

`CommandResult` has a `Status` (`Succeeded`, `Failed`, `NotFound`), a `Message` for the user, an optional `Value`, the
`StepResult` when the command ran a step, and the `Exception` behind a failure.

Two ready-made commands cover most cases:

<!-- snippet: context
BuildServer buildServer = null!;
BuildServer server = null!;
IStep summarizerStep = null!;

class BuildServer
{
    public Task<string> GetStatusAsync(CancellationToken cancellationToken) => Task.FromResult("");
    public Task<string> PingAsync() => Task.FromResult("");
}
-->
```csharp
// Code.
var clear = new DelegateCommand("clear", "Clears the conversation", ctx =>
{
    ((LlmPipelineContext)ctx.Pipeline!).Conversation.History.Clear();
    return CommandResult.Success("Conversation cleared.");
});

// Asynchronous code: with the cancellation token, or without it (DelegateCommand.FromAsync).
var status = new DelegateCommand("status", "Shows the build status", async (ctx, ct) =>
    CommandResult.Success(await buildServer.GetStatusAsync(ct)));
var ping = DelegateCommand.FromAsync("ping", "Checks the server", async ctx =>
    CommandResult.Success(await server.PingAsync()));

// A step: here an LLM step, but any IStep works (a group, a whole flow).
var summarize = new StepCommand("summarize", "Summarizes the given text", summarizerStep, usage: "/summarize <text>");
```

`StepCommand` runs its step on `CommandContext.Pipeline` through the running pipeline, as a router runs the route it picks:
retries, timeouts, hooks, events and `NextSteps` all apply. By default the step receives the arguments as a
`StepResult<string>`; `InputFactory` builds another input. Each run goes under its own step path
(`command/{name}/{id}`), so the pipeline never returns the cached result of a previous run, and the results it cached under
that path are removed when the command ends: a long conversation does not keep the step results of every command it ran.
The result's message is the step's value as text (a string as is, anything else as JSON). Without a pipeline context the
command fails with a message.

A command never suspends. A step that stops to wait for input (it asks the user, or returns a suspended result) makes the
command fail (`Failed`, with a message that says so and the step's result in `StepResult`), and the suspension it asked for
is withdrawn: what the run had suspended before the command (another step's question, a saved turn) is left as it was, so
the run can still be resumed as before, and nothing of the command's own suspension stays in the context. A step that asks
the user belongs in the flow, not behind a command.

A step on an LLM context talks on that context's conversation. A command that must leave the conversation alone should run
a step with a conversation of its own.

### The registry

`ICommandRegistry` (`CommandRegistry`) holds the commands by name: `Register` (an invalid name or an empty description throws
`ArgumentException`; the same name replaces the previous command), `Remove`, `GetCommand`, `GetAllCommands` and
`ExecuteAsync(CommandContext)`. `ExecuteAsync` never throws for the command's own problems: an unknown name gives
`NotFound`, an exception of the command a `Failed` result carrying it. Only the caller's cancellation propagates.

<!-- snippet: context
string userText = "";
ICommandRegistry registry = null!;
PipelineContext context = null!;
CancellationToken ct = default;
Func<string?, Task> ShowAsync = message => Task.CompletedTask;
-->
```csharp
if (SlashInput.TryParse(userText, out var input) && registry.GetCommand(input.Name) != null)
{
    var result = await registry.ExecuteAsync(new CommandContext { Input = input, Pipeline = context, Caller = "user" }, ct);
    await ShowAsync(result.Message);
    return;
}
// ...otherwise the text goes to the model.
```

Commands are run by whoever reads the user's input. They are never run inside an LLM step: a step does not know who wrote
its input, and a step that is a leaf of a flow does not orchestrate.

### Registration

<!-- snippet: context
IServiceCollection services = null!;
DelegateCommand clear = new("clear", "Clears the conversation", ctx => CommandResult.Success("done"));

class StatusCommand : ICommand
{
    public string Name => "status";
    public string Description => "Shows the build status";
    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default) => Task.FromResult(CommandResult.Success("ok"));
}
-->
```csharp
services.AddCommand(clear);                 // an instance
services.AddCommand<StatusCommand>();       // a type built by the container
services.AddCommands();                     // the registry alone (the two above call it)
```

`AddCommands` registers `ICommandRegistry` with every `ICommand` service (TryAdd: a registry the host registered itself
wins), publishes its commands in the `/` space and registers `ISlashCatalog`. Calling it more than once adds nothing.

---

## Skills

### The format

A skill is a folder with a `SKILL.md` and, optionally, more files (references, templates, scripts):

```text
skills/
  code-review/
    SKILL.md
    references/checklist.md
```

```markdown
---
name: code-review
description: Reviews C# code for bugs and risky patterns. Use it when the user asks for a review.
argument-hint: <file or folder>
---

# Code review

1. Read the code the user names.
2. Check it against references/checklist.md.
...
```

`name` and `description` are required, as in Agent Skills, and must be plain text. This framework reads two more fields,
named as in Claude Code so that its skills work as they are; they say who may call the skill, and are independent:

- `user-invocable` (`SkillDefinition.UserInvocable`, `true` by default): the skill is in the `/` menu and the user can call
  `/code-review`. `false` leaves it to the models that have it, and `/code-review` is refused with that reason (see
  [The `/` catalog](#the--catalog)).
- `disable-model-invocation` (`SkillDefinition.DisableModelInvocation`, a `bool?`, `false` by default): whether a model may
  use the skill on its own. It has three states:

| `disable-model-invocation` | What the model sees | Cost until used |
|---|---|---|
| `false`, or the field left out (default) | Its name and description in the system prompt of the steps that have it; it loads the instructions with `load_skill` | One index line |
| `null`, only from the first format's `invocation: explicit` | Nothing in a step that has it, until someone activates the skill (the user types `/code-review`). An agent of the [coordinator](agent-coordinator.md#agents-beyond-the-catalog) granted the skill (its file names it, the agent creator gives it, `SharedSkills`) gets it as with `false` | None |
| `true` | Nothing, ever: not listed, `load_skill` refuses it, no agent of the coordinator gets it and the agent creator cannot grant it. Only the user brings it in, with `/code-review` | None |

`SkillDefinition.ListedToModel` is `DisableModelInvocation == false`. The default is Claude Code's: a skill without the
field is listed to the model, which loads it on its own; a skill only the user should bring in says
`disable-model-invocation: true`.

**The first format.** `invocation: explicit|auto` is still read, as an alias with a warning: `auto` becomes
`disable-model-invocation: false`, and `explicit` sets it to `null` (not listed to the model of a step, but not `true`, so
that the agents a skill is granted to keep it); it is the only way to write that state in a file. `invocation` combines with `user-invocable`; when it comes with `disable-model-invocation`, that field wins and
the warning says that `invocation` is ignored. The warnings are in `SkillDefinition.Warnings` (empty for a skill built in code);
`DirectorySkillSource` logs them and adds them to `Problems` as `{path}: {warning}`. `SkillDefinition.Invocation`
(`SkillInvocation.Explicit` or `Auto`) remains as a computed property: `Auto` when `DisableModelInvocation` is `false`,
else `Explicit`; setting it sets `false` (auto) or `null` (explicit).

`argument-hint`, when present, is `SkillDefinition.ArgumentHint` and becomes the usage shown in the `/` menu
(`/code-review <file or folder>`). Every other field stays in `SkillDefinition.Metadata`, as JSON (`JToken`): every scalar
as text (numbers and booleans included; a plain `null` or `~` as a JSON null), lists as arrays and maps as objects.

`SkillDefinition.Parse(text)` reads a `SKILL.md` and throws `SkillFormatException` when the frontmatter is missing or
invalid, the name is not valid, the description is empty, `invocation` is neither `explicit` nor `auto`,
`user-invocable` or `disable-model-invocation` is neither `true` nor `false` (any case), `name`, `description`,
`invocation`, `argument-hint` or one of the two flags is not plain text, or a key appears twice. The frontmatter is read with
limits, so a hostile `SKILL.md` cannot exhaust the reader: at most 16 KiB (`SkillDefinition.MaxFrontmatterCharacters`), at
most 64 levels of nesting (`MaxFrontmatterDepth`), a single YAML document, no aliases and only text keys.

A skill built in code is a record with required `Name` and `Description`, validated the same way when they are set
(`SkillFormatException`):

```csharp
var tone = new SkillDefinition
{
    Name = "tone",
    Description = "House writing style",
    Instructions = "Write short sentences...",
    DisableModelInvocation = false   // listed to the model; UserInvocable is true by default
};
```

Skills are written by people. The model reads them and never writes them.

### Sources and the registry

- `DirectorySkillSource(path)` reads every subfolder of `path` that has a `SKILL.md`, or `path` itself when it has one. A
  skill that cannot be read (bad frontmatter, a `SKILL.md` larger than `SkillLoadOptions.MaxSkillFileBytes`, 256 KiB by
  default) is skipped with a warning and kept in `Problems`; a name that differs from its folder's is accepted with a warning.
  Links (symbolic links, junctions) are not followed.
- `InMemorySkillSource` holds skills built in code, or read from the text of a `SKILL.md` the host has in memory (an
  embedded resource, a database row) with its files as a dictionary.

`ISkillRegistry` (`SkillRegistry`) holds them by name (`Register`, `Remove`, `GetSkill`, `GetAllSkills`, `GetSkills`), filled
from its sources when it is built. It publishes every skill in the `/` space, whatever its `disable-model-invocation`,
each entry with the skill's `UserInvocable`.

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
services.AddSkillsFromDirectory(Path.Combine(AppContext.BaseDirectory, "skills"));
services.AddSkill(new SkillDefinition { Name = "tone", Description = "House writing style", Instructions = "Write short sentences..." });
services.AddSkills();   // the registry alone (the two above call it)
```

### The files of a skill

`SkillDefinition.Resources` (`ISkillResources`) lists and reads the skill's files by path relative to its folder. On disk
(`DirectorySkillResources`) every read stays inside the folder: rooted paths, `..` that climbs out, drive-relative paths and
links along the way are refused, and so are hidden files and folders (a name that starts with a dot, or marked hidden or
system) and files larger than `SkillLoadOptions.MaxResourceBytes` (256 KiB by default). The error is a
`SkillResourceException` whose message is written for the model.

The list leaves out what a read would refuse (hidden entries, links) and is bounded: at most
`SkillLoadOptions.MaxListedDepth` levels (6), at most `MaxScannedEntries` entries looked at (2000), at most
`MaxListedResources` files listed (200), and the folders of
`SkippedFolders` (`node_modules`, `bin`, `obj`, `__pycache__`, `venv`, `dist`, `target`) are not entered.

### Skills in an LLM step

Skills go in the agent, like tools: `LlmAgent.Skills` (in an agent file, `skills:`; see
[Agent coordinator](agent-coordinator.md#agent-files-and-catalogs)). A step offers the common skills, the agent's and its
own (`BaseLlmStep.Skills`, settable per step), one per name: `BaseLlmStep.EffectiveSkills`. For a step with skills:

- The **auto** skills (`disable-model-invocation: false`) are listed, sorted by name, in a `## SKILLS` section of the system prompt, with their descriptions cut
  at 300 characters. The section has a size limit, `BaseLlmStep.SkillIndexMaxCharacters` (4000 by default): the skills that do
  not fit are counted, not listed, and the whole section, its header and that count included, stays within the limit. 0
  leaves the index out.
- The step adds one tool, `load_skill(name, file?)`, which returns a skill's instructions and the list of its files, or one of
  those files. There is a single tool for every skill, not one tool per skill. The tool is added only when the step has auto
  skills (or an active skill has files) and has no tool of that name already. Its errors (unknown skill, a file outside the
  skill) come back as the call's text. A skill of the step with `disable-model-invocation: true` is refused by name with
  `Error: the skill '{name}' cannot be loaded by a model (disable-model-invocation: true); only the user can call it, with
  /{name}.` With `ToolResultRetention.Summarize`, a loaded skill is summarized as
  `[skill loaded] name (N chars; load it again if you need it)` (`name / file` for one of its files).
- The other skills (`invocation: explicit` or `true`) cost nothing: no index line, no tool, until they are activated.

### Activating a skill for a turn

When the user types `/code-review src/Billing`, the host (or the agent coordinator) activates the skill on the context for
the step that answers the user, and sends the arguments as the user message. A skill called with no arguments still needs a
user message: the coordinator sends a line that names the call, and a host can do the same:

<!-- snippet: context
ISlashCatalog catalog = null!;
string userText = "";
PipelineContext context = null!;
ISkillRegistry skillRegistry = null!;
-->
```csharp
if (catalog.TryResolve(userText, out var input, out var entry) && entry.Kind == SlashEntryKind.Skill)
{
    context.ActivateSkills(skillRegistry, [input!.Name], stepName: "Assistant");
    userText = input.Arguments.Length > 0
        ? input.Arguments                                  // what the model is asked to do with the skill
        : $"[The user called the skill /{input.Name}]";    // /code-review alone
}
```

The activated skills enter, in full, the system prompt of the next turn of the step named by `stepName`
(`## ACTIVE SKILL: name`), whether the step has them or not and whatever their `disable-model-invocation`. The step is always named: a
context runs many steps (a router, a summarizer, the branches of a parallel step share its metadata), and an activation
that any of them could take would go to whichever started first. Only that turn takes them: retries and fallbacks of the
turn keep them, a suspended turn saves them and gets them back when it resumes (also from storage), and the next turn no
longer has them.

`ActivateSkill`, `ActivateSkills(skills)` and `ActivateSkills(registry, names)` (which throws `ArgumentException`, activating
nothing, when a name is unknown) add activations, each for a step name; `GetPendingSkillActivations` and
`ClearSkillActivations` inspect and drop the pending ones. Pending activations are kept in `PipelineContext.Metadata` as
JSON, so a persisted context keeps them.

An LLM step takes its activations by itself. Any other step (a step of its own that builds a prompt, a script) takes those
addressed to it with `context.TakeSkillActivations(stepName)`, which returns the skills and removes them; give it the skills
the step knows (`known`) to get the same objects back instead of the ones rebuilt from the stored JSON.

### Skills in configuration

Skills are not configuration of a profile: an entry of `Profiles` that declares `Skills` gets a warning and they are
ignored. Name them in the agent (`skills:` of an agent file) or give them to the step.

A configuration written with the former key `Roles` (read until 1.0, see
[Profiles (formerly Roles)](configuration.md#profiles-formerly-roles)) still honours an entry's `Skills`: they go to the
agent of that entry, looked up in the `ISkillRegistry`:

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Roles": {
        "reviewer": {
          "Provider": "openai",
          "Model": "gpt-4.1",
          "Skills": [ "code-review", "tone" ]
        }
      }
    }
  }
}
```

The names are resolved when the environment is bound, once: the agent keeps the skills it found then, and a skill
registered, replaced or removed in the registry afterwards does not change it until the environment is bound again. A name
that is not registered (or a host without `AddSkills`) is a warning, logged at that moment: the agent works without that
skill. The environment validator (`ILlmEnvironmentValidator`) does not check skill names.

---

## The `/` catalog

`ISlashCatalog` (`SlashCatalog`) joins the entries of every `ISlashEntryProvider`: the command registry, the skill
registry and any other provider (the agent coordinator adds its agents). Each `SlashEntry` has a `Kind` (`Command`, `Skill`
or `Agent`: an agent a host launches with `/name task`), a `Name`, a `Description` and a `Usage`: what a `/` menu needs.
It also has `UserInvocable` (`true` by default: the command's `UserInvocable`, the `user-invocable` of a skill or agent
file) and `Group`, a free label a host may group the entries of a kind by in its menu (the agent coordinator sets
`catalog`, `conversation` or `library` on its agents; `null` when there is none).

- `GetEntries()` lists every reachable entry the user can call, sorted by name. A `/help` built on it (the coordinator's
  is) lists only those.
- `Find(name)` and `TryResolve(text, out input, out entry)` look up an entry the user can call; `TryResolve` still returns
  the parsed input when the name is unknown, so the host can say "unknown command".
- `FindNotUserInvocable(name)` returns the entry that holds the name when the user cannot call it, so the host refuses
  `/name` with that reason instead of "unknown" (the coordinator answers `command.notUserInvocable`, see
  [What the user types](agent-coordinator.md#what-the-user-types-commands-skills-and-agents)). It is a default interface
  member of `ISlashCatalog` that returns `null`, so an existing implementation keeps compiling.
- `SlashCatalog.Suggest(name)` gives the entry an unknown name most likely meant (the longest reachable name it contains or
  that contains it, else the nearest by edit distance within a third of its length, at least 2), or null: a "did you mean" hint. The
  rule is `NameSuggestion.Closest`, the same `load_skill` uses for a wrong skill name. Only entries the user can call are
  suggested.
- When two entries share a name, a command wins over a skill and a skill over an agent; the hidden one cannot be called
  with `/` (a skill still works as a skill of an agent). `SlashCatalog.GetShadowedEntries()` lists the hidden entries, for a
  warning at startup. The kind decides first and `UserInvocable` is applied after: a winner the user cannot call does not
  hand its name to a lower entry, so a host that hides a command does not turn `/name` into the skill of that name.

The catalog reads the providers on every call, so what is registered later shows up at once. `AddCommands` and `AddSkills`
register it; `AddSlashEntryProvider` publishes any other provider.

---

## See also

- [Tools](tools.md): `load_skill` is an ordinary tool in the tool loop.
- [LLM steps](llm-steps.md): system prompt, tools, profiles and agents.
- [Conversation](conversation.md): what the conversation keeps of a turn's tool calls.
- [Agent coordinator](agent-coordinator.md): the coordinator of agents.
