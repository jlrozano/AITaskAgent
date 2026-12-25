using System.Text;

namespace AITaskAgent.Agents;

/// <summary>Names of the tools the coordinator adds to the principal and to the sub-agents.</summary>
public static class AgentToolNames
{
    /// <summary>Prefix of the per-agent launch tools of the principal.</summary>
    public const string LaunchPrefix = "agent_";

    /// <summary>Principal: reads the results of one or several processes.</summary>
    public const string ReadResults = "read_agent_results";

    /// <summary>Principal: lists the agent catalog and the processes with their states.</summary>
    public const string ListAgents = "list_agents";

    /// <summary>Principal: sends a message to a running process (delivered with its next tool result).</summary>
    public const string SendMessage = "send_agent_message";

    /// <summary>Principal: cancels a process.</summary>
    public const string Cancel = "cancel_agent";

    /// <summary>Principal: answers a question a process addressed to the coordinator.</summary>
    public const string AnswerQuestion = "answer_agent_question";

    /// <summary>
    /// Principal: ends its turn with the result of a finished process as its answer, verbatim, optionally after an intro
    /// (<see cref="Tools.PresentResultTool"/>).
    /// </summary>
    public const string PresentResult = "present_result";

    /// <summary>
    /// Principal: runs a plan of agent steps (sequences and parallel blocks, in the shape of a YAML workflow) or a
    /// workflow of <see cref="AgentCoordinatorOptions.WorkflowsDirectory"/> by name, as one process whose steps are
    /// processes of their own (<see cref="Tools.RunPlanTool"/>).
    /// </summary>
    public const string RunPlan = "run_plan";

    /// <summary>
    /// Asks the user; ends the turn of the step that calls it. Two tools share the name, each offered to a different
    /// step: the sub-agent's (answered through the host) and the principal's (answered by the next user message).
    /// </summary>
    public const string AskUser = "ask_user";

    /// <summary>Sub-agent: asks the coordinator (the principal); ends the sub-agent's turn.</summary>
    public const string AskCoordinator = "ask_coordinator";

    /// <summary>
    /// Principal, with agent creation on: launches an agent by name, of the conversation or of the library (the agents
    /// of the catalog keep their own launch tools, and are accepted too).
    /// </summary>
    public const string LaunchAgent = "launch_agent";

    /// <summary>Agent creator: the models, tools and skills the host lets a new agent have.</summary>
    public const string ListModels = "list_models";

    /// <summary>Agent creator: validates a new agent against what the host allows and creates it.</summary>
    public const string DefineAgent = "define_agent";

    /// <summary>
    /// Whether <paramref name="toolName"/> is the name of a tool the coordinator adds to every agent
    /// (<see cref="AskUser"/>, <see cref="AskCoordinator"/>), compared ignoring case: providers do not tell two tool
    /// names apart by case reliably, so none can be granted or registered under it.
    /// </summary>
    public static bool IsReservedForAgents(string? toolName) =>
        string.Equals(toolName, AskUser, StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName, AskCoordinator, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The launch tool name of an agent: <see cref="LaunchPrefix"/> plus the name in lower case, with every character
    /// that is not an ASCII letter, an ASCII digit or <c>_</c> turned into <c>_</c> (the characters every provider accepts), cut to 64.
    /// </summary>
    public static string ForAgent(string agentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        StringBuilder sb = new(LaunchPrefix);
        foreach (char c in agentName.Trim().ToLowerInvariant())
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        }

        return sb.Length <= 64 ? sb.ToString() : sb.ToString(0, 64);
    }
}

/// <summary>The commands the coordinator answers by itself when the user types them (<c>/name arguments</c>).</summary>
public static class AgentCommandNames
{
    /// <summary>Lists the commands, skills and agents the user can call.</summary>
    public const string Help = "help";

    /// <summary>With agent creation on: lists the agents of the catalog, of the conversation and of the library.</summary>
    public const string Agents = "agents";

    /// <summary>With an agent creator: creates an agent from a description and keeps it in the library.</summary>
    public const string CreateAgent = "create-agent";

    /// <summary>With agent creation on: removes an agent from the library.</summary>
    public const string DeleteAgent = "delete-agent";

    /// <summary>With agent creation on: moves an agent of the conversation to the library.</summary>
    public const string SaveAgent = "save-agent";

    /// <summary>Cancels a process of the flow (<c>/cancel p-2</c>): one the user launched or one the principal did.</summary>
    public const string Cancel = "cancel";
}

/// <summary>
/// The stable keys of <see cref="Events.CommandCompletedEvent.Code"/> and <see cref="Events.SlashInputUnknownEvent.Code"/>:
/// a client localizes the outcome of a command by its code and draws it from <c>Args</c> and <c>Data</c>, without parsing
/// the English <c>Message</c>. A code names the outcome, not the command: two commands that end the same way share it.
/// </summary>
/// <remarks>
/// <c>Args</c> are the values a sentence needs (always text); <c>Data</c> is the structured result, when there is one.
/// The comment of each code lists both.
/// </remarks>
public static class AgentCommandCodes
{
    /// <summary><c>/help</c>. Data: the <c>/</c> entries (<c>IReadOnlyList&lt;SlashEntry&gt;</c>), agents included (<c>SlashEntryKind.Agent</c>).</summary>
    public const string Help = "help";

    /// <summary><c>/agents</c>. Data: <see cref="AgentListing"/> (catalog, conversation, library).</summary>
    public const string AgentsList = "agents.list";

    /// <summary><c>/delete-agent</c> removed it. Args: <c>name</c>.</summary>
    public const string LibraryRemoved = "library.removed";

    /// <summary>The library has no agent with that name. Args: <c>name</c>.</summary>
    public const string LibraryNotFound = "library.notFound";

    /// <summary><c>/save-agent</c>: the library already has an agent with that name. Args: <c>name</c>.</summary>
    public const string LibraryExists = "library.exists";

    /// <summary><c>/save-agent</c> kept it in the library. Args: <c>name</c>. Data: <see cref="CreatedAgentInfo"/>.</summary>
    public const string LibrarySaved = "library.saved";

    /// <summary><c>/save-agent</c>: the agent does not fit the creation options. Args: <c>name</c>, <c>reason</c>.</summary>
    public const string LibraryRejected = "library.rejected";

    /// <summary>The flow has no agent library. No args.</summary>
    public const string LibraryMissing = "library.missing";

    /// <summary><c>/save-agent</c>: the conversation has no agent with that name. Args: <c>name</c>.</summary>
    public const string ConversationNotFound = "conversation.notFound";

    /// <summary>The flow has no agent creator. No args.</summary>
    public const string CreatorMissing = "creator.missing";

    /// <summary>
    /// <c>/create-agent</c>: the creator created one agent or more. Args: <c>name</c> (the first), <c>names</c> (all, in
    /// order, separated by <c>", "</c>), <c>count</c>, <c>processId</c>. Data: every <see cref="CreatedAgentInfo"/>, in order
    /// (<c>IReadOnlyList&lt;CreatedAgentInfo&gt;</c>); Message: the creator's answer.
    /// </summary>
    public const string CreatorCreated = "creator.created";

    /// <summary><c>/create-agent</c>: the creator ended without creating an agent. Args: <c>processId</c>; Message: its answer.</summary>
    public const string CreatorNotCreated = "creator.notCreated";

    /// <summary><c>/create-agent</c> refused: the flow reached its limit of agents created by the user. Args: <c>limit</c>.</summary>
    public const string CreatorLimit = "creator.limit";

    /// <summary><c>/cancel</c> cancelled the process (or is cancelling it). Args: <c>processId</c>.</summary>
    public const string ProcessCancelled = "process.cancelled";

    /// <summary><c>/cancel</c>: no process has that id. Args: <c>processId</c>.</summary>
    public const string ProcessNotFound = "process.notFound";

    /// <summary><c>/cancel</c>: the process had already ended. Args: <c>processId</c>, <c>status</c>.</summary>
    public const string ProcessFinished = "process.finished";

    /// <summary>The arguments are missing or not valid (<c>/name</c> of an agent without a task too, with <c>name</c>). Args: <c>usage</c>.</summary>
    public const string Usage = "command.usage";

    /// <summary>A command of the host succeeded. Data: its <c>CommandResult.Value</c>, as the host gave it.</summary>
    public const string Succeeded = "command.succeeded";

    /// <summary>A command failed (a command of the host, or one that threw). Message: what went wrong.</summary>
    public const string Failed = "command.failed";

    /// <summary>The command, or the process it ran, was cancelled (the flow ended, its time ran out, or <c>/cancel</c>). Args: <c>reason</c>.</summary>
    public const string Cancelled = "command.cancelled";

    /// <summary>The coordinator is closing and takes no more work. No args.</summary>
    public const string Closing = "command.closing";

    /// <summary>
    /// A <c>/name</c> that is not a command, a skill or an agent (<see cref="Events.SlashInputUnknownEvent"/>). Args:
    /// <c>name</c>, and <c>suggestion</c> (the nearest name of the <c>/</c> space, without the slash) when one is close.
    /// </summary>
    public const string Unknown = "command.unknown";

    /// <summary>
    /// <c>/name task</c> launched that agent. Args: <c>name</c>, <c>processId</c>, <c>status</c> (<c>running</c>, or
    /// <c>queued</c> when it waits for a slot). The event's <c>ProcessId</c> is the process; its end wakes the principal.
    /// </summary>
    public const string AgentLaunched = "agent.launched";

    /// <summary><c>/name task</c>: the agent exists but no longer fits the creation options. Args: <c>name</c>, <c>reason</c>.</summary>
    public const string AgentUnavailable = "agent.unavailable";

    /// <summary>
    /// A <c>/name</c> of a command, a skill or an agent that exists but the user may not call: its file says
    /// <c>user-invocable: false</c>, or the host disabled the command (<see cref="AgentCoordinatorOptions.DisabledCommands"/>).
    /// Nothing ran. Args: <c>name</c>, <c>kind</c> (<c>command</c>, <c>skill</c> or <c>agent</c>).
    /// </summary>
    public const string NotUserInvocable = "command.notUserInvocable";
}

/// <summary>
/// What the user wrote, as the input of a coordinator run that is not its first step: the coordinator reads a value of
/// this type as a message of the user (a <c>/name</c> runs a command or activates a skill) whatever step produced it.
/// Without it, only the input that comes from outside the pipeline (the run's own input) and the messages posted with
/// <see cref="AgentSession.PostUserMessage"/> are read that way; what another step produced is text for the principal.
/// </summary>
/// <param name="Text">The text the user wrote.</param>
public sealed record UserInput(string Text);
