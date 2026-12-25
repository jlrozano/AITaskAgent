using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;

namespace AITaskAgent.Agents;

/// <content>
/// What the user types with <c>/</c> and the agents beyond the catalog: the coordinator reads every message the user
/// writes (the step's input and <see cref="PostUserMessage"/>) and routes a <c>/name</c> before the principal sees it.
/// A command runs aside and answers the user directly; a skill enters the principal's next turn with the rest of the
/// text as the message; an agent (of the catalog, of the conversation or of the library) is launched with the rest of
/// the text as its task; an unknown name is answered with a warning and the nearest name, if any. A name that is
/// several things is, in this order, a command, a skill, an agent. What reaches the coordinator from its agents
/// (results, questions, messages) is never read this way.
/// </content>
/// <remarks>
/// <para>
/// <b>Commands.</b> Each runs in a task of its own, tracked as the workers are (the flow does not end, rest or close
/// while one runs), on a branch of the coordinator's context with a conversation of its own, so it never writes in
/// the principal's. Those of the host come from its <see cref="ICommandRegistry"/>; the coordinator answers
/// <see cref="AgentCommandNames"/> by itself. <c>/create-agent</c> hands its work to a process of the agent creator,
/// marked with the command (<see cref="AgentProcess.CommandId"/>): it answers the user when it ends, not the principal.
/// <c>/name task</c> of an agent launches it at once, without the principal, as a process marked with the command
/// (<see cref="AgentProcess.LaunchCommandId"/>) that is otherwise one of the principal's: its end wakes the principal,
/// which is told in a note who launched it and deals with its result as with the agents it launches. The command ends
/// as soon as the process is started (or queued for a slot).
/// </para>
/// <para>
/// <b>Created agents.</b> Their specifications live in the conversation's registry or in the library; the session
/// builds a step from a specification when it is launched (or restored), after checking it against the creation
/// options, and keeps the definition for the rest of the flow. It keeps copies of the conversation's agents and of
/// what it last read of the library, under its lock, for the snapshot and the saved state; the registry and the library
/// themselves are host code and are called outside it.
/// </para>
/// </remarks>
public sealed partial class AgentSession
{
    private SlashCatalog _slash = null!;
    private ICommandRegistry? _hostCommands;
    private ISkillRegistry? _skillRegistry;
    private AgentFactory? _factory;
    private IConversationAgentRegistry? _conversationAgents;
    private IAgentLibrary? _library;
    private string _conversationKey = string.Empty;

    // All under _gate. The commands running aside; the counter of their ids; skills called by the user, for the next
    // activation of the principal; notes for the principal that do not wake it; definitions built from specifications,
    // by the text of the specification; the session's copies of the conversation's agents and of the library; what the
    // last command answered (the result of a flow made only of commands).
    private readonly Dictionary<string, CommandRun> _commands = new(StringComparer.Ordinal);
    private int _commandCounter;
    private readonly List<string> _pendingSkills = [];
    private readonly List<string> _principalNotes = [];
    private readonly Dictionary<string, AgentCatalogEntry> _dynamic = new(StringComparer.Ordinal);
    private List<AgentSpecification> _conversationView = [];
    private List<CreatedAgentInfo> _libraryView = [];
    private string? _lastCommandMessage;

    /// <summary>What a <c>/name</c> of the user runs: a command of the host, one the coordinator answers, or an agent.</summary>
    private enum CommandKind
    {
        Host,
        BuiltIn,

        /// <summary>An agent to launch, or nothing: the name is looked up aside (the library is the host's), and an unknown one is answered as such.</summary>
        Agent,

        /// <summary>A command, a skill or an agent the user may not call (<see cref="SlashEntry.UserInvocable"/> false): refused.</summary>
        NotUserInvocable
    }

    /// <summary>A command of the user running aside.</summary>
    private sealed record CommandRun(string Id, SlashInput Input, CommandKind Kind, DateTimeOffset StartedAt)
    {
        /// <summary>For <see cref="CommandKind.NotUserInvocable"/>: what the name is (<c>command</c>, <c>skill</c> or <c>agent</c>).</summary>
        public string? RefusedKind { get; init; }
    }

    /// <summary>How a command ended, for its <see cref="CommandCompletedEvent"/>: the result and its code, args and data, and the process it started.</summary>
    private sealed record CommandOutcome(CommandResult Result, string Code, IReadOnlyDictionary<string, string> Args, object? Data = null, string? ProcessId = null)
    {
        public static CommandOutcome Ok(string message, string code, IReadOnlyDictionary<string, string>? args = null, object? data = null, string? processId = null) =>
            new(CommandResult.Success(message, data), code, args ?? NoArgs, data, processId);

        public static CommandOutcome Fail(string message, string code, IReadOnlyDictionary<string, string>? args = null) =>
            new(CommandResult.Failure(message), code, args ?? NoArgs);
    }

    private static readonly IReadOnlyDictionary<string, string> NoArgs = new Dictionary<string, string>();

    private static Dictionary<string, string> Args(params (string Key, string Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);

    // Cancels the commands of the user that run aside (not the processes they launched) when the step's time is up: a
    // command that does not end by itself would keep the drain from ever completing. Linked to the session's token.
    private CancellationTokenSource _commandCancellation = null!;

    /// <summary>What a message of the user turned out to be.</summary>
    private abstract record Routed;

    private sealed record PlainInput(string Text) : Routed;

    private sealed record SkillInput(string Skill, string Text) : Routed;

    private sealed record CommandInput(SlashInput Input, bool BuiltIn) : Routed;

    /// <summary>A <c>/name</c> that is neither a command nor a skill: an agent to launch, or nothing (decided aside).</summary>
    private sealed record AgentOrUnknownInput(SlashInput Input) : Routed;

    /// <summary>A <c>/name</c> of something the user may not call: refused with that reason.</summary>
    private sealed record NotUserInvocableInput(SlashInput Input, SlashEntryKind Kind) : Routed;

    /// <summary>An agent the user named with <c>/name</c>: its definition, or why it cannot be launched.</summary>
    private sealed record UserAgent(AgentCatalogEntry? Definition, string? Problem, bool NotUserInvocable = false);

    /// <summary>
    /// The <c>/</c> space of this flow, for a <c>/</c> menu: commands of the host and of the coordinator, skills, and the
    /// agents the user can launch with <c>/name task</c> (<see cref="SlashEntryKind.Agent"/>: those of the catalog but the
    /// agent creator, and those of the conversation and of the library that can be launched now, each with its origin in
    /// <see cref="SlashEntry.Group"/>), sorted by name; only what the user may call (<see cref="SlashEntry.UserInvocable"/>).
    /// </summary>
    public IReadOnlyList<SlashEntry> GetSlashEntries() => _slash.GetEntries();

    /// <summary>The agents of this flow in its <c>/</c> space, read from the session's copies on every call.</summary>
    private sealed class SessionAgentEntries(AgentSession session) : ISlashEntryProvider
    {
        public IReadOnlyList<SlashEntry> GetSlashEntries() => session.AgentEntries();
    }

    /// <summary>
    /// The agents the user can launch with <c>/name task</c>: those of the catalog but the creator, then those of the
    /// conversation and of the library that can be launched now (the first of a name wins, as a launch by name finds it).
    /// </summary>
    private List<SlashEntry> AgentEntries()
    {
        lock (_gate)
        {
            Dictionary<string, SlashEntry> byName = new(StringComparer.Ordinal);
            foreach (SlashEntry entry in _coordinator.CatalogAgentEntries)
            {
                byName.TryAdd(entry.Name, entry);
            }

            if (_factory != null)
            {
                IEnumerable<(string Name, string Description, bool UserInvocable, AgentOrigin Origin)> created =
                    _conversationView.Where(a => UnavailableLocked(a) == null).Select(a => (a.Name, a.Description, a.UserInvocable, AgentOrigin.Conversation))
                        .Concat(_libraryView.Where(a => a.Available).Select(a => (a.Name, a.Description, a.UserInvocable, AgentOrigin.Library)));
                foreach ((string name, string description, bool userInvocable, AgentOrigin origin) in created)
                {
                    if (AgentCoordinatorStep.AgentEntry(name, description, userInvocable, origin) is { } entry)
                    {
                        byName.TryAdd(entry.Name, entry);
                    }
                }
            }

            return [.. byName.Values.OrderBy(e => e.Name, StringComparer.Ordinal)];
        }
    }

    /// <summary>Called by the constructor: the registries of the run's services and, with creation on, its rules and stores.</summary>
    private void InitializeCommands(LlmPipelineContext context)
    {
        IServiceProvider services = context.ServiceProvider;
        _hostCommands = services.GetService<ICommandRegistry>();
        _skillRegistry = services.GetService<ISkillRegistry>();
        _slash = _coordinator.SlashSpace(services, new SessionAgentEntries(this));
        _conversationKey = AgentConversation.GetKey(context);
        _commandCancellation = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
        if (_coordinator.Options.Creation is { } creation)
        {
            _factory = new AgentFactory(creation, services, _logger, _coordinator.ReservedAgentNames, _coordinator.SharedTools, _coordinator.SharedSkills);
            _conversationAgents = creation.ConversationAgents ?? services.GetService<IConversationAgentRegistry>() ?? _coordinator.OwnConversationAgents;
            _library = _coordinator.Library
                ?? (string.IsNullOrWhiteSpace(creation.LibraryDirectory) ? null : new FileAgentLibrary(creation.LibraryDirectory, _logger))
                ?? services.GetService<IAgentLibrary>();
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // ROUTING WHAT THE USER WRITES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Reads a message of the user (outside the lock: the registries are the host's).</summary>
    private Routed Route(string text)
    {
        if (!SlashInput.TryParse(text, out SlashInput? input))
        {
            return new PlainInput(text);
        }

        if (_slash.FindNotUserInvocable(input.Name) is { } hidden)
        {
            return new NotUserInvocableInput(input, hidden.Kind);
        }

        switch (_slash.Find(input.Name))
        {
            case { Kind: SlashEntryKind.Command }:
                return new CommandInput(input, BuiltIn: _hostCommands?.GetCommand(input.Name) == null);
            case { Kind: SlashEntryKind.Skill } when _skillRegistry?.GetSkill(input.Name) is { } skill:
                return new SkillInput(skill.Name, input.Arguments.Length > 0 ? input.Arguments : _coordinator.Prompts.Render(AgentPromptNames.SkillCalled, new AgentPromptModels.SkillCalled(skill.Name)));
            default:
                // An agent, or nothing: the session's copy of the library may be behind the library, so it is looked up aside.
                return new AgentOrUnknownInput(input);
        }
    }

    /// <summary>Under the lock: what a routed message does to the state.</summary>
    private void ApplyLocked(Routed routed)
    {
        switch (routed)
        {
            case PlainInput plain:
                AcceptUserMessageLocked(plain.Text);
                break;
            case SkillInput skill:
                _pendingSkills.Add(skill.Skill);
                AcceptUserMessageLocked(skill.Text);
                break;
            case CommandInput command:
                StartCommandLocked(command.Input, command.BuiltIn ? CommandKind.BuiltIn : CommandKind.Host);
                break;
            case AgentOrUnknownInput agent:
                // Tracked as a command from now on, so that the flow neither ends nor rests before the name is decided.
                StartCommandLocked(agent.Input, CommandKind.Agent);
                break;
            case NotUserInvocableInput refused:
                StartCommandLocked(refused.Input, CommandKind.NotUserInvocable, KindText(refused.Kind));
                break;
        }
    }

    private static string KindText(SlashEntryKind kind) => kind switch
    {
        SlashEntryKind.Skill => "skill",
        SlashEntryKind.Agent => "agent",
        _ => "command"
    };

    /// <summary>Under the lock: a command of the user starts aside.</summary>
    private void StartCommandLocked(SlashInput input, CommandKind kind, string? refusedKind = null)
    {
        CommandRun run = new($"c-{++_commandCounter}", input, kind, DateTimeOffset.UtcNow) { RefusedKind = refusedKind };
        _commands[run.Id] = run;
        TrackLocked(Task.Run(() => RunCommandAsync(run)));
    }

    private static string UnknownText(string name, IReadOnlyList<SlashEntry> entries, string? suggestion) =>
        $"/{name} is not a command, a skill or an agent."
        + (suggestion != null ? $" Did you mean /{suggestion}?" : string.Empty)
        + (entries.Count == 0 ? " There are none." : " Available: " + string.Join(", ", entries.Select(e => "/" + e.Name)) + ".");

    /// <summary>
    /// A <c>/name</c> that names nothing: a <see cref="SlashInputUnknownEvent"/> with what the user can call and the
    /// nearest name (<see cref="SlashCatalog.Suggest"/>), its text kept as the answer of a flow made only of commands.
    /// </summary>
    private async Task AnswerUnknownAsync(CommandRun run)
    {
        // The library may have changed since the session read it: the list and the hint say what there is now.
        await RefreshLibraryAsync(warn: false);
        string name = run.Input.Name;
        IReadOnlyList<SlashEntry> entries = GetSlashEntries();
        string? suggestion = _slash.Suggest(name)?.Name is { } nearest && nearest != name ? nearest : null;
        string message = UnknownText(name, entries, suggestion);
        lock (_gate)
        {
            _commands.Remove(run.Id);
            _lastCommandMessage = message;
        }

        Signal();
        await SendEventAsync(new SlashInputUnknownEvent
        {
            Name = name,
            Entries = entries,
            Code = AgentCommandCodes.Unknown,
            Args = suggestion == null ? Args(("name", name)) : Args(("name", name), ("suggestion", suggestion)),
            Message = message
        });
    }

    /// <summary>The result of a flow whose principal never ran (it was only commands): what the last one answered.</summary>
    private IStepResult CommandOnlyResult()
    {
        lock (_gate)
        {
            return new StepResult<string>(_coordinator, _lastCommandMessage ?? string.Empty);
        }
    }

    /// <summary>
    /// Before an activation of the principal: the skills the user called for it enter that turn's system prompt (only
    /// the principal's step takes them: the workers share the context's metadata).
    /// </summary>
    private async Task ActivateSkillsAsync(IReadOnlyList<string> names, int activation)
    {
        if (names.Count == 0)
        {
            return;
        }

        List<SkillDefinition> skills = [];
        foreach (string name in names.Distinct(StringComparer.Ordinal))
        {
            if (_skillRegistry?.GetSkill(name) is { } skill)
            {
                skills.Add(skill);
            }
            else
            {
                _logger.LogWarning("Coordinator {Step}: the skill '{Skill}' the user called is no longer registered; the principal goes on without it (flow {FlowId}).",
                    CoordinatorName, name, FlowId);
            }
        }

        if (skills.Count == 0)
        {
            return;
        }

        _context.ActivateSkills(skills, _coordinator.Principal.Name);
        _logger.LogInformation("Coordinator {Step}: the user activated {Skills} for the principal (flow {FlowId}).",
            CoordinatorName, string.Join(", ", skills.Select(s => s.Name)), FlowId);
        await SendEventAsync(new SkillActivatedEvent { Skills = [.. skills.Select(s => s.Name)] }, PrincipalPath(activation));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // COMMANDS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// A command, aside: its events, its result for the user. Never throws. A command that hands its work to a process
    /// (<c>/create-agent</c>) ends here without a result: the process sends it when it ends. A <c>/name</c> of an agent
    /// ends once its process is started; one that names nothing is answered as unknown, with no command events.
    /// </summary>
    private async Task RunCommandAsync(CommandRun run)
    {
        UserAgent? agent = null;
        if (run.Kind == CommandKind.Agent)
        {
            try
            {
                agent = await FindUserAgentAsync(run.Input.Name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Coordinator {Step}: the agent '{Agent}' the user named could not be looked up (flow {FlowId}).", CoordinatorName, run.Input.Name, FlowId);
            }

            if (agent == null)
            {
                await AnswerUnknownAsync(run);
                return;
            }

            if (agent.NotUserInvocable || agent.Definition is { UserInvocable: false })
            {
                run = run with { Kind = CommandKind.NotUserInvocable, RefusedKind = "agent" };
            }
        }

        await SendEventAsync(new CommandStartedEvent { CommandId = run.Id, Command = run.Input.Name, Arguments = run.Input.Arguments });

        CommandOutcome? outcome;
        try
        {
            outcome = run.Kind switch
            {
                CommandKind.BuiltIn => await RunBuiltInAsync(run),
                CommandKind.Agent => await LaunchForUserAsync(run, agent!),
                CommandKind.NotUserInvocable => NotUserInvocable(run),
                _ => await RunHostCommandAsync(run)
            };
        }
        catch (OperationCanceledException)
        {
            string reason = CancelledCommandReason();
            outcome = CommandOutcome.Fail($"Command '/{run.Input.Name}' was cancelled: {reason}.", AgentCommandCodes.Cancelled, Args(("reason", reason)));
        }
        catch (Exception ex)
        {
            outcome = new CommandOutcome(CommandResult.Failure($"Command '/{run.Input.Name}' failed: {ex.Message}", ex), AgentCommandCodes.Failed, NoArgs);
        }

        lock (_gate)
        {
            _commands.Remove(run.Id);
            if (outcome != null)
            {
                _lastCommandMessage = outcome.Result.Message;
            }
        }

        Signal();
        if (outcome != null)
        {
            await SendEventAsync(new CommandCompletedEvent
            {
                CommandId = run.Id,
                Command = run.Input.Name,
                Status = outcome.Result.Succeeded ? CommandStatus.Succeeded : CommandStatus.Failed,
                Code = outcome.Code,
                Args = outcome.Args,
                Data = outcome.Data,
                Message = outcome.Result.Message,
                ProcessId = outcome.ProcessId
            });
        }
    }

    /// <summary>The refusal of a <c>/name</c> the user may not call (<see cref="AgentCommandCodes.NotUserInvocable"/>).</summary>
    private static CommandOutcome NotUserInvocable(CommandRun run)
    {
        string name = run.Input.Name;
        string kind = run.RefusedKind ?? "command";
        string what = kind switch
        {
            "skill" => "skill",
            "agent" => "agent",
            _ => "command"
        };
        return CommandOutcome.Fail($"/{name} is a {what} you cannot call: it is not available from the / menu. Nothing ran.",
            AgentCommandCodes.NotUserInvocable, Args(("name", name), ("kind", kind)));
    }

    /// <summary>Why a command was cancelled: the step's time ran out, or the coordinator ended.</summary>
    private string CancelledCommandReason()
    {
        lock (_gate)
        {
            return _draining && !_closed ? "the time limit of the step expired" : "the coordinator ended";
        }
    }

    /// <summary>A command of the host, on a branch of the coordinator's context with a conversation of its own.</summary>
    private async Task<CommandOutcome> RunHostCommandAsync(CommandRun run)
    {
        LlmPipelineContext context = _workerTemplate.CloneForBranch() with { Conversation = NewConversation() };
        context.BranchName = $"{CoordinatorName}/{run.Id}";
        context.AddPathPart($"{CoordinatorName}/{_runId}/{run.Id}");
        CommandResult result = await _hostCommands!.ExecuteAsync(
            new CommandContext { Input = run.Input, Pipeline = context, Caller = "user" }, _commandCancellation.Token);
        return new CommandOutcome(result, result.Succeeded ? AgentCommandCodes.Succeeded : AgentCommandCodes.Failed, NoArgs, result.Value);
    }

    /// <summary>The commands the coordinator answers by itself; null when the work went to a process.</summary>
    private async Task<CommandOutcome?> RunBuiltInAsync(CommandRun run)
    {
        string arguments = run.Input.Arguments.Trim();
        switch (run.Input.Name)
        {
            case AgentCommandNames.Help:
                IReadOnlyList<SlashEntry> entries = GetSlashEntries();
                return CommandOutcome.Ok(HelpText(entries), AgentCommandCodes.Help, data: entries);
            case AgentCommandNames.Agents when _factory != null:
                RefreshConversationView();
                await RefreshLibraryAsync(warn: false);
                AgentListing listing = Listing();
                return CommandOutcome.Ok(AgentsText(listing), AgentCommandCodes.AgentsList, data: listing);
            case AgentCommandNames.CreateAgent when _factory != null:
                return await StartCreatorAsync(run);
            case AgentCommandNames.DeleteAgent when _factory != null:
                return await DeleteFromLibraryAsync(arguments);
            case AgentCommandNames.SaveAgent when _factory != null:
                return await SaveToLibraryAsync(run, arguments);
            case AgentCommandNames.Cancel:
                return await CancelByUserAsync(arguments);
            default:
                return new CommandOutcome(CommandResult.NotFound(run.Input.Name), AgentCommandCodes.Unknown, Args(("name", run.Input.Name)));
        }
    }

    /// <summary><c>/cancel p-N</c>: the user stops a process, whoever launched it.</summary>
    private async Task<CommandOutcome> CancelByUserAsync(string processId)
    {
        string usage = $"/{AgentCommandNames.Cancel} <process id>";
        if (processId.Length == 0 || processId.Contains(' ', StringComparison.Ordinal))
        {
            return CommandOutcome.Fail($"Name the process to cancel: {usage}.", AgentCommandCodes.Usage, Args(("usage", usage)));
        }

        // A process of an earlier flow of the conversation is not running here: it had ended, for this flow.
        if (await EarlierProcessAsync(processId) is { } earlier)
        {
            string earlierStatus = StatusText(earlier.State);
            return CommandOutcome.Fail($"Process {processId} belongs to an earlier flow of this conversation ({earlierStatus}); there is nothing to cancel.",
                AgentCommandCodes.ProcessFinished, Args(("processId", processId), ("status", earlierStatus)));
        }

        (CancelOutcome outcome, string? status) = CancelProcessCore(processId, byPrincipal: false, out AgentProcess? ended);
        if (ended != null)
        {
            lock (_gate)
            {
                TrackLocked(Task.Run(() => SendCompletedEventAsync(ended)));
            }
        }

        return outcome switch
        {
            CancelOutcome.Cancelled or CancelOutcome.Cancelling => CommandOutcome.Ok($"Process {processId} cancelled.", AgentCommandCodes.ProcessCancelled, Args(("processId", processId))),
            CancelOutcome.Finished => CommandOutcome.Fail($"Process {processId} had already finished ({status}).", AgentCommandCodes.ProcessFinished, Args(("processId", processId), ("status", status!))),
            CancelOutcome.Closing => CommandOutcome.Fail("The coordinator is closing; nothing can be cancelled now.", AgentCommandCodes.Closing),
            _ => CommandOutcome.Fail($"There is no process '{processId}'.", AgentCommandCodes.ProcessNotFound, Args(("processId", processId)))
        };
    }

    private static string HelpText(IReadOnlyList<SlashEntry> entries)
    {
        if (entries.Count == 0)
        {
            return "There are no commands, skills or agents.";
        }

        StringBuilder sb = new("Commands, skills and agents:");
        foreach (SlashEntry e in entries)
        {
            sb.AppendLine().Append("- ").Append(e.Usage ?? "/" + e.Name).Append(" — ").Append(e.Description)
              .Append(e.Kind switch
              {
                  SlashEntryKind.Skill => " (skill)",
                  SlashEntryKind.Agent => $" (agent: /{e.Name} <task> launches it with that task)",
                  _ => string.Empty
              });
        }

        return sb.ToString();
    }

    /// <summary>
    /// <c>/name task</c> of an agent: launches it with the task as a process of the principal's, marked with the command
    /// (<see cref="AgentProcess.LaunchCommandId"/>), and leaves the principal a note saying so. It does not wait for a
    /// slot: past <see cref="AgentCoordinatorOptions.MaxConcurrentAgents"/> it is queued, as a command of the user is, and
    /// it does not count toward the principal's <see cref="AgentCoordinatorOptions.MaxTotalAgents"/>.
    /// </summary>
    private async Task<CommandOutcome> LaunchForUserAsync(CommandRun run, UserAgent agent)
    {
        string name = run.Input.Name;
        if (agent.Definition is not { } definition)
        {
            return CommandOutcome.Fail($"The agent '{name}' cannot be launched: {agent.Problem}.", AgentCommandCodes.AgentUnavailable,
                Args(("name", name), ("reason", agent.Problem ?? string.Empty)));
        }

        string task = run.Input.Arguments.Trim();
        if (task.Length == 0)
        {
            string usage = $"/{name} <task>";
            return CommandOutcome.Fail($"Say what the agent '{name}' should do: {usage}.", AgentCommandCodes.Usage, Args(("usage", usage), ("name", name)));
        }

        lock (_gate)
        {
            if (UserLaunchRefusalLocked() is { } refused)
            {
                return refused;
            }
        }

        string? reserved = await ReserveProcessIdAsync();
        AgentProcess process;
        lock (_gate)
        {
            // Again: the state may have changed while the id was reserved.
            if (UserLaunchRefusalLocked() is { } refused)
            {
                return refused;
            }

            string processId = TakeProcessIdLocked(reserved);
            process = new AgentProcess(processId, definition, task, NewConversation(), _cancellation.Token) { LaunchCommandId = run.Id, TraceParent = AgentTelemetry.LaunchContext(_traceContext) };
            _processes[processId] = process;
            _order.Add(process);
            StartOrQueueLocked(process, new Activation(task, null, null, false));
            SaveRecordLocked(process);
            _principalNotes.Add(_coordinator.Prompts.Render(AgentPromptNames.NoteAgentLaunchedByUser,
                new AgentPromptModels.UserLaunchNote(definition.Name, processId, task)));
        }

        bool queued;
        lock (_gate)
        {
            queued = process.State == AgentProcessState.Queued;
        }

        _logger.LogInformation("Coordinator {Step}: the user launched agent '{Agent}' as process {ProcessId} with /{Command} (flow {FlowId}).",
            CoordinatorName, definition.Name, process.ProcessId, name, FlowId);
        string status = queued ? "queued" : "running";
        return CommandOutcome.Ok(
            queued ? $"Agent '{name}' launched as process {process.ProcessId}; it waits for a free slot." : $"Agent '{name}' launched as process {process.ProcessId}.",
            AgentCommandCodes.AgentLaunched, Args(("name", name), ("processId", process.ProcessId), ("status", status)), processId: process.ProcessId);
    }

    /// <summary>Under the lock: why the user cannot launch an agent now, or null.</summary>
    private CommandOutcome? UserLaunchRefusalLocked()
    {
        if (_closed)
        {
            return CommandOutcome.Fail("The coordinator is closing; no agent can be launched now.", AgentCommandCodes.Closing);
        }

        return _draining
            ? CommandOutcome.Fail("The time limit of this run is up and the coordinator is closing it; no agent can be launched now.", AgentCommandCodes.Closing)
            : null;
    }

    /// <summary>What <c>/agents</c> lists, from the session's copies of the conversation and of the library.</summary>
    private AgentListing Listing()
    {
        lock (_gate)
        {
            return new AgentListing(
                [.. _coordinator.Agents.Select(a => new CatalogAgentInfo(a.Name, a.Description, a.ToolName))],
                [.. _conversationView.Select(a => CreatedAgentInfo.From(a, UnavailableLocked(a)))],
                _library == null ? null : [.. _libraryView]);
        }
    }

    private static string AgentsText(AgentListing listing)
    {
        StringBuilder sb = new("Agents of the catalog:");
        foreach (CatalogAgentInfo a in listing.Catalog)
        {
            sb.AppendLine().Append("- ").Append(a.Name).Append(": ").Append(a.Description);
        }

        AppendCreated(sb, "Agents of this conversation:", listing.Conversation);
        if (listing.Library != null)
        {
            AppendCreated(sb, "Agents of the library:", listing.Library);
        }

        return sb.ToString();

        static void AppendCreated(StringBuilder sb, string title, IReadOnlyList<CreatedAgentInfo> agents)
        {
            sb.AppendLine().AppendLine().Append(title);
            if (agents.Count == 0)
            {
                sb.AppendLine().Append("- (none)");
            }

            foreach (CreatedAgentInfo a in agents)
            {
                sb.AppendLine().Append("- ").Append(a.Name).Append(" (").Append(a.ModelText).Append("): ").Append(a.Description);
                if (a.Unavailable != null)
                {
                    sb.Append(" [not available: ").Append(a.Unavailable).Append(']');
                }
            }
        }
    }

    /// <summary>
    /// <c>/create-agent</c>: the agent creator runs as a process of the user, whose answer goes to the user. The user can
    /// start at most as many as the conversation may have agents (<see cref="AgentCreationOptions.MaxConversationAgents"/>,
    /// else <see cref="AgentCoordinatorOptions.MaxTotalAgents"/>) per flow; they do not count toward the principal's
    /// <see cref="AgentCoordinatorOptions.MaxTotalAgents"/>.
    /// </summary>
    private async Task<CommandOutcome?> StartCreatorAsync(CommandRun run)
    {
        if (_coordinator.Creator is not { } creator)
        {
            return CommandOutcome.Fail("There is no agent creator in this flow.", AgentCommandCodes.CreatorMissing);
        }

        if (run.Input.Arguments.Length == 0)
        {
            string usage = $"/{AgentCommandNames.CreateAgent} <what the agent should do>";
            return CommandOutcome.Fail($"Say what the agent should do: {usage}.", AgentCommandCodes.Usage, Args(("usage", usage)));
        }

        string task = _coordinator.Prompts.Render(_library != null ? AgentPromptNames.CreatorTaskLibrary : AgentPromptNames.CreatorTaskConversation,
            new AgentPromptModels.CreatorTask(run.Input.Arguments));
        int limit = _factory!.MaxConversationAgents(_coordinator.Options);
        lock (_gate)
        {
            if (CreatorRefusalLocked(limit) is { } refused)
            {
                return refused;
            }
        }

        string? reserved = await ReserveProcessIdAsync();
        lock (_gate)
        {
            if (CreatorRefusalLocked(limit) is { } refused)
            {
                return refused;
            }

            string processId = TakeProcessIdLocked(reserved);
            AgentProcess process = new(processId, creator, task, NewConversation(), _cancellation.Token)
            {
                CommandId = run.Id,
                CommandName = run.Input.Name,
                TraceParent = AgentTelemetry.LaunchContext(_traceContext)
            };
            _processes[processId] = process;
            _order.Add(process);

            // A command of the user is not refused for the limits of the principal's launches: it waits for a slot.
            StartOrQueueLocked(process, new Activation(task, null, null, false));
            SaveRecordLocked(process);
        }

        return null;
    }

    /// <summary>Under the lock: why <c>/create-agent</c> cannot start the creator now, or null.</summary>
    private CommandOutcome? CreatorRefusalLocked(int limit)
    {
        if (_closed)
        {
            return CommandOutcome.Fail("The coordinator is closing; no agent can be created now.", AgentCommandCodes.Closing);
        }

        return _order.Count(p => p.CommandId != null) >= limit
            ? CommandOutcome.Fail($"This conversation already started {limit} agent creations, its limit.", AgentCommandCodes.CreatorLimit,
                Args(("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture))))
            : null;
    }

    private async Task<CommandOutcome> DeleteFromLibraryAsync(string name)
    {
        if (_library == null)
        {
            return CommandOutcome.Fail("There is no agent library.", AgentCommandCodes.LibraryMissing);
        }

        if (!SlashInput.IsValidName(name))
        {
            string usage = $"/{AgentCommandNames.DeleteAgent} <name>";
            return CommandOutcome.Fail($"Name the agent to remove: {usage}.", AgentCommandCodes.Usage, Args(("usage", usage)));
        }

        if (!await _library.DeleteAsync(name, _commandCancellation.Token))
        {
            return CommandOutcome.Fail($"The library has no agent '{name}'.", AgentCommandCodes.LibraryNotFound, Args(("name", name)));
        }

        await RefreshLibraryAsync(warn: false);
        AddNote(_coordinator.Prompts.Render(AgentPromptNames.NoteAgentRemoved, new AgentPromptModels.AgentNote(name, string.Empty, AgentToolNames.LaunchAgent)));
        return CommandOutcome.Ok($"Agent '{name}' removed from the library.", AgentCommandCodes.LibraryRemoved, Args(("name", name)));
    }

    private async Task<CommandOutcome> SaveToLibraryAsync(CommandRun run, string name)
    {
        if (_library == null)
        {
            return CommandOutcome.Fail("There is no agent library.", AgentCommandCodes.LibraryMissing);
        }

        if (!SlashInput.IsValidName(name))
        {
            string usage = $"/{AgentCommandNames.SaveAgent} <name>";
            return CommandOutcome.Fail($"Name the agent to save: {usage}.", AgentCommandCodes.Usage, Args(("usage", usage)));
        }

        if (_conversationAgents!.Find(_conversationKey, name) is not { } agent)
        {
            return CommandOutcome.Fail($"This conversation has no agent '{name}'.", AgentCommandCodes.ConversationNotFound, Args(("name", name)));
        }

        AgentSpecification saved = agent.WithOrigin(AgentOrigin.Library);
        if (_factory!.Validate(saved) is { } problem)
        {
            return CommandOutcome.Fail($"Agent '{name}' cannot be kept in the library: {problem}.", AgentCommandCodes.LibraryRejected,
                Args(("name", name), ("reason", problem)));
        }

        if (!await _library.TryAddAsync(saved, _commandCancellation.Token))
        {
            return CommandOutcome.Fail($"The library already has an agent '{name}'; remove it first with /{AgentCommandNames.DeleteAgent} {name}.",
                AgentCommandCodes.LibraryExists, Args(("name", name)));
        }

        _conversationAgents.Remove(_conversationKey, name);
        RefreshConversationView();
        await RefreshLibraryAsync(warn: false);
        AddNote(_coordinator.Prompts.Render(AgentPromptNames.NoteAgentKept, new AgentPromptModels.AgentNote(name, string.Empty, AgentToolNames.LaunchAgent)));
        await SendCreatedEventAsync(saved, null, run.Id);
        return CommandOutcome.Ok($"Agent '{name}' kept in the library.", AgentCommandCodes.LibrarySaved, Args(("name", name)), CreatedAgentInfo.From(saved, null));
    }

    private void AddNote(string note)
    {
        lock (_gate)
        {
            _principalNotes.Add(note);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // CREATED AGENTS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Under the lock: why an agent of the conversation or of the library cannot be launched, or null. A catalog agent of the
    /// same name ignoring case blocks it, as the catalog itself checks names (their tool names are compared ignoring case).
    /// </summary>
    private string? UnavailableLocked(AgentSpecification agent) =>
        _coordinator.Agents.Any(a => string.Equals(a.Name, agent.Name, StringComparison.OrdinalIgnoreCase))
            ? "an agent of the catalog has the same name"
            : _factory?.Validate(agent);

    /// <summary>The session's copy of the conversation's agents, read again (outside the lock).</summary>
    private void RefreshConversationView()
    {
        if (_conversationAgents == null)
        {
            return;
        }

        List<AgentSpecification> agents = [.. _conversationAgents.GetAgents(_conversationKey)];
        lock (_gate)
        {
            _conversationView = agents;
        }
    }

    /// <summary>
    /// The session's copy of the library, read again (outside the lock) and checked against the creation options. An
    /// agent that no longer fits them stays listed as not available; with <paramref name="warn"/> (the start of the
    /// flow) each one is logged.
    /// </summary>
    private async Task RefreshLibraryAsync(bool warn)
    {
        if (_library == null || _factory == null)
        {
            return;
        }

        IReadOnlyList<AgentSpecification> agents;
        try
        {
            agents = await _library.ListAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coordinator {Step}: the agent library could not be read; its agents are not available (flow {FlowId}).", CoordinatorName, FlowId);
            return;
        }

        List<CreatedAgentInfo> view;
        lock (_gate)
        {
            view = [.. agents.Select(a => CreatedAgentInfo.From(a.WithOrigin(AgentOrigin.Library), UnavailableLocked(a)))];
            _libraryView = view;
        }

        if (warn)
        {
            foreach (CreatedAgentInfo agent in view.Where(a => a.Unavailable != null))
            {
                _logger.LogWarning("Coordinator {Step}: the agent '{Agent}' of the library is not available: {Reason} (flow {FlowId}).",
                    CoordinatorName, agent.Name, agent.Unavailable, FlowId);
            }
        }
    }

    /// <summary>The agents beyond the catalog, for the snapshot.</summary>
    private List<CreatedAgentInfo> CreatedAgentsLocked() =>
        _factory == null ? [] : [.. _conversationView.Select(a => CreatedAgentInfo.From(a, UnavailableLocked(a))), .. _libraryView];

    /// <summary>
    /// <see cref="AgentToolNames.LaunchAgent"/>: an agent by name, of the catalog, of the conversation or of the
    /// library (in that order). One that does not exist or no longer fits the creation options is an error text.
    /// </summary>
    internal async Task<string> LaunchByNameAsync(string name, string task, IReadOnlyList<string>? inputs = null)
    {
        (AgentCatalogEntry? agent, string? error) = await ResolveAgentAsync(name);
        return agent == null ? error! : await LaunchAsync(agent, task, inputs);
    }

    /// <summary>
    /// An agent by name, of the catalog, of the conversation or of the library (in that order), as
    /// <see cref="AgentToolNames.LaunchAgent"/> launches it; null with the error text for the model when there is none or
    /// it no longer fits the creation options.
    /// </summary>
    private async Task<(AgentCatalogEntry? Agent, string? Error)> ResolveAgentAsync(string name)
    {
        if (_coordinator.Agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal)) is { } fixedAgent)
        {
            return fixedAgent.DisableModelInvocation ? (null, ModelRefusal(fixedAgent.Name, fixedAgent.UserInvocable)) : (fixedAgent, null);
        }

        if (_factory == null)
        {
            return (null, $"Error: there is no agent '{name}'.");
        }

        AgentSpecification? agent = await FindCreatedAsync(name);
        if (agent == null)
        {
            return (null, $"Error: there is no agent '{name}'. See {AgentToolNames.ListAgents}.");
        }

        if (agent.DisableModelInvocation)
        {
            return (null, ModelRefusal(agent.Name, agent.UserInvocable));
        }

        if (_factory.Validate(agent) is { } problem)
        {
            _logger.LogWarning("Coordinator {Step}: the agent '{Agent}' ({Origin}) is not available: {Reason} (flow {FlowId}).",
                CoordinatorName, name, agent.Origin, problem, FlowId);
            return (null, $"Error: the agent '{name}' is not available: {problem}.");
        }

        return (DefinitionFor(agent), null);
    }

    /// <summary>The error text for the model when it names an agent it may not launch (disable-model-invocation).</summary>
    private static string ModelRefusal(string name, bool userInvocable) =>
        $"Error: the agent '{name}' cannot be launched by you ({AgentSpecification.DisableModelInvocationField}: true)"
        + (userInvocable ? $"; only the user can launch it, with /{name}." : ".");

    /// <summary>An agent of the conversation or, failing that, of the library (outside the lock); null when neither has it.</summary>
    private async Task<AgentSpecification?> FindCreatedAsync(string name)
    {
        AgentSpecification? agent = _conversationAgents?.Find(_conversationKey, name);
        if (agent == null && _library != null)
        {
            try
            {
                agent = await _library.GetAsync(name, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Coordinator {Step}: the agent library could not be read (flow {FlowId}).", CoordinatorName, FlowId);
            }
        }

        return agent;
    }

    /// <summary>
    /// The agent a <c>/name</c> of the user names, looked up as <see cref="AgentToolNames.LaunchAgent"/> does (the catalog,
    /// the conversation, the library); null when there is none. The agent creator is not one: <c>/create-agent</c> is its
    /// way in. One that no longer fits the creation options comes with the reason.
    /// </summary>
    private async Task<UserAgent?> FindUserAgentAsync(string name)
    {
        if (_coordinator.Agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal)) is { } fixedAgent)
        {
            return ReferenceEquals(fixedAgent, _coordinator.Creator) ? null : new UserAgent(fixedAgent, null);
        }

        if (_factory == null || await FindCreatedAsync(name) is not { } agent)
        {
            return null;
        }

        if (!agent.UserInvocable)
        {
            // Refused before the check of the creation options: whatever its state, the user may not call it.
            return new UserAgent(null, null, NotUserInvocable: true);
        }

        if (_factory.Validate(agent) is { } problem)
        {
            _logger.LogWarning("Coordinator {Step}: the agent '{Agent}' ({Origin}) the user named is not available: {Reason} (flow {FlowId}).",
                CoordinatorName, name, agent.Origin, problem, FlowId);
            return new UserAgent(null, problem);
        }

        return new UserAgent(DefinitionFor(agent), null);
    }

    /// <summary>The definition of a specification that passed the check: built once per flow and kept.</summary>
    private AgentCatalogEntry DefinitionFor(AgentSpecification agent)
    {
        string key = agent.ToJson().ToString(Formatting.None);
        lock (_gate)
        {
            if (_dynamic.TryGetValue(key, out AgentCatalogEntry? known))
            {
                return known;
            }
        }

        AgentCatalogEntry built = _factory!.Build(agent);
        lock (_gate)
        {
            return _dynamic.TryAdd(key, built) ? built : _dynamic[key];
        }
    }

    /// <summary>Under the lock: whether <paramref name="definition"/> is one this flow can launch.</summary>
    private bool IsLaunchableLocked(AgentCatalogEntry definition) =>
        _coordinator.Agents.Contains(definition) || _dynamic.ContainsValue(definition);

    /// <summary><see cref="AgentToolNames.ListModels"/> of the creator.</summary>
    internal string DescribeAllowed() =>
        _factory?.Describe().ToString(Formatting.None) ?? "Error: agent creation is off.";

    /// <summary>
    /// <see cref="AgentToolNames.DefineAgent"/> of the creator: checks the new agent and keeps it. A creator the user
    /// launched (<c>/create-agent</c>) keeps it in the library (or, without one, in the conversation) and leaves a note
    /// for the principal; one the principal launched keeps it in the conversation. Every refusal is a text the model
    /// can act on.
    /// </summary>
    internal async Task<string> DefineAgentAsync(AgentProcess creator, AgentSpecification draft, CancellationToken cancellationToken)
    {
        if (_factory == null || _conversationAgents == null)
        {
            return "Error: agent creation is off.";
        }

        if (!ReferenceEquals(creator.Definition, _coordinator.Creator))
        {
            return "Error: only the agent creator can create agents.";
        }

        bool toLibrary = creator.CommandId != null && _library != null;
        AgentSpecification agent = _factory.NormalizeToolNames(draft) with { Origin = toLibrary ? AgentOrigin.Library : AgentOrigin.Conversation, CreatedAt = DateTimeOffset.UtcNow };
        if (_factory.Validate(agent) is { } problem)
        {
            return $"Error: {problem}. Call {AgentToolNames.ListModels} to see what is allowed.";
        }

        if (_coordinator.Agents.Any(a => string.Equals(a.Name, agent.Name, StringComparison.OrdinalIgnoreCase))
            || _conversationAgents.Find(_conversationKey, agent.Name) != null
            || (_library != null && await _library.GetAsync(agent.Name, cancellationToken) != null))
        {
            return $"Error: there is already an agent named '{agent.Name}'; choose another name.";
        }

        if (toLibrary)
        {
            if (!await _library!.TryAddAsync(agent, cancellationToken))
            {
                return $"Error: there is already an agent named '{agent.Name}' in the library; choose another name.";
            }

            await RefreshLibraryAsync(warn: false);
        }
        else
        {
            int max = _factory.MaxConversationAgents(_coordinator.Options);
            switch (_conversationAgents.TryAdd(_conversationKey, agent, max))
            {
                case AgentRegistrationResult.NameTaken:
                    return $"Error: there is already an agent named '{agent.Name}'; choose another name.";
                case AgentRegistrationResult.LimitReached:
                    return $"Error: this conversation already has {max} agents, its limit; no more can be created.";
            }

            RefreshConversationView();
        }

        lock (_gate)
        {
            creator.CreatedAgents.Add(CreatedAgentInfo.From(agent, null));
        }

        if (creator.CommandId != null)
        {
            AddNote(_coordinator.Prompts.Render(toLibrary ? AgentPromptNames.NoteAgentCreatedLibrary : AgentPromptNames.NoteAgentCreatedConversation,
                new AgentPromptModels.AgentNote(agent.Name, agent.Description, AgentToolNames.LaunchAgent)));
        }

        _logger.LogInformation("Coordinator {Step}: agent '{Agent}' created ({Origin}, {Model}) by process {ProcessId} (flow {FlowId}).",
            CoordinatorName, agent.Name, agent.Origin, agent.Profile ?? $"{agent.Provider}/{agent.Model}", creator.ProcessId, FlowId);
        await SendCreatedEventAsync(agent, creator.ProcessId, creator.CommandId);
        return new JObject
        {
            ["created"] = agent.Name,
            ["origin"] = toLibrary ? "library" : "conversation",
            ["note"] = toLibrary
                ? $"Kept in the library: every conversation can launch it with {AgentToolNames.LaunchAgent}."
                : creator.CommandId != null
                    ? $"There is no library: it lasts this conversation, and is launched with {AgentToolNames.LaunchAgent}."
                    : $"It lasts this conversation; the coordinator launches it with {AgentToolNames.LaunchAgent}."
        }.ToString(Formatting.None);
    }

    private Task SendCreatedEventAsync(AgentSpecification agent, string? processId, string? commandId) =>
        SendEventAsync(new AgentCreatedEvent
        {
            AgentName = agent.Name,
            Description = agent.Description,
            Origin = agent.Origin,
            Provider = agent.Provider ?? string.Empty,
            Model = agent.Model ?? string.Empty,
            Profile = agent.Profile,
            Tools = agent.Tools,
            Skills = agent.Skills,
            ProcessId = processId,
            CommandId = commandId
        });

    /// <summary>An event of the coordinator on the run's channel, with the flow's ids filled in.</summary>
    private Task SendEventAsync(CoordinatorEventBase e, string? stepPath = null) =>
        _context.SendEventAsync(e with { StepName = CoordinatorName, CorrelationId = FlowId, StepPath = stepPath ?? CoordinatorPath }, CancellationToken.None);

    /// <summary>
    /// The <see cref="CommandCompletedEvent"/> of a process a command of the user launched, when it ends. A creator that
    /// created agents answers with all of them, in order: <c>name</c> is the first (as when there was one), <c>names</c>
    /// and <c>count</c> say them all, and the data is the list.
    /// </summary>
    private Task SendCommandEndedAsync(AgentProcess process)
    {
        CommandCompletedEvent completed;
        lock (_gate)
        {
            bool done = process.State == AgentProcessState.Completed;
            string message = done ? process.Result ?? string.Empty : process.Error ?? "cancelled";
            List<CreatedAgentInfo> created = [.. process.CreatedAgents];
            (string code, Dictionary<string, string> args, object? data) = process.State switch
            {
                AgentProcessState.Completed when created.Count > 0 =>
                    (AgentCommandCodes.CreatorCreated, Args(("name", created[0].Name), ("names", string.Join(", ", created.Select(a => a.Name))),
                        ("count", created.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("processId", process.ProcessId)),
                        (object?)(IReadOnlyList<CreatedAgentInfo>)created),
                AgentProcessState.Completed => (AgentCommandCodes.CreatorNotCreated, Args(("processId", process.ProcessId)), null),
                AgentProcessState.Cancelled => (AgentCommandCodes.Cancelled, Args(("processId", process.ProcessId), ("reason", message)), null),
                _ => (AgentCommandCodes.Failed, Args(("processId", process.ProcessId)), null)
            };
            completed = new CommandCompletedEvent
            {
                CommandId = process.CommandId!,
                Command = process.CommandName ?? string.Empty,
                Status = done ? CommandStatus.Succeeded : CommandStatus.Failed,
                Code = code,
                Args = args,
                Data = data,
                Message = message,
                ProcessId = process.ProcessId
            };
        }

        return SendEventAsync(completed);
    }
}
