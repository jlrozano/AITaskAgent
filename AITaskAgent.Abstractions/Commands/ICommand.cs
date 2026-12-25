using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Commands;

/// <summary>
/// A command of the <c>/</c> space: code (or a step) a user runs by typing <c>/name arguments</c>. Unlike a skill, which
/// is text for the model, a command acts by itself and the model does not see it.
/// </summary>
/// <remarks>
/// Commands are found and run through an <see cref="ICommandRegistry"/> by whoever reads the user's input (a chat host,
/// the agent coordinator), never by an LLM step: a step does not know who wrote its input. <c>DelegateCommand</c> wraps
/// a delegate and <c>StepCommand</c> runs an <see cref="IStep"/> (an LLM step included) on the caller's context.
/// </remarks>
public interface ICommand
{
    /// <summary>Name without the slash (see <see cref="SlashInput.IsValidName"/>).</summary>
    string Name { get; }

    /// <summary>One line on what the command does, shown in the <c>/</c> menu.</summary>
    string Description { get; }

    /// <summary>How to call it (<c>/deploy &lt;environment&gt;</c>); null when the name alone says it.</summary>
    string? Usage => null;

    /// <summary>
    /// Whether the user can call it with <c>/name</c> and it appears in the <c>/</c> menu; true by default. A command that
    /// says false keeps its name taken in the <c>/</c> space, and a host refuses <c>/name</c> of it with that reason.
    /// </summary>
    bool UserInvocable => true;

    /// <summary>Runs the command. An exception is turned into a failed <see cref="CommandResult"/> by the registry.</summary>
    Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default);
}

/// <summary>What a command receives: the input, the context it runs on and who called it.</summary>
public sealed record CommandContext
{
    private readonly IServiceProvider? _services;

    /// <summary>The input that called the command.</summary>
    public required SlashInput Input { get; init; }

    /// <summary>The free text after the name (<see cref="SlashInput.Arguments"/>).</summary>
    public string Arguments => Input.Arguments;

    /// <summary>
    /// The context of the conversation or run the command belongs to; null for a host that runs commands outside any
    /// pipeline. A command that runs a step needs it (<c>StepCommand</c> fails without it).
    /// </summary>
    public PipelineContext? Pipeline { get; init; }

    /// <summary>Who called the command ("user", an agent's id...), as the host names it; null when it does not say.</summary>
    public string? Caller { get; init; }

    /// <summary>Services for the command: the ones given, else <see cref="PipelineContext.ServiceProvider"/>, else none.</summary>
    public IServiceProvider Services
    {
        get => _services ?? Pipeline?.ServiceProvider ?? EmptyServiceProvider.Instance;
        init => _services = value;
    }
}

/// <summary>How a command ended.</summary>
public enum CommandStatus
{
    /// <summary>The command ran and did what it was asked.</summary>
    Succeeded,

    /// <summary>The command ran and failed (it said so, or it threw).</summary>
    Failed,

    /// <summary>No command has that name.</summary>
    NotFound
}

/// <summary>The outcome of a command, for the host to show.</summary>
public sealed record CommandResult
{
    /// <summary>How it ended.</summary>
    public CommandStatus Status { get; init; }

    /// <summary>Whether <see cref="Status"/> is <see cref="CommandStatus.Succeeded"/>.</summary>
    public bool Succeeded => Status == CommandStatus.Succeeded;

    /// <summary>Text for the user (the answer, or what went wrong); null when there is nothing to say.</summary>
    public string? Message { get; init; }

    /// <summary>Data for the host, when the command returns some.</summary>
    public object? Value { get; init; }

    /// <summary>
    /// The result of the step the command ran, when it ran one: its <see cref="IStepResult.SuspendInfo"/> tells a step
    /// that is waiting for input apart from one that finished.
    /// </summary>
    public IStepResult? StepResult { get; init; }

    /// <summary>The exception behind a failure, when there was one.</summary>
    public Exception? Exception { get; init; }

    /// <summary>A successful result.</summary>
    public static CommandResult Success(string? message = null, object? value = null) =>
        new() { Status = CommandStatus.Succeeded, Message = message, Value = value };

    /// <summary>A failed result.</summary>
    public static CommandResult Failure(string message, Exception? exception = null) =>
        new() { Status = CommandStatus.Failed, Message = message, Exception = exception };

    /// <summary>The result for a name no command has.</summary>
    public static CommandResult NotFound(string name) =>
        new() { Status = CommandStatus.NotFound, Message = $"Unknown command '/{name}'." };
}

/// <summary>
/// The commands of a host, by name. It is also an <see cref="ISlashEntryProvider"/>, so its commands appear in the
/// <c>/</c> space next to the skills.
/// </summary>
public interface ICommandRegistry : ISlashEntryProvider
{
    /// <summary>Adds <paramref name="command"/>; a command already registered with the same name is replaced.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is not valid (<see cref="SlashInput.IsValidName"/>) or the description is empty.</exception>
    void Register(ICommand command);

    /// <summary>Removes the command called <paramref name="name"/>; false when there was none.</summary>
    bool Remove(string name);

    /// <summary>The command called <paramref name="name"/>, or null.</summary>
    ICommand? GetCommand(string name);

    /// <summary>Every command, sorted by name.</summary>
    IReadOnlyList<ICommand> GetAllCommands();

    /// <summary>
    /// Runs the command named by <see cref="CommandContext.Input"/>. Never throws for the command's own failures: an
    /// unknown name gives <see cref="CommandStatus.NotFound"/> and an exception of the command a
    /// <see cref="CommandStatus.Failed"/> result carrying it. Only the cancellation of <paramref name="cancellationToken"/>
    /// propagates.
    /// </summary>
    Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default);
}
